using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Config;
using DocExtraction.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class SpecDrivenProjectionApiTests
{
    private const string ValidSiSimpleDraft = """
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

    private sealed class StubLlmProvider : IExtractionProvider
    {
        private readonly Func<ExtractionRequest, string> _jsonFactory;
        public string ProviderName => "StubLlm";
        public StubLlmProvider(Func<ExtractionRequest, string> jsonFactory) => _jsonFactory = jsonFactory;

        public Task<ExtractionProviderResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken = default)
        {
            var json = _jsonFactory(request);
            return Task.FromResult(new ExtractionProviderResult
            {
                Success = true,
                RawResponseContent = json,
                NormalizedJson = json,
                ModelName = request.ModelOverride ?? "stub-model",
                DurationMs = 10,
                PromptTokens = 100,
                CompletionTokens = 80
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

    private static async Task<string> UploadAndParseAsync(HttpClient client, string relativeFixturePath, string targetSchema)
    {
        var fullPath = Path.Combine(FindFixturesRoot(), relativeFixturePath);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent(targetSchema), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"spec-test-{targetSchema}-{Guid.NewGuid():N}");
        var uploadResp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        var parseResp = await client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        return uploaded.DocId;
    }

    [Fact]
    public async Task SchemasApi_ShouldListAndReturnSiV1SpecAndAutoGeneratedJsonSchema()
    {
        using var factory = TestWebApplicationFactory.Create();
        var client = factory.CreateClient();

        var listResp = await client.GetAsync("/api/schemas");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
        Assert.Contains(
            listDoc.RootElement.GetProperty("schemas").EnumerateArray(),
            s => s.GetProperty("targetSchema").GetString() == "SI_V1");

        var specResp = await client.GetAsync("/api/schemas/SI_V1?includeJsonSchema=true");
        Assert.Equal(HttpStatusCode.OK, specResp.StatusCode);
        using var specDoc = JsonDocument.Parse(await specResp.Content.ReadAsStringAsync());
        Assert.Equal("si_headers", specDoc.RootElement.GetProperty("spec").GetProperty("header").GetProperty("targetTable").GetString());
        Assert.Contains("bookingNo", specDoc.RootElement.GetProperty("extractionJsonSchema").GetString());
    }

    [Fact]
    public async Task OutboxDatabaseProjection_SiV1_ShouldIdempotentlyWriteSiHeadersAndSiContainersViaProjectionLinks()
    {
        using var factory = TestWebApplicationFactory.Create(enableDatabaseProjection: true);
        var client = factory.CreateClient();

        var docId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"), "SI_V1");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var doc = await db.Documents.FindAsync(docId);
            doc!.TransitionTo(DocumentStatus.EXTRACTING);
            doc.DraftJson = ValidSiSimpleDraft;
            doc.TransitionTo(DocumentStatus.EXTRACTED);
            await db.SaveChangesAsync();
        }

        // Validate -> AUTO_APPROVED -> DISPATCH_PENDING
        var valResp = await client.PostAsync($"/api/documents/{docId}/validate", null);
        Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);

        // Dispatch Outbox -> CompositeOutputRouter runs DatabaseTableOutputAdapter + FileOutputAdapter
        var dispatchResp = await client.PostAsync("/api/outbox/dispatch-now", null);
        Assert.Equal(HttpStatusCode.OK, dispatchResp.StatusCode);
        var batch = await dispatchResp.Content.ReadFromJsonAsync<DispatchBatchResultDto>();
        Assert.Equal(1, batch!.SentCount);
        Assert.Contains("db://si_headers/", batch.Results[0].Destination);

        // Verify si_headers, si_containers, and projection_links rows in SQLite
        await using (var conn = new SqliteConnection($"Data Source={factory.DbPath}"))
        {
            await conn.OpenAsync();
            await using var hdrCmd = conn.CreateCommand();
            hdrCmd.CommandText = "SELECT id, booking_no, pol_unlocode, pod_unlocode, data_source FROM si_headers;";
            await using var reader = await hdrCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var headerId = reader.GetInt64(0);
            Assert.Equal("YMLU12345678", reader.GetString(1));
            Assert.Equal("TWKHH", reader.GetString(2));
            Assert.Equal("USLAX", reader.GetString(3));
            Assert.Equal("DOC_EXTRACT", reader.GetString(4));
            Assert.False(await reader.ReadAsync(), "Expected exactly 1 si_headers row.");

            await using var cntCmd = conn.CreateCommand();
            cntCmd.CommandText = "SELECT si_header_id, line_no, container_no, iso_type, gross_weight_kg FROM si_containers;";
            await using var cReader = await cntCmd.ExecuteReaderAsync();
            Assert.True(await cReader.ReadAsync());
            Assert.Equal(headerId, cReader.GetInt64(0));
            Assert.Equal(1, cReader.GetInt32(1));
            Assert.Equal("TGHU1234567", cReader.GetString(2));
            Assert.Equal("45G1", cReader.GetString(3));
            Assert.Equal(18500.0, cReader.GetDouble(4));
            Assert.False(await cReader.ReadAsync());
        }

        // Simulate Outbox retry (re-invoking DatabaseTableOutputAdapter directly with same dispatchKey) -> MUST remain 1 row (idempotent UPDATE via projection_links)!
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var msg = await db.OutboxMessages.FirstAsync(m => m.DocId == docId);
            var router = scope.ServiceProvider.GetRequiredService<IOutputRouter>();
            var retryResult = await router.SendAsync(msg.DispatchKey, msg.PayloadJson);
            Assert.True(retryResult.Success, retryResult.ErrorMessage);
        }

        await using (var conn = new SqliteConnection($"Data Source={factory.DbPath}"))
        {
            await conn.OpenAsync();
            await using var countHdr = conn.CreateCommand();
            countHdr.CommandText = "SELECT COUNT(*) FROM si_headers;";
            Assert.Equal(1L, Convert.ToInt64(await countHdr.ExecuteScalarAsync()));

            await using var countCnt = conn.CreateCommand();
            countCnt.CommandText = "SELECT COUNT(*) FROM si_containers;";
            Assert.Equal(1L, Convert.ToInt64(await countCnt.ExecuteScalarAsync()));

            await using var countLinks = conn.CreateCommand();
            countLinks.CommandText = "SELECT COUNT(*) FROM projection_links WHERE doc_id = @d;";
            countLinks.Parameters.AddWithValue("@d", docId);
            Assert.Equal(1L, Convert.ToInt64(await countLinks.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task PureConfigNewSchema_ZeroPlugins_ShouldRunEndToEndWithoutAffectingSiV1()
    {
        var tempConfigRoot = Path.Combine(Path.GetTempPath(), $"V2_IsolatedConfig_{Guid.NewGuid():N}");
        try
        {
            CopyDirectory(ConfigPathResolver.ResolveConfigRoot("./config"), tempConfigRoot);

            // Register a brand-new pure-config schema CUSTOM_NOTICE_V1 (zero C# code/plugins) + a deliberately broken pack
            var customPackDir = Path.Combine(tempConfigRoot, "schemas", "custom_notice_v1");
            Directory.CreateDirectory(customPackDir);
            Directory.CreateDirectory(Path.Combine(tempConfigRoot, "schemas", "broken_pack_v1"));

            File.WriteAllText(Path.Combine(tempConfigRoot, "schemas", "schema_registry.json"), """
            {
              "registryVersion": "1.0",
              "schemas": [
                { "targetSchema": "SI_V1", "schemaVersion": "1.0", "packDirectory": "si_v1", "enabled": true },
                { "targetSchema": "CUSTOM_NOTICE_V1", "schemaVersion": "1.0", "packDirectory": "custom_notice_v1", "enabled": true },
                { "targetSchema": "BROKEN_PACK_V1", "schemaVersion": "1.0", "packDirectory": "broken_pack_v1", "enabled": true }
              ]
            }
            """);

            File.WriteAllText(Path.Combine(customPackDir, "spec.json"), """
            {
              "targetSchema": "CUSTOM_NOTICE_V1",
              "schemaVersion": "1.0",
              "displayName": "Custom Shipping Notice",
              "maturity": "DRAFT",
              "enabled": true,
              "validatorPlugin": null,
              "projectionPlugin": null,
              "header": {
                "targetTable": "custom_notices",
                "primaryKey": { "column": "id", "strategy": "AUTO_INCREMENT" },
                "constantColumns": { "source_tag": "V2_GENERIC" },
                "fields": [
                  { "key": "referenceNo", "label": "Reference No", "dataType": "string", "required": true, "column": "reference_no" },
                  { "key": "senderName", "label": "Sender Name", "dataType": "string", "required": true, "column": "sender_name" }
                ]
              },
              "childGroups": [
                {
                  "key": "noticeLines",
                  "label": "Notice Lines",
                  "targetTable": "custom_notice_lines",
                  "foreignKeyColumn": "notice_id",
                  "parentKeySource": "HEADER_PK",
                  "lineNoColumn": "line_no",
                  "required": true,
                  "fields": [
                    { "key": "unitCode", "label": "Unit Code", "dataType": "string", "regex": "^[A-Z]{4}\\d{7}$", "required": true, "column": "unit_code" },
                    { "key": "cargoWeight", "label": "Cargo Weight", "dataType": "weight_kg", "required": true, "column": "cargo_weight_kg", "rawColumn": "cargo_weight_raw" }
                  ]
                }
              ]
            }
            """);

            File.WriteAllText(Path.Combine(tempConfigRoot, "schemas", "broken_pack_v1", "spec.json"), "{ BROKEN JSON ");

            var customDraft = """
            {
              "schema": "CUSTOM_NOTICE_V1",
              "schemaVersion": "1.0",
              "referenceNo": { "rawValue": "YMLU12345678", "status": "PRESENT", "evidence": [{ "blockId": "P1_B02", "quote": "BOOKING NO: YMLU12345678" }] },
              "senderName": { "rawValue": "ABC TRADING CO., LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B03", "quote": "SHIPPER: ABC TRADING CO., LTD" }] },
              "noticeLines": {
                "status": "PRESENT",
                "items": [
                  {
                    "unitCode": { "rawValue": "TGHU1234567", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] },
                    "cargoWeight": { "rawValue": "18500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }] }
                  }
                ],
                "evidence": [{ "blockId": "P1_B07", "quote": "CONTAINER NO: TGHU1234567 / 40HQ / 18500 KGS" }]
              }
            }
            """;

            using var baseFactory = TestWebApplicationFactory.Create(
                enableDatabaseProjection: true,
                configRootOverride: tempConfigRoot);

            using var factory = baseFactory.WithWebHostBuilder(b =>
            {
                b.ConfigureServices(s =>
                {
                    s.RemoveAll(typeof(IExtractionProvider));
                    s.AddSingleton<IExtractionProvider>(new StubLlmProvider(req =>
                        req.TargetSchema == "CUSTOM_NOTICE_V1" ? customDraft : ValidSiSimpleDraft));
                });
            });

            var client = factory.CreateClient();

            // Create target business tables for CUSTOM_NOTICE_V1 in SQLite
            await using (var conn = new SqliteConnection($"Data Source={baseFactory.DbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS custom_notices (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        reference_no TEXT,
                        sender_name TEXT,
                        source_tag TEXT
                    );
                    CREATE TABLE IF NOT EXISTS custom_notice_lines (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        notice_id INTEGER NOT NULL,
                        line_no INTEGER NOT NULL,
                        unit_code TEXT,
                        cargo_weight_kg REAL,
                        cargo_weight_raw TEXT
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // 1. Verify Schema Registry loaded SI_V1 & CUSTOM_NOTICE_V1 while isolating BROKEN_PACK_V1
            var schemasResp = await client.GetAsync("/api/schemas");
            Assert.Equal(HttpStatusCode.OK, schemasResp.StatusCode);
            using var schemasDoc = JsonDocument.Parse(await schemasResp.Content.ReadAsStringAsync());
            var schemaNames = schemasDoc.RootElement.GetProperty("schemas").EnumerateArray()
                .Select(s => s.GetProperty("targetSchema").GetString()).ToList();
            Assert.Contains("SI_V1", schemaNames);
            Assert.Contains("CUSTOM_NOTICE_V1", schemaNames);
            Assert.DoesNotContain("BROKEN_PACK_V1", schemaNames);
            Assert.Contains(schemasDoc.RootElement.GetProperty("loadErrors").EnumerateArray(),
                e => e.GetProperty("targetSchema").GetString() == "BROKEN_PACK_V1");

            // 2. Run CUSTOM_NOTICE_V1 full lifecycle (Upload -> Parse -> Extract -> Validate -> AutoApprove -> Outbox DB Write)
            var customDocId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"), "CUSTOM_NOTICE_V1");
            var extractResp = await client.PostAsync($"/api/documents/{customDocId}/extract", null);
            Assert.Equal(HttpStatusCode.OK, extractResp.StatusCode);

            var valResp = await client.PostAsync($"/api/documents/{customDocId}/validate", null);
            Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
            var valDto = await valResp.Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
            Assert.True(valDto!.IsAutoApprovable, JsonSerializer.Serialize(valDto.Issues));

            // 3. Also run SI_V1 alongside it to verify zero cross-interference
            var siDocId = await UploadAndParseAsync(client, Path.Combine("pdf_native", "si_native_simple.pdf"), "SI_V1");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/documents/{siDocId}/extract", null)).StatusCode);
            var siVal = await (await client.PostAsync($"/api/documents/{siDocId}/validate", null))
                .Content.ReadFromJsonAsync<ValidateDocumentApiResponse>();
            Assert.True(siVal!.IsAutoApprovable);

            // 4. Dispatch Outbox -> each schema writes strictly to its own business tables
            var dispatchBatch = await (await client.PostAsync("/api/outbox/dispatch-now", null))
                .Content.ReadFromJsonAsync<DispatchBatchResultDto>();
            Assert.Equal(2, dispatchBatch!.SentCount);

            await using (var conn = new SqliteConnection($"Data Source={baseFactory.DbPath}"))
            {
                await conn.OpenAsync();
                await using var c1 = conn.CreateCommand();
                c1.CommandText = "SELECT reference_no, sender_name, source_tag FROM custom_notices;";
                await using var r1 = await c1.ExecuteReaderAsync();
                Assert.True(await r1.ReadAsync());
                Assert.Equal("YMLU12345678", r1.GetString(0));
                Assert.Equal("ABC TRADING CO., LTD", r1.GetString(1));
                Assert.Equal("V2_GENERIC", r1.GetString(2));

                await using var c2 = conn.CreateCommand();
                c2.CommandText = "SELECT unit_code, cargo_weight_kg FROM custom_notice_lines;";
                await using var r2 = await c2.ExecuteReaderAsync();
                Assert.True(await r2.ReadAsync());
                Assert.Equal("TGHU1234567", r2.GetString(0));
                Assert.Equal(18500.0, r2.GetDouble(1));

                await using var c3 = conn.CreateCommand();
                c3.CommandText = "SELECT COUNT(*) FROM si_headers;";
                Assert.Equal(1L, Convert.ToInt64(await c3.ExecuteScalarAsync()));
            }

            // 5. Verify Metrics API reports dynamic fields for CUSTOM_NOTICE_V1 (zero SI hardcoding!)
            var metricsFieldsResp = await client.GetAsync("/api/metrics/fields?targetSchema=CUSTOM_NOTICE_V1");
            Assert.Equal(HttpStatusCode.OK, metricsFieldsResp.StatusCode);
            var metricsFields = await metricsFieldsResp.Content.ReadFromJsonAsync<MetricsFieldsResponse>();
            Assert.NotNull(metricsFields);
            var fieldNames = metricsFields!.Fields.Select(f => f.FieldName).ToList();
            Assert.Contains("referenceNo", fieldNames);
            Assert.Contains("senderName", fieldNames);
            Assert.Contains("noticeLines", fieldNames);
            Assert.DoesNotContain("bookingNo", fieldNames);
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
