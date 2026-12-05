using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace DocExtraction.Tests.Integration.Api;

public class DocumentExtractionApiTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly string _fixturesRoot;
    private readonly ITestOutputHelper _output;

    public DocumentExtractionApiTests(TestWebApplicationFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _client.Timeout = TimeSpan.FromMinutes(3);
        _fixturesRoot = FindFixturesRoot();
        _output = output;
    }

    private static string FindFixturesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "fixtures");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate tests/fixtures directory.");
    }

    private async Task<string> UploadAndParseFixtureAsync(string relativeFixturePath, string contentType)
    {
        var fullPath = Path.Combine(_fixturesRoot, relativeFixturePath);
        var bytes = await File.ReadAllBytesAsync(fullPath);

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(fileContent, "File", Path.GetFileName(fullPath));
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        req.Headers.Add("Idempotency-Key", $"extract-test-{Guid.NewGuid():N}");

        var uploadResp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();
        Assert.NotNull(uploaded);

        var parseResp = await _client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);
        Assert.Equal(HttpStatusCode.OK, parseResp.StatusCode);
        var parsed = await parseResp.Content.ReadFromJsonAsync<ParseDocumentApiResponse>();
        Assert.Equal("PARSED", parsed!.Status);

        return uploaded.DocId;
    }

    [Fact]
    public async Task CanonicalSamplesApi_ShouldSeedListCreateAndToggleActive()
    {
        var listResp = await _client.GetAsync("/api/canonical-samples?targetSchema=SI_V1");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);

        using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
        Assert.True(listDoc.RootElement.GetArrayLength() >= 3, "Expected at least 3 seeded SI_V1 canonical samples.");

        // Create a new canonical sample
        var createResp = await _client.PostAsJsonAsync("/api/canonical-samples", new CreateCanonicalSampleRequest
        {
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            SourceType = "PDF_SCANNED",
            SampleName = $"Custom_Sample_{Guid.NewGuid():N}",
            DerivedText = "[P1_B01] BOOKING NO: TEST001",
            ExpectedJson = "{\"schema\":\"SI_V1\",\"schemaVersion\":\"1.0\"}",
            IsActive = true,
            DisplayOrder = 99
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var createdId = createdDoc.RootElement.GetProperty("id").GetInt32();

        // Deactivate it
        var patchResp = await _client.PatchAsJsonAsync($"/api/canonical-samples/{createdId}/active", new UpdateCanonicalSampleActiveRequest { IsActive = false });
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);
        using var patchedDoc = JsonDocument.Parse(await patchResp.Content.ReadAsStringAsync());
        Assert.False(patchedDoc.RootElement.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Extract_ExceedingMaxInputTokens_ShouldRouteToPendingReviewWithoutTruncation()
    {
        using var smallLimitFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(ExtractionOptions));
                services.AddSingleton(new ExtractionOptions
                {
                    PromptVersion = "SI_V1_PROMPT_1",
                    CanonicalSampleLimit = 3,
                    MaxInputTokens = 50 // Intentionally smaller than any real prompt
                });
            });
        });

        var client = smallLimitFactory.CreateClient();
        var fullPath = Path.Combine(_fixturesRoot, "pdf_native", "si_native_simple.pdf");
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(fullPath));
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        form.Add(fileContent, "File", "si_native_simple.pdf");
        form.Add(new StringContent("SI_V1"), "TargetSchema");
        form.Add(new StringContent("1.0"), "SchemaVersion");

        var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/documents/upload") { Content = form };
        uploadReq.Headers.Add("Idempotency-Key", $"too-long-{Guid.NewGuid():N}");
        var uploadResp = await client.SendAsync(uploadReq);
        var uploaded = await uploadResp.Content.ReadFromJsonAsync<UploadDocumentResponse>();

        await client.PostAsync($"/api/documents/{uploaded!.DocId}/parse", null);

        var extractResp = await client.PostAsync($"/api/documents/{uploaded.DocId}/extract", null);
        Assert.Equal(HttpStatusCode.OK, extractResp.StatusCode);
        var extracted = await extractResp.Content.ReadFromJsonAsync<ExtractDocumentApiResponse>();
        Assert.NotNull(extracted);
        Assert.Equal("PENDING_REVIEW", extracted!.Status);
        Assert.Equal("DOCUMENT_TOO_LONG", extracted.ErrorCode);
    }

    [Fact]
    public async Task Extract_NativeTablePdf_WithRealOllama_Llama31_FewShot()
    {
        var docId = await UploadAndParseFixtureAsync(Path.Combine("pdf_native", "si_native_table.pdf"), "application/pdf");

        var resp = await _client.PostAsync($"/api/documents/{docId}/extract?model=llama3.1:latest&useFewShot=true", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var extracted = await resp.Content.ReadFromJsonAsync<ExtractDocumentApiResponse>();
        Assert.NotNull(extracted);
        Assert.Equal("EXTRACTED", extracted!.Status);
        Assert.Equal("llama3.1:latest", extracted.ModelName);
        Assert.Equal("SI_V1_PROMPT_1", extracted.PromptVersion);
        Assert.NotNull(extracted.DraftJson);

        _output.WriteLine($"[llama3.1:latest Few-shot] durationMs={extracted.DurationMs}, tokens~={extracted.EstimatedInputTokens}, samples={extracted.CanonicalSampleCount}");
        _output.WriteLine(extracted.DraftJson);

        // Verify DerivedText persisted & retrievable
        var derivedResp = await _client.GetAsync($"/api/documents/{docId}/derived-text");
        Assert.Equal(HttpStatusCode.OK, derivedResp.StatusCode);
        var derivedText = await derivedResp.Content.ReadAsStringAsync();
        Assert.Contains("[TARGET:P1_T1_R2_C1] TGHU1234567", derivedText);

        AssertValidSiV1Draft(extracted.DraftJson!, expectedBookingNo: "YMLU88776655", expectedPolRaw: "KAOHSIUNG", expectedPodRaw: "LOS ANGELES");
    }

    [Fact]
    public async Task Extract_NativeTablePdf_WithRealOllama_Qwen25Coder_FewShot()
    {
        var docId = await UploadAndParseFixtureAsync(Path.Combine("pdf_native", "si_native_table.pdf"), "application/pdf");

        var resp = await _client.PostAsync($"/api/documents/{docId}/extract?model=qwen2.5-coder:7b&useFewShot=true", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var extracted = await resp.Content.ReadFromJsonAsync<ExtractDocumentApiResponse>();
        Assert.NotNull(extracted);
        Assert.Equal("EXTRACTED", extracted!.Status);
        Assert.Equal("qwen2.5-coder:7b", extracted.ModelName);
        Assert.NotNull(extracted.DraftJson);

        _output.WriteLine($"[qwen2.5-coder:7b Few-shot] durationMs={extracted.DurationMs}, tokens~={extracted.EstimatedInputTokens}, samples={extracted.CanonicalSampleCount}");
        _output.WriteLine(extracted.DraftJson);

        AssertValidSiV1Draft(extracted.DraftJson!, expectedBookingNo: "YMLU88776655", expectedPolRaw: "KAOHSIUNG", expectedPodRaw: "LOS ANGELES");
    }

    [Fact]
    public async Task Extract_NativeSimplePdf_ZeroShotBaseline_WithRealOllama()
    {
        var docId = await UploadAndParseFixtureAsync(Path.Combine("pdf_native", "si_native_simple.pdf"), "application/pdf");

        var resp = await _client.PostAsync($"/api/documents/{docId}/extract?model=llama3.1:latest&useFewShot=false", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var extracted = await resp.Content.ReadFromJsonAsync<ExtractDocumentApiResponse>();
        Assert.NotNull(extracted);
        Assert.Equal("EXTRACTED", extracted!.Status);
        Assert.Equal(0, extracted.CanonicalSampleCount);
        Assert.NotNull(extracted.DraftJson);

        _output.WriteLine($"[llama3.1:latest Zero-shot] durationMs={extracted.DurationMs}");
        AssertValidSiV1Draft(extracted.DraftJson!, expectedBookingNo: "YMLU12345678", expectedPolRaw: "KAOHSIUNG", expectedPodRaw: "LOS ANGELES");
    }

    private static void AssertValidSiV1Draft(string draftJson, string expectedBookingNo, string expectedPolRaw, string expectedPodRaw)
    {
        using var doc = JsonDocument.Parse(draftJson);
        var root = doc.RootElement;

        Assert.Equal("SI_V1", root.GetProperty("schema").GetString());
        Assert.Equal("1.0", root.GetProperty("schemaVersion").GetString());

        var booking = root.GetProperty("bookingNo");
        Assert.Equal("PRESENT", booking.GetProperty("status").GetString());
        Assert.Contains(expectedBookingNo, booking.GetProperty("rawValue").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        AssertHasValidTargetEvidence(booking);

        var pol = root.GetProperty("portOfLoading");
        Assert.Equal("PRESENT", pol.GetProperty("status").GetString());
        // Must remain raw port name (NOT converted to UN/LOCODE like TWKHH)
        Assert.Contains(expectedPolRaw, pol.GetProperty("rawValue").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TWKHH", pol.GetProperty("rawValue").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        AssertHasValidTargetEvidence(pol);

        var pod = root.GetProperty("portOfDischarge");
        Assert.Equal("PRESENT", pod.GetProperty("status").GetString());
        Assert.Contains(expectedPodRaw, pod.GetProperty("rawValue").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
        AssertHasValidTargetEvidence(pod);

        var containers = root.GetProperty("containers");
        Assert.Equal("PRESENT", containers.GetProperty("status").GetString());
        Assert.True(containers.GetProperty("items").GetArrayLength() >= 1);

        // Must never leak EXAMPLE block IDs anywhere in the output
        Assert.DoesNotContain("EXAMPLE_0", draftJson, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertHasValidTargetEvidence(JsonElement field)
    {
        var evidence = field.GetProperty("evidence");
        Assert.True(evidence.GetArrayLength() >= 1, "PRESENT field must have at least one evidence item.");
        foreach (var item in evidence.EnumerateArray())
        {
            var blockId = item.GetProperty("blockId").GetString() ?? "";
            var quote = item.GetProperty("quote").GetString() ?? "";
            Assert.False(string.IsNullOrWhiteSpace(blockId));
            Assert.False(string.IsNullOrWhiteSpace(quote));
            Assert.DoesNotContain("EXAMPLE", blockId, StringComparison.OrdinalIgnoreCase);
        }
    }
}
