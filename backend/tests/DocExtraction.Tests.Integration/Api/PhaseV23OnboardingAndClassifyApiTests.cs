using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.SchemaSpec;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class PhaseV23OnboardingAndClassifyApiTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly string _fixturesRoot;

    public PhaseV23OnboardingAndClassifyApiTests(TestWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
        _fixturesRoot = FindFixturesRoot();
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
    public async Task DraftFromDdlAndValidateSpecEndpoints_ShouldReturnValidDraftAndCatchInvalidMapping()
    {
        var ddl = """
            CREATE TABLE oog_requests (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                booking_no TEXT NOT NULL,
                shipper_name TEXT NOT NULL,
                port_of_loading TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE TABLE oog_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                request_id INTEGER NOT NULL REFERENCES oog_requests(id),
                line_no INTEGER NOT NULL,
                equipment_type TEXT NOT NULL,
                cargo_length_cm REAL NOT NULL,
                cargo_weight_kg REAL NOT NULL
            );
            """;

        var draftResp = await _client.PostAsJsonAsync("/api/schemas/draft-from-ddl", new DdlDraftGenerationRequest
        {
            TargetSchema = "OOG_V1",
            DisplayName = "Out of Gauge Request",
            DdlSql = ddl
        });
        Assert.Equal(HttpStatusCode.OK, draftResp.StatusCode);

        var draft = await draftResp.Content.ReadFromJsonAsync<DdlDraftGenerationResult>();
        Assert.NotNull(draft);
        Assert.Equal("OOG_V1", draft!.DraftSpec.TargetSchema);
        Assert.Equal("oog_requests", draft.DraftSpec.Header.TargetTable);
        Assert.Single(draft.DraftSpec.ChildGroups);
        Assert.Equal("oog_items", draft.DraftSpec.ChildGroups[0].TargetTable);
        Assert.Equal("request_id", draft.DraftSpec.ChildGroups[0].ForeignKeyColumn);
        Assert.Contains("oog_requests.created_at", draft.FilteredSystemColumns);
        Assert.Contains("\"cargoLength\"", draft.SampleOutputPreview);

        // Validate finalized spec against DDL -> Valid
        var valOkResp = await _client.PostAsJsonAsync("/api/schemas/validate-spec", new
        {
            spec = draft.DraftSpec,
            ddlSql = ddl
        });
        Assert.Equal(HttpStatusCode.OK, valOkResp.StatusCode);
        var okReport = await valOkResp.Content.ReadFromJsonAsync<SpecValidationReport>();
        Assert.True(okReport!.IsValid);

        // Mutate a column to a nonexistent column -> Invalid
        draft.DraftSpec.Header.Fields[0].Column = "bad_column_name";
        var valBadResp = await _client.PostAsJsonAsync("/api/schemas/validate-spec", new
        {
            spec = draft.DraftSpec,
            ddlSql = ddl
        });
        Assert.Equal(HttpStatusCode.OK, valBadResp.StatusCode);
        var badReport = await valBadResp.Content.ReadFromJsonAsync<SpecValidationReport>();
        Assert.False(badReport!.IsValid);
    }

    [Fact]
    public async Task AutoSchemaUpload_ClassifyKnownSiAndReclassifyUnknown_AndSkipCoverEmail()
    {
        // 1. Upload SI PDF with TargetSchema = AUTO -> Parse -> Classify -> auto-routed to SI_V1
        var siPdfPath = Path.Combine(_fixturesRoot, "pdf_native", "si_native_simple.pdf");
        var siDocId = await UploadAndParseBytesAsync(await File.ReadAllBytesAsync(siPdfPath), "si_native_simple.pdf", "application/pdf", "AUTO");

        var classifyResp = await _client.PostAsync($"/api/documents/{siDocId}/classify?disableLlmFallback=true", null);
        Assert.Equal(HttpStatusCode.OK, classifyResp.StatusCode);
        var classifyResult = await classifyResp.Content.ReadFromJsonAsync<TaskExecutionResult>();
        Assert.NotNull(classifyResult);
        Assert.True(classifyResult!.Success);
        Assert.Equal("SI_V1", classifyResult.TargetSchema);

        var siDocDetail = await _client.GetStringAsync($"/api/documents/{siDocId}");
        using (var detailJson = JsonDocument.Parse(siDocDetail))
        {
            Assert.Equal("SI_V1", detailJson.RootElement.GetProperty("targetSchema").GetString());
            Assert.Equal("PARSED", detailJson.RootElement.GetProperty("status").GetString());
        }

        // 2. Upload ambiguous EML with AUTO -> Classify (rules only) -> PENDING_REVIEW -> Reclassify to SI_V1 -> PARSED
        var unknownEml = """
            From: alice@example.com
            To: bob@example.com
            Subject: Quick question
            Message-ID: <unknown-v23@example.com>
            Content-Type: text/plain; charset="utf-8"

            Hi Bob, please give me a call when you are back from lunch. Thanks!
            """;
        var unknownDocId = await UploadAndParseBytesAsync(Encoding.UTF8.GetBytes(unknownEml), "random_note.eml", "message/rfc822", "AUTO");

        var unknownClassifyResp = await _client.PostAsync($"/api/documents/{unknownDocId}/classify?disableLlmFallback=true", null);
        Assert.Equal(HttpStatusCode.OK, unknownClassifyResp.StatusCode);

        var unknownDetailText = await _client.GetStringAsync($"/api/documents/{unknownDocId}");
        using (var unknownDetail = JsonDocument.Parse(unknownDetailText))
        {
            Assert.Equal("PENDING_REVIEW", unknownDetail.RootElement.GetProperty("status").GetString());
            Assert.Contains("CLASSIFICATION_REQUIRED", unknownDetail.RootElement.GetProperty("validationErrors").GetString());
        }

        var reclassifyResp = await _client.PostAsJsonAsync($"/api/documents/{unknownDocId}/reclassify", new
        {
            targetSchema = "SI_V1",
            reviewer = "alice",
            autoExtract = false
        });
        Assert.Equal(HttpStatusCode.OK, reclassifyResp.StatusCode);
        using (var reclassJson = JsonDocument.Parse(await reclassifyResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("SI_V1", reclassJson.RootElement.GetProperty("targetSchema").GetString());
            Assert.Equal("PARSED", reclassJson.RootElement.GetProperty("status").GetString());
        }

        // 3. Upload short cover email WITH attachment -> Parse creates child attachment -> Classify marks parent SKIPPED
        var attEmlPath = Path.Combine(_fixturesRoot, "email", "si_email_with_attachments.eml");
        if (File.Exists(attEmlPath))
        {
            // Construct a minimal cover-only forwarding email carrying si_native_simple.pdf as attachment
            var pdfB64 = Convert.ToBase64String(await File.ReadAllBytesAsync(siPdfPath));
            var boundary = "BOUNDARY_V23_COVER";
            var coverEml =
                $"From: sender@shipper.com\r\n" +
                $"To: ops@carrier.com\r\n" +
                $"Subject: FW: Attached document\r\n" +
                $"Message-ID: <cover-{Guid.NewGuid():N}@shipper.com>\r\n" +
                $"MIME-Version: 1.0\r\n" +
                $"Content-Type: multipart/mixed; boundary=\"{boundary}\"\r\n\r\n" +
                $"--{boundary}\r\n" +
                $"Content-Type: text/plain; charset=\"utf-8\"\r\n\r\n" +
                $"Hi team, please find attached for your handling. Thanks!\r\n" +
                $"--{boundary}\r\n" +
                $"Content-Type: application/pdf; name=\"attached_si.pdf\"\r\n" +
                $"Content-Transfer-Encoding: base64\r\n" +
                $"Content-Disposition: attachment; filename=\"attached_si.pdf\"\r\n\r\n" +
                $"{pdfB64}\r\n" +
                $"--{boundary}--\r\n";

            var coverDocId = await UploadAndParseBytesAsync(Encoding.UTF8.GetBytes(coverEml), "cover_forward.eml", "message/rfc822", "AUTO");
            var coverClassify = await _client.PostAsync($"/api/documents/{coverDocId}/classify?disableLlmFallback=true", null);
            Assert.Equal(HttpStatusCode.OK, coverClassify.StatusCode);

            var coverDetailText = await _client.GetStringAsync($"/api/documents/{coverDocId}");
            using var coverDetail = JsonDocument.Parse(coverDetailText);
            Assert.Equal("SKIPPED", coverDetail.RootElement.GetProperty("status").GetString());
            Assert.Contains("COVER_EMAIL_ONLY", coverDetail.RootElement.GetProperty("classificationJson").GetString());
        }
    }

    [Fact]
    public async Task DocxUploadAndParse_ShouldProduceDocxSourceTypeAndStructuredBlocks()
    {
        // Generate a real .docx fixture using python-docx
        var tempDocx = Path.Combine(Path.GetTempPath(), $"v23_si_{Guid.NewGuid():N}.docx");
        try
        {
            var pyScript =
                "from docx import Document; import sys; " +
                "d = Document(); " +
                "d.add_paragraph('SHIPPING INSTRUCTION'); " +
                "d.add_paragraph('BOOKING NO: YMLU12345678'); " +
                "d.add_paragraph('SHIPPER: ABC TRADING CO., LTD'); " +
                "d.add_paragraph('CONSIGNEE: XYZ COMPANY LTD'); " +
                "d.add_paragraph('PORT OF LOADING: KAOHSIUNG'); " +
                "d.add_paragraph('PORT OF DISCHARGE: LOS ANGELES'); " +
                "t = d.add_table(rows=2, cols=3); " +
                "t.cell(0,0).text='CONTAINER NO'; t.cell(0,1).text='TYPE'; t.cell(0,2).text='GROSS WEIGHT'; " +
                "t.cell(1,0).text='TGHU1234567'; t.cell(1,1).text='40HQ'; t.cell(1,2).text='18500 KGS'; " +
                "d.save(sys.argv[1])";

            var psi = new ProcessStartInfo
            {
                FileName = @"C:\Users\chen0205\anaconda3\envs\ocr_312\python.exe",
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(pyScript);
            psi.ArgumentList.Add(tempDocx);

            using var proc = Process.Start(psi)!;
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);

            var docId = await UploadAndParseBytesAsync(
                await File.ReadAllBytesAsync(tempDocx),
                "si_sample.docx",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "AUTO");

            // Classify the DOCX automatically -> SI_V1!
            var classifyResp = await _client.PostAsync($"/api/documents/{docId}/classify?disableLlmFallback=true", null);
            Assert.Equal(HttpStatusCode.OK, classifyResp.StatusCode);

            var detailText = await _client.GetStringAsync($"/api/documents/{docId}");
            using var detailDoc = JsonDocument.Parse(detailText);
            Assert.Equal("DOCX", detailDoc.RootElement.GetProperty("sourceType").GetString());
            Assert.Equal("SI_V1", detailDoc.RootElement.GetProperty("targetSchema").GetString());

            var reprText = await _client.GetStringAsync($"/api/documents/{docId}/representation");
            Assert.Contains("W_B001", reprText);
            Assert.Contains("W_T1_R2_C1", reprText);
            Assert.Contains("TGHU1234567", reprText);
        }
        finally
        {
            if (File.Exists(tempDocx)) File.Delete(tempDocx);
        }
    }

    private async Task<string> UploadAndParseBytesAsync(byte[] bytes, string fileName, string contentType, string targetSchema)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "File", fileName);
        form.Add(new StringContent(targetSchema), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"v23-test-{Guid.NewGuid():N}");
        var uploadResp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        var parseResp = await _client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        var parsed = await parseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.Equal("PARSED", parsed!.Status);

        return uploaded.DocId;
    }
}
