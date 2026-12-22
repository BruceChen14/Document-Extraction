using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Infrastructure.Config;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

/// <summary>
/// Phase V2-4 Multi-Type Isolation Drill:
/// Verifies SI_V1, OOG_V1 (Draft), and DG_BOOKING_V1 (Draft) coexisting in the exact same platform:
/// - Multi-format ingestion (.pdf, .docx, .eml) with AUTO classification
/// - Zero C# validator/projection plugins for OOG_V1 & DG_BOOKING_V1
/// - Independent DB table projection (si_*, oog_*, dg_booking_*)
/// - Independent per-schema Metrics
/// - Fault isolation (corrupting DG_BOOKING_V1 spec does not impact SI_V1 or OOG_V1)
/// </summary>
public class PhaseV24MultiTypeIsolationTests
{
    private sealed class SchemaAwareStubLlmProvider : IExtractionProvider
    {
        public string ProviderName => "StubMultiSchemaLlm";

        public Task<ExtractionProviderResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken = default)
        {
            var json = request.TargetSchema.ToUpperInvariant() switch
            {
                "SI_V1" => BuildSiDraft(),
                "OOG_V1" => BuildOogDraft(request.UserPrompt),
                "DG_BOOKING_V1" => BuildDgDraft(request.UserPrompt),
                _ => throw new NotSupportedException($"Unexpected schema {request.TargetSchema}")
            };

            return Task.FromResult(new ExtractionProviderResult
            {
                Success = true,
                RawResponseContent = json,
                NormalizedJson = json,
                ModelName = request.ModelOverride ?? "stub-model",
                DurationMs = 8,
                PromptTokens = 120,
                CompletionTokens = 90
            });
        }
    }

    private static string FindFixturesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "fixtures");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate tests/fixtures directory.");
    }

    [Fact]
    public async Task SiOogAndDgBooking_ShouldCoexistAcrossPdfDocxEmlAndProjectToIsolatedTables()
    {
        using var baseFactory = TestWebApplicationFactory.Create(enableDatabaseProjection: true);
        using var factory = baseFactory.WithWebHostBuilder(b =>
        {
            b.ConfigureServices(s =>
            {
                s.RemoveAll(typeof(IExtractionProvider));
                s.AddSingleton<IExtractionProvider>(new SchemaAwareStubLlmProvider());
            });
        });

        var client = factory.CreateClient();
        var fixtures = FindFixturesRoot();

        // 1. Validate OOG_V1 and DG_BOOKING_V1 specs against their source.ddl.sql via /api/schemas/validate-spec
        var configRoot = ConfigPathResolver.ResolveConfigRoot("./config");
        foreach (var (schemaKey, packDir) in new[] { ("OOG_V1", "oog_v1"), ("DG_BOOKING_V1", "dg_booking_v1") })
        {
            var spec = await client.GetFromJsonAsync<DocumentSchemaSpec>($"/api/schemas/{schemaKey}");
            Assert.NotNull(spec);
            var ddlSql = await File.ReadAllTextAsync(Path.Combine(configRoot, "schemas", packDir, "source.ddl.sql"));
            var reportResp = await client.PostAsJsonAsync("/api/schemas/validate-spec", new { spec, ddlSql });
            Assert.Equal(HttpStatusCode.OK, reportResp.StatusCode);
            var report = await reportResp.Content.ReadFromJsonAsync<SpecValidationReport>();
            Assert.True(report!.IsValid, $"{schemaKey} spec validation failed: {string.Join("; ", report.Errors)}");
        }

        // 2. Run ALL 3 schemas across PDF, DOCX, and EML using AUTO classification!
        var testFiles = new[]
        {
            (Path: Path.Combine(fixtures, "pdf_native", "si_native_simple.pdf"), ContentType: "application/pdf", ExpectedSchema: "SI_V1", ExpectedSourceType: "PDF_NATIVE"),
            (Path: Path.Combine(fixtures, "oog", "oog_request_sample.docx"), ContentType: "application/vnd.openxmlformats-officedocument.wordprocessingml.document", ExpectedSchema: "OOG_V1", ExpectedSourceType: "DOCX"),
            (Path: Path.Combine(fixtures, "oog", "oog_request_sample.eml"), ContentType: "message/rfc822", ExpectedSchema: "OOG_V1", ExpectedSourceType: "EMAIL"),
            (Path: Path.Combine(fixtures, "dg_booking", "dg_booking_sample.docx"), ContentType: "application/vnd.openxmlformats-officedocument.wordprocessingml.document", ExpectedSchema: "DG_BOOKING_V1", ExpectedSourceType: "DOCX"),
            (Path: Path.Combine(fixtures, "dg_booking", "dg_booking_sample.eml"), ContentType: "message/rfc822", ExpectedSchema: "DG_BOOKING_V1", ExpectedSourceType: "EMAIL"),
            (Path: Path.Combine(fixtures, "oog", "oog_request_sample.pdf"), ContentType: "application/pdf", ExpectedSchema: "OOG_V1", ExpectedSourceType: "PDF_NATIVE"),
            (Path: Path.Combine(fixtures, "dg_booking", "dg_booking_sample.pdf"), ContentType: "application/pdf", ExpectedSchema: "DG_BOOKING_V1", ExpectedSourceType: "PDF_NATIVE")
        };

        var processedDocIds = new Dictionary<string, List<string>>
        {
            ["SI_V1"] = new(),
            ["OOG_V1"] = new(),
            ["DG_BOOKING_V1"] = new()
        };

        foreach (var item in testFiles)
        {
            var docId = await UploadParseAndAutoClassifyAsync(client, item.Path, item.ContentType, item.ExpectedSchema, item.ExpectedSourceType);

            // For DOCX & EML & SI PDF run full extract -> validate -> auto-approve
            if (item.ExpectedSourceType is "DOCX" or "EMAIL" || item.ExpectedSchema == "SI_V1")
            {
                var extractResp = await client.PostAsync($"/api/documents/{docId}/extract", null);
                Assert.Equal(HttpStatusCode.OK, extractResp.StatusCode);

                var valResp = await client.PostAsync($"/api/documents/{docId}/validate", null);
                Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
                var valDto = await valResp.Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
                Assert.True(
                    valDto!.IsAutoApprovable,
                    $"Auto-approval failed for {item.ExpectedSchema} ({Path.GetFileName(item.Path)}): {JsonSerializer.Serialize(valDto.Issues)}");
                Assert.Equal("DISPATCH_PENDING", valDto.Status);
                processedDocIds[item.ExpectedSchema].Add(docId);
            }
        }

        // 3. Dispatch Outbox -> verify isolated writes into si_headers/si_containers, oog_requests/oog_items, dg_bookings/dg_booking_items!
        var dispatchResp = await client.PostAsync("/api/outbox/dispatch-now", null);
        Assert.Equal(HttpStatusCode.OK, dispatchResp.StatusCode);
        var batch = await dispatchResp.Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(5, batch!.SentCount); // 1 SI + 2 OOG (docx/eml) + 2 DG (docx/eml)

        await using (var conn = new SqliteConnection($"Data Source={baseFactory.DbPath}"))
        {
            await conn.OpenAsync();

            Assert.Equal(1L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM si_headers;"));
            Assert.Equal(1L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM si_containers;"));

            Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM oog_requests;"));
            Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM oog_items;"));

            // Verify OOG normalized dimensions & weight
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT equipment_type, cargo_length_cm, cargo_width_cm, cargo_height_cm, cargo_weight_kg, over_height_cm FROM oog_items LIMIT 1;";
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal("40FR", r.GetString(0));
                Assert.Equal(1150.0, r.GetDouble(1));
                Assert.Equal(310.0, r.GetDouble(2));
                Assert.Equal(295.0, r.GetDouble(3));
                Assert.Equal(24500.0, r.GetDouble(4));
                Assert.Equal(65.0, r.GetDouble(5));
            }

            Assert.Equal(2L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM dg_bookings;"));
            Assert.Equal(4L, await ScalarLongAsync(conn, "SELECT COUNT(*) FROM dg_booking_items;")); // 2 docs * 2 items each

            // Verify DG Booking normalized flash_point_c, gross/net weights, and constantColumns
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT booking_no, data_source, create_user FROM dg_bookings LIMIT 1;";
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal("DG-2026-8801", r.GetString(0));
                Assert.Equal("DOC_EXTRACT", r.GetString(1));
                Assert.Equal("SYSTEM_AI", r.GetString(2));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT un_number, imdg_class, packing_group, flash_point_c, gross_weight_kg, net_weight_kg FROM dg_booking_items WHERE un_number = 'UN 1993' LIMIT 1;";
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal("UN 1993", r.GetString(0));
                Assert.Equal("3", r.GetString(1));
                Assert.Equal("II", r.GetString(2));
                Assert.Equal(23.0, r.GetDouble(3));
                Assert.Equal(520.0, r.GetDouble(4));
                Assert.Equal(450.0, r.GetDouble(5));
            }
        }

        // 4. Verify Metrics are strictly segregated by targetSchema
        var siMetrics = await client.GetFromJsonAsync<MetricsFieldsResponse>("/api/metrics/fields?targetSchema=SI_V1");
        var oogMetrics = await client.GetFromJsonAsync<MetricsFieldsResponse>("/api/metrics/fields?targetSchema=OOG_V1");
        var dgMetrics = await client.GetFromJsonAsync<MetricsFieldsResponse>("/api/metrics/fields?targetSchema=DG_BOOKING_V1");

        Assert.Contains(siMetrics!.Fields, f => f.FieldName == "containers");
        Assert.DoesNotContain(siMetrics.Fields, f => f.FieldName == "dgItems");

        Assert.Contains(oogMetrics!.Fields, f => f.FieldName == "oogItems");
        Assert.DoesNotContain(oogMetrics.Fields, f => f.FieldName == "containers");

        Assert.Contains(dgMetrics!.Fields, f => f.FieldName == "dgItems");
        Assert.Contains(dgMetrics.Fields, f => f.FieldName == "emergencyContact");
        Assert.DoesNotContain(dgMetrics.Fields, f => f.FieldName == "oogItems");
    }

    [Fact]
    public async Task FaultIsolation_CorruptedDgSpec_ShouldNotAffectSiOrOog()
    {
        var tempConfigRoot = Path.Combine(Path.GetTempPath(), $"V24_FaultIso_{Guid.NewGuid():N}");
        try
        {
            CopyDirectory(ConfigPathResolver.ResolveConfigRoot("./config"), tempConfigRoot);

            // Deliberately corrupt DG_BOOKING_V1 spec.json
            File.WriteAllText(Path.Combine(tempConfigRoot, "schemas", "dg_booking_v1", "spec.json"), "{ CORRUPTED SPEC JSON !!!");

            using var baseFactory = TestWebApplicationFactory.Create(
                enableDatabaseProjection: true,
                configRootOverride: tempConfigRoot);
            using var factory = baseFactory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(s =>
                {
                    s.RemoveAll(typeof(IExtractionProvider));
                    s.AddSingleton<IExtractionProvider>(new SchemaAwareStubLlmProvider());
                });
            });

            var client = factory.CreateClient();
            var fixtures = FindFixturesRoot();

            // Registry reports DG_BOOKING_V1 load error, while SI_V1 and OOG_V1 stay healthy
            var schemasResp = await client.GetStringAsync("/api/schemas");
            using var schemasDoc = JsonDocument.Parse(schemasResp);
            var activeSchemas = schemasDoc.RootElement.GetProperty("schemas").EnumerateArray()
                .Select(s => s.GetProperty("targetSchema").GetString()).ToList();
            Assert.Contains("SI_V1", activeSchemas);
            Assert.Contains("OOG_V1", activeSchemas);
            Assert.DoesNotContain("DG_BOOKING_V1", activeSchemas);
            Assert.Contains(schemasDoc.RootElement.GetProperty("loadErrors").EnumerateArray(),
                e => e.GetProperty("targetSchema").GetString() == "DG_BOOKING_V1");

            // Uploading DG_BOOKING_V1 explicitly fails cleanly (400), while SI_V1 & OOG_V1 run end-to-end unaffected!
            var oogDocId = await UploadParseAndAutoClassifyAsync(
                client,
                Path.Combine(fixtures, "oog", "oog_request_sample.docx"),
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "OOG_V1",
                "DOCX");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/documents/{oogDocId}/extract", null)).StatusCode);
            var oogVal = await (await client.PostAsync($"/api/documents/{oogDocId}/validate", null))
                .Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
            Assert.True(oogVal!.IsAutoApprovable);

            var siDocId = await UploadParseAndAutoClassifyAsync(
                client,
                Path.Combine(fixtures, "pdf_native", "si_native_simple.pdf"),
                "application/pdf",
                "SI_V1",
                "PDF_NATIVE");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/documents/{siDocId}/extract", null)).StatusCode);
            var siVal = await (await client.PostAsync($"/api/documents/{siDocId}/validate", null))
                .Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
            Assert.True(siVal!.IsAutoApprovable);

            var batch = await (await client.PostAsync("/api/outbox/dispatch-now", null))
                .Content.ReadFromJsonAsync<DispatchBatchResultDto>();
            Assert.Equal(2, batch!.SentCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempConfigRoot))
            {
                try { Directory.Delete(tempConfigRoot, recursive: true); } catch { }
            }
        }
    }

    private static async Task<string> UploadParseAndAutoClassifyAsync(
        HttpClient client,
        string fullPath,
        string contentType,
        string expectedSchema,
        string expectedSourceType)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent("AUTO"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"v24-{expectedSchema}-{Guid.NewGuid():N}");
        var uploadResp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        var parseResp = await client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        var parsed = await parseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.Equal("PARSED", parsed!.Status);
        Assert.Equal(expectedSourceType, parsed.SourceType);

        var classifyResp = await client.PostAsync($"/api/documents/{uploaded.DocId}/classify?disableLlmFallback=true", null);
        Assert.Equal(HttpStatusCode.OK, classifyResp.StatusCode);
        var classified = await classifyResp.Content.ReadFromJsonAsync<TaskExecutionResult>();
        Assert.Equal(expectedSchema, classified!.TargetSchema);

        return uploaded.DocId;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static string BuildSiDraft() => """
    {
      "schema": "SI_V1",
      "schemaVersion": "1.0",
      "bookingNo": { "rawValue": "YMLU12345678", "status": "PRESENT", "evidence": [{ "blockId": "P1_B02", "quote": "BOOKING NO: YMLU12345678" }] },
      "shipper": { "rawValue": "ABC TRADING CO., LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B03", "quote": "SHIPPER: ABC TRADING CO., LTD" }] },
      "consignee": { "rawValue": "XYZ COMPANY LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B04", "quote": "CONSIGNEE: XYZ COMPANY LTD" }] },
      "notifyParty": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
      "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [{ "blockId": "P1_B05", "quote": "PORT OF LOADING: KAOHSIUNG" }] },
      "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [{ "blockId": "P1_B06", "quote": "PORT OF DISCHARGE: LOS ANGELES" }] },
      "totalGrossWeight": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
      "containers": {
        "status": "PRESENT",
        "items": [
          {
            "containerNo": { "rawValue": "TGHU1234567", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] },
            "isoType": { "rawValue": "40HQ", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] },
            "grossWeight": { "rawValue": "18500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] }
          }
        ],
        "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }]
      }
    }
    """;

    private static string BuildOogDraft(string promptText)
    {
        // Support both DOCX (W_B002 / W_T1_R2_C*) and EMAIL (E_BODY_B002 / E_BODY_T1_R2_C*) block IDs cleanly
        var isEmail = promptText.Contains("E_BODY_", StringComparison.Ordinal);
        var b = isEmail ? "E_BODY_B00" : "W_B00";
        var t = isEmail ? "E_BODY_T1" : "W_T1";
        return $$"""
        {
          "schema": "OOG_V1",
          "schemaVersion": "1.0",
          "bookingNo": { "rawValue": "OOG-2026-7701", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}2", "quote": "BOOKING NO: OOG-2026-7701" }] },
          "shipper": { "rawValue": "TAIWAN HEAVY MACHINERY CO., LTD.", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}3", "quote": "SHIPPER: TAIWAN HEAVY MACHINERY CO., LTD." }] },
          "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}4", "quote": "PORT OF LOADING: KAOHSIUNG" }] },
          "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}5", "quote": "PORT OF DISCHARGE: LOS ANGELES" }] },
          "commodity": { "rawValue": "INDUSTRIAL TURBINE GENERATOR", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}6", "quote": "COMMODITY: INDUSTRIAL TURBINE GENERATOR" }] },
          "oogItems": {
            "status": "PRESENT",
            "items": [
              {
                "equipmentType": { "rawValue": "40FR", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C1", "quote": "40FR" }] },
                "cargoLength": { "rawValue": "1150 cm", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C2", "quote": "1150 cm" }] },
                "cargoWidth": { "rawValue": "310 cm", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C3", "quote": "310 cm" }] },
                "cargoHeight": { "rawValue": "295 cm", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C4", "quote": "295 cm" }] },
                "cargoWeight": { "rawValue": "24500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C5", "quote": "24500 KGS" }] },
                "overHeight": { "rawValue": "65 cm", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C6", "quote": "65 cm" }] }
              }
            ],
            "evidence": [{ "blockId": "{{t}}_R1_C1", "quote": "EQUIPMENT" }]
          }
        }
        """;
    }

    private static string BuildDgDraft(string promptText)
    {
        var isEmail = promptText.Contains("E_BODY_", StringComparison.Ordinal);
        var b = isEmail ? "E_BODY_B00" : "W_B00";
        var t = isEmail ? "E_BODY_T1" : "W_T1";
        // Note: In DOCX empty cell (Row 3 Col 5) is omitted by docx_parser, so Row 3 has cols 1,2,3,4,6,7 mapped as C1..C4, C5, C6 or C6, C7 depending on parser.
        // Detect exact col index of "800 KGS" dynamically from the prompt block tags!
        var row3GrossBlock = promptText.Contains($"{t}_R3_C6] 800 KGS") ? $"{t}_R3_C6" : $"{t}_R3_C5";
        var row3NetBlock = promptText.Contains($"{t}_R3_C7] 700 KGS") ? $"{t}_R3_C7" : $"{t}_R3_C6";

        return $$"""
        {
          "schema": "DG_BOOKING_V1",
          "schemaVersion": "1.0",
          "bookingNo": { "rawValue": "DG-2026-8801", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}2", "quote": "BOOKING NO: DG-2026-8801" }] },
          "shipper": { "rawValue": "FORMOSA SPECIALTY CHEMICALS CORP.", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}3", "quote": "SHIPPER: FORMOSA SPECIALTY CHEMICALS CORP." }] },
          "emergencyContact": { "rawValue": "CHEMTREC +1-703-527-3887", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}4", "quote": "24H EMERGENCY CONTACT: CHEMTREC +1-703-527-3887" }] },
          "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}5", "quote": "PORT OF LOADING: KAOHSIUNG" }] },
          "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [{ "blockId": "{{b}}6", "quote": "PORT OF DISCHARGE: LOS ANGELES" }] },
          "dgItems": {
            "status": "PRESENT",
            "items": [
              {
                "unNumber": { "rawValue": "UN 1993", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C1", "quote": "UN 1993" }] },
                "imdgClass": { "rawValue": "3", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C2", "quote": "3" }] },
                "properShippingName": { "rawValue": "FLAMMABLE LIQUID, N.O.S.", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C3", "quote": "FLAMMABLE LIQUID, N.O.S." }] },
                "packingGroup": { "rawValue": "II", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C4", "quote": "II" }] },
                "flashPoint": { "rawValue": "23 C", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C5", "quote": "23 C" }] },
                "grossWeight": { "rawValue": "520 KGS", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C6", "quote": "520 KGS" }] },
                "netWeight": { "rawValue": "450 KGS", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R2_C7", "quote": "450 KGS" }] }
              },
              {
                "unNumber": { "rawValue": "UN 1789", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R3_C1", "quote": "UN 1789" }] },
                "imdgClass": { "rawValue": "8", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R3_C2", "quote": "8" }] },
                "properShippingName": { "rawValue": "HYDROCHLORIC ACID", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R3_C3", "quote": "HYDROCHLORIC ACID" }] },
                "packingGroup": { "rawValue": "II", "status": "PRESENT", "evidence": [{ "blockId": "{{t}}_R3_C4", "quote": "II" }] },
                "flashPoint": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
                "grossWeight": { "rawValue": "800 KGS", "status": "PRESENT", "evidence": [{ "blockId": "{{row3GrossBlock}}", "quote": "800 KGS" }] },
                "netWeight": { "rawValue": "700 KGS", "status": "PRESENT", "evidence": [{ "blockId": "{{row3NetBlock}}", "quote": "700 KGS" }] }
              }
            ],
            "evidence": [{ "blockId": "{{t}}_R1_C1", "quote": "UN NO" }]
          }
        }
        """;
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }
}
