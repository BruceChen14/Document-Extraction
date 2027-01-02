using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Validation;
using DocExtraction.Domain.Validation;
using Xunit;

namespace DocExtraction.Tests.Unit.Validation;

public class DgRequestV1ValidatorTests
{
    private sealed class StubMasterDataService : IMasterDataService
    {
        public MasterDataLookupResult LookupPort(string rawPortName) => new() { Found = true };
        public MasterDataLookupResult LookupContainerType(string rawContainerType) => new() { Found = true };
    }

    private sealed class StubConfigProvider : IExtractionConfigProvider
    {
        public string LoadSchemaJson(string targetSchema, string schemaVersion) => "{}";
        public string LoadSystemPrompt(string targetSchema, string promptVersion) => string.Empty;
        public string? LoadValidationRulesJson(string targetSchema) => null;
        public string? ResolveCanonicalSamplesSeedPath(string targetSchema) => null;
        public string? ResolveMasterDataPath(string fileName) => null;
    }

    private static DocumentTypeValidationContext BuildContext(
        string draftJson,
        string subject,
        string[] latestBodyLines,
        int extractedGoodsCount,
        int extractedContainerCount = 1)
    {
        using var doc = JsonDocument.Parse(draftJson);
        var rootClone = doc.RootElement.Clone();

        var repr = new DocumentRepresentationDto
        {
            DocId = "TEST-DG",
            SourceType = "EMAIL",
            TargetSchema = "DG_REQUEST_V1",
            Email = new EmailRepresentationDto
            {
                Headers = new EmailHeadersDto { Subject = subject },
                LatestBodyText = string.Join("\n", latestBodyLines),
                Blocks = latestBodyLines.Select((txt, idx) => new DocumentBlockDto
                {
                    BlockId = $"E_BODY_B{idx + 1:D3}",
                    Text = txt,
                    Section = "LATEST_BODY"
                }).ToList()
            }
        };

        var goodsRows = Enumerable.Range(0, extractedGoodsCount)
            .Select(_ => new Dictionary<string, object?> { ["unNo"] = "3082" })
            .ToList();
        var ctnrRows = Enumerable.Range(0, extractedContainerCount)
            .Select(_ => new Dictionary<string, object?> { ["containerSize"] = "20", ["containerType"] = "GP" })
            .ToList();

        return new DocumentTypeValidationContext
        {
            Spec = new DocumentSchemaSpec { TargetSchema = "DG_REQUEST_V1", ValidatorPlugin = DgRequestV1Validator.Key },
            Representation = repr,
            DraftRoot = rootClone,
            NormalizedData = new Dictionary<string, object?>(),
            HeaderNumericValues = new Dictionary<string, double?>(),
            NormalizedChildGroups = new Dictionary<string, List<Dictionary<string, object?>>>
            {
                ["goods"] = goodsRows,
                ["containers"] = ctnrRows
            },
            ChildNumericValues = new Dictionary<string, List<Dictionary<string, double?>>>(),
            Issues = new List<ValidationIssue>(),
            MasterDataService = new StubMasterDataService(),
            ConfigProvider = new StubConfigProvider()
        };
    }

    [Fact]
    public void Validate_UnderExtractedGoods_AddsBlockingError()
    {
        var body = new[]
        {
            "15: UN Number : 1866",
            "17: Proper Shipping Name : RESIN SOLUTION",
            "15: UN Number : 1866",
            "17: Proper Shipping Name : RESIN SOLUTION",
            "15: UN Number : 1866",
            "17: Proper Shipping Name : RESIN SOLUTION"
        };
        var ctx = BuildContext("""{"goods":{"items":[{},{}]}}""", "PASSG 20RF*1", body, extractedGoodsCount: 2);

        new DgRequestV1Validator().Validate(ctx);

        Assert.Contains(ctx.Issues, i =>
            i.ErrorCode == "INCOMPLETE_GOODS_EXTRACTION" &&
            i.Severity == ValidationSeverity.BLOCKING_ERROR &&
            i.FieldPath == "goods");
    }

    [Fact]
    public void Validate_CompleteGoods_PassesWithoutGoodsError()
    {
        var body = new[]
        {
            "15: UN Number : 3082",
            "17: Proper Shipping Name : ENVIRONMENTALLY HAZARDOUS SUBSTANCE",
            "15: UN Number : 3082",
            "17: Proper Shipping Name : ENVIRONMENTALLY HAZARDOUS SUBSTANCE"
        };
        var ctx = BuildContext("""{"goods":{"items":[{},{}]}}""", "CATSG 20GP*1", body, extractedGoodsCount: 2);

        new DgRequestV1Validator().Validate(ctx);

        Assert.DoesNotContain(ctx.Issues, i => i.ErrorCode == "INCOMPLETE_GOODS_EXTRACTION");
    }

    [Fact]
    public void Validate_CrossLineFlashPointLeak_AddsBlockingError()
    {
        var draft = """
        {
          "goods": {
            "items": [
              {
                "flashPoint": {
                  "rawValue": "31",
                  "status": "PRESENT",
                  "evidence": [{"blockId": "E_BODY_B040", "quote": "24: Packing Group / Packing Code : III/31HA1"}]
                }
              }
            ]
          }
        }
        """;
        var ctx = BuildContext(draft, "CATSG 20GP*1", new[] { "15: UN Number : 3082" }, extractedGoodsCount: 1);

        new DgRequestV1Validator().Validate(ctx);

        Assert.Contains(ctx.Issues, i =>
            i.ErrorCode == "SUSPICIOUS_FLASHPOINT_CROSSLINE" &&
            i.Severity == ValidationSeverity.BLOCKING_ERROR &&
            i.FieldPath == "goods.items[0].flashPoint");
    }

    [Fact]
    public void Validate_MultiTypeContainersUnderExtracted_AddsBlockingError()
    {
        var ctx = BuildContext(
            """{"goods":{"items":[{}]}}""",
            "PASSG YM CERTAINTY 089S JPHKT TWKHH 20GP*1 40GP*2 TSL DG booking Number 100BK6024462",
            new[] { "15: UN Number : 1263" },
            extractedGoodsCount: 1,
            extractedContainerCount: 1);

        new DgRequestV1Validator().Validate(ctx);

        Assert.Contains(ctx.Issues, i =>
            i.ErrorCode == "INCOMPLETE_CONTAINER_EXTRACTION" &&
            i.Severity == ValidationSeverity.BLOCKING_ERROR &&
            i.FieldPath == "containers");
    }
}
