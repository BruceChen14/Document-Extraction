using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocExtraction.Tests.Integration.Api;

public class ExtractionResultsApiTests
{
    [Fact]
    public async Task ExtractionResultsEndpoints_ReturnTableDrivenRowsAndSupportGithubPagesCors()
    {
        using var factory = TestWebApplicationFactory.Create(enableDatabaseProjection: true);
        using var client = factory.CreateClient();

        // Seed a DG_REQUEST_V1 document with DraftJson + VerifiedExtractionJson
        const string docId = "DOC-20261229-INT001";
        var draftJson = """
        {
          "schema": "DG_REQUEST_V1",
          "schemaVersion": "1.0",
          "operator": { "rawValue": "TSL", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p1", "quote": "Operator: TSL" }] },
          "bookingRef": { "rawValue": "BK-INT-999", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p2", "quote": "Booking: BK-INT-999" }] },
          "voyages": {
            "status": "PRESENT",
            "items": [
              {
                "vessel": { "rawValue": "YM ENLIGHTENMENT", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "voyage": { "rawValue": "093S", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "pol": { "rawValue": "KRPUS", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "dport": { "rawValue": "TWKHH", "status": "PRESENT", "origin": "MODEL", "evidence": [] }
              }
            ],
            "evidence": []
          },
          "containers": {
            "status": "PRESENT",
            "items": [
              {
                "containerCount": { "rawValue": "2", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "containerSize": { "rawValue": "20", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "containerType": { "rawValue": "GP", "status": "PRESENT", "origin": "MODEL", "evidence": [] }
              }
            ],
            "evidence": []
          },
          "goods": {
            "status": "PRESENT",
            "items": [
              {
                "unNo": { "rawValue": "2794", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "imdgClass": { "rawValue": "8", "status": "PRESENT", "origin": "MODEL", "evidence": [] },
                "psn": { "rawValue": "BATTERIES, WET, FILLED WITH ACID", "status": "PRESENT", "origin": "MODEL", "evidence": [] }
              }
            ],
            "evidence": []
          },
          "segGroups": { "status": "NOT_FOUND", "items": [], "evidence": [] }
        }
        """;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocEngineDbContext>();
            var doc = new Document
            {
                DocId = docId,
                IdempotencyKey = $"key-{docId}",
                SourceType = SourceType.EMAIL,
                TargetSchema = "DG_REQUEST_V1",
                SchemaVersion = "1.0",
                OriginalFilename = "dg_integration_test.eml",
                RawFilePath = "raw/test.eml",
                Sha256 = "abc123",
                ModelName = "dg-request-phi4-mini:v3",
                ModelProfileId = "dg-request-v1-lora-phi4mini-v3",
                InferenceMode = "finetuned",
                DraftJson = draftJson,
                ReceivedAt = DateTime.UtcNow,
                ExtractedAt = DateTime.UtcNow
            };
            doc.TransitionTo(DocumentStatus.PARSING, "PARSE_STARTED");
            doc.TransitionTo(DocumentStatus.PARSED, "PARSE_COMPLETED");
            doc.TransitionTo(DocumentStatus.EXTRACTING, "EXTRACT_STARTED");
            doc.TransitionTo(DocumentStatus.EXTRACTED, "EXTRACT_COMPLETED");
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
        }

        // 1. Verify CORS + Private Network Access preflight for GitHub Pages
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/extraction-results");
        preflight.Headers.Add("Origin", "https://brucechen14.github.io");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Private-Network", "true");
        var preflightResp = await client.SendAsync(preflight);
        Assert.True(
            preflightResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins) &&
            origins.Contains("https://brucechen14.github.io"));
        Assert.True(
            preflightResp.Headers.TryGetValues("Access-Control-Allow-Private-Network", out var pna) &&
            pna.Contains("true"));

        // 2. Verify list endpoint
        var listResp = await client.GetAsync("/api/extraction-results?targetSchema=DG_REQUEST_V1&search=BK-INT-999");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listData = await listResp.Content.ReadFromJsonAsync<ExtractionResultListResponse>();
        Assert.NotNull(listData);
        Assert.Equal(1, listData!.Total);
        Assert.Equal(docId, listData.Items[0].DocId);
        Assert.Equal("BK-INT-999", listData.Items[0].HeaderPreview["REQUEST_REF"]);

        // 3. Verify detail endpoint returns all 5 DG_REQUEST_V1 tables with exact DDL columns
        var detailResp = await client.GetAsync($"/api/extraction-results/{docId}?includeRepresentation=false");
        Assert.Equal(HttpStatusCode.OK, detailResp.StatusCode);
        var detail = await detailResp.Content.ReadFromJsonAsync<TableDrivenExtractionResultResponse>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(detail);
        Assert.Equal(5, detail!.Tables.Count);
        Assert.Equal("POWER_AUTOMATE_DGREQUEST_HEADER", detail.Tables[0].TableName);
        Assert.Equal("BK-INT-999", detail.Tables[0].ModelRows[0].Cells["REQUEST_REF"].Value);

        var goodsTable = detail.Tables.Single(t => t.TableName == "POWER_AUTOMATE_DGREQUEST_GOODS");
        Assert.Single(goodsTable.ModelRows);
        Assert.Equal("2794", goodsTable.ModelRows[0].Cells["REQUEST_UNNO"].Value);
        Assert.Equal("8", goodsTable.ModelRows[0].Cells["REQUEST_CLASS"].Value);
    }
}
