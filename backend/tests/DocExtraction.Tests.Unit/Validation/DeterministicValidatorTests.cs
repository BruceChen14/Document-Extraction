using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Validation;
using Xunit;

namespace DocExtraction.Tests.Unit.Validation;

public class DeterministicValidatorTests
{
    private class StubMasterDataService : IMasterDataService
    {
        public MasterDataLookupResult LookupPort(string rawPortName) => rawPortName.Trim().ToUpperInvariant() switch
        {
            "KAOHSIUNG" => new MasterDataLookupResult { Found = true, NormalizedCode = "TWKHH", CanonicalName = "KAOHSIUNG" },
            "LOS ANGELES" => new MasterDataLookupResult { Found = true, NormalizedCode = "USLAX", CanonicalName = "LOS ANGELES" },
            "AMBIGUOUS_PORT" => new MasterDataLookupResult { Found = true, IsAmbiguous = true, CandidateCodes = new() { "USLAX", "USLGB" } },
            _ => new MasterDataLookupResult { Found = false }
        };

        public MasterDataLookupResult LookupContainerType(string rawContainerType) => rawContainerType.Trim().ToUpperInvariant() switch
        {
            "40HQ" => new MasterDataLookupResult { Found = true, NormalizedCode = "45G1" },
            "20GP" => new MasterDataLookupResult { Found = true, NormalizedCode = "22G1" },
            "AMBIGUOUS_TYPE" => new MasterDataLookupResult { Found = true, IsAmbiguous = true, CandidateCodes = new() { "45G1", "42G1" } },
            _ => new MasterDataLookupResult { Found = false }
        };
    }

    private class StubConfigProvider : IExtractionConfigProvider
    {
        public string LoadSchemaJson(string targetSchema, string schemaVersion) => "{}";
        public string LoadSystemPrompt(string targetSchema, string promptVersion) => "";
        public string? LoadValidationRulesJson(string targetSchema) => null;
        public string? ResolveCanonicalSamplesSeedPath(string targetSchema) => null;
        public string? ResolveMasterDataPath(string fileName) => null;
    }

    private static DocumentRepresentationDto BuildSampleRepresentation() => new()
    {
        DocId = "DOC-VAL-001",
        SourceType = "PDF_NATIVE",
        Pages = new List<PageRepresentationDto>
        {
            new()
            {
                PageNum = 1,
                Blocks = new List<DocumentBlockDto>
                {
                    new() { BlockId = "P1_B01", Type = "text", Text = "BOOKING NO: YMLU12345678", ReadingOrder = 1, Bbox = new() { 0.1, 0.1, 0.5, 0.12 } },
                    new() { BlockId = "P1_B02", Type = "text", Text = "SHIPPER: ABC TRADING CO., LTD", ReadingOrder = 2 },
                    new() { BlockId = "P1_B03", Type = "text", Text = "CONSIGNEE: XYZ COMPANY LTD", ReadingOrder = 3 },
                    new() { BlockId = "P1_B04", Type = "text", Text = "PORT OF LOADING: KAOHSIUNG", ReadingOrder = 4 },
                    new() { BlockId = "P1_B05", Type = "text", Text = "PORT OF DISCHARGE: LOS ANGELES", ReadingOrder = 5 },
                    new() { BlockId = "P1_B06", Type = "text", Text = "PORT OF LOADING: AMBIGUOUS_PORT", ReadingOrder = 6 },
                    new() { BlockId = "P1_B07", Type = "text", Text = "PORT OF DISCHARGE: UNKNOWN_PORT", ReadingOrder = 7 },
                    new() { BlockId = "P1_B08", Type = "text", Text = "TOTAL GROSS WEIGHT: 25000 KGS", ReadingOrder = 8 },
                    new() { BlockId = "P1_T1_R2_C1", Type = "table_cell", Text = "TGHU1234567", ReadingOrder = 10, TableId = "P1_T1", Row = 2, Col = 1 },
                    new() { BlockId = "P1_T1_R2_C2", Type = "table_cell", Text = "40HQ", ReadingOrder = 11, TableId = "P1_T1", Row = 2, Col = 2 },
                    new() { BlockId = "P1_T1_R2_C3", Type = "table_cell", Text = "18500 KGS", ReadingOrder = 12, TableId = "P1_T1", Row = 2, Col = 3 },
                    new() { BlockId = "P1_T1_R3_C1", Type = "table_cell", Text = "CSQU3054383", ReadingOrder = 13, TableId = "P1_T1", Row = 3, Col = 1 },
                    new() { BlockId = "P1_T1_R3_C2", Type = "table_cell", Text = "AMBIGUOUS_TYPE", ReadingOrder = 14, TableId = "P1_T1", Row = 3, Col = 2 },
                    new() { BlockId = "P1_T1_R3_C3", Type = "table_cell", Text = "12000 BADUNIT", ReadingOrder = 15, TableId = "P1_T1", Row = 3, Col = 3 },
                    new() { BlockId = "P1_T1_R4_C1", Type = "table_cell", Text = "MSCU7654321", ReadingOrder = 16, TableId = "P1_T1", Row = 4, Col = 1 },
                    new() { BlockId = "P1_T1_R4_C2", Type = "table_cell", Text = "UNKNOWN_TYPE", ReadingOrder = 17, TableId = "P1_T1", Row = 4, Col = 2 }
                }
            }
        }
    };

    private static string BuildValidDraftJson() => """
    {
      "schema": "SI_V1",
      "schemaVersion": "1.0",
      "bookingNo": { "rawValue": "YMLU12345678", "status": "PRESENT", "evidence": [{ "blockId": "P1_B01", "quote": "BOOKING NO: YMLU12345678" }] },
      "shipper": { "rawValue": "ABC TRADING CO., LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B02", "quote": "SHIPPER: ABC TRADING CO., LTD" }] },
      "consignee": { "rawValue": "XYZ COMPANY LTD", "status": "PRESENT", "evidence": [{ "blockId": "P1_B03", "quote": "CONSIGNEE: XYZ COMPANY LTD" }] },
      "notifyParty": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
      "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [{ "blockId": "P1_B04", "quote": "PORT OF LOADING: KAOHSIUNG" }] },
      "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [{ "blockId": "P1_B05", "quote": "PORT OF DISCHARGE: LOS ANGELES" }] },
      "totalGrossWeight": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
      "containers": {
        "status": "PRESENT",
        "items": [
          {
            "containerNo": { "rawValue": "TGHU1234567", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C1", "quote": "TGHU1234567" }] },
            "isoType": { "rawValue": "40HQ", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C2", "quote": "40HQ" }] },
            "grossWeight": { "rawValue": "18500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C3", "quote": "18500 KGS" }] }
          }
        ],
        "evidence": [{ "blockId": "P1_T1_R2_C1", "quote": "TGHU1234567" }]
      }
    }
    """;

    private readonly DeterministicValidator _validator = new(new StubMasterDataService(), new StubConfigProvider());

    [Fact]
    public void Validate_PerfectDraft_ShouldBeAutoApprovableAndNormalizeFinalJson()
    {
        var res = _validator.Validate(BuildValidDraftJson(), BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.True(res.IsAutoApprovable, string.Join("; ", res.Issues.Select(i => $"{i.ErrorCode}:{i.Message}")));
        Assert.Equal(0, res.BlockingErrorCount);
        Assert.NotNull(res.NormalizedFinalJson);

        using var finalDoc = JsonDocument.Parse(res.NormalizedFinalJson!);
        var data = finalDoc.RootElement.GetProperty("data");
        Assert.Equal("TWKHH", data.GetProperty("portOfLoading").GetProperty("unlocode").GetString());
        Assert.Equal("USLAX", data.GetProperty("portOfDischarge").GetProperty("unlocode").GetString());
        Assert.Equal("45G1", data.GetProperty("containers")[0].GetProperty("isoType").GetString());
        Assert.Equal(18500.0, data.GetProperty("containers")[0].GetProperty("grossWeightKg").GetDouble());
    }

    [Fact]
    public void Validate_PresentWithNullRawValue_ShouldFailStatusConsistency()
    {
        var json = BuildValidDraftJson().Replace("\"rawValue\": \"YMLU12345678\"", "\"rawValue\": null");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "INVALID_FIELD_STATUS" && i.FieldPath == "bookingNo");
    }

    [Fact]
    public void Validate_NotFoundWithNonNullValue_ShouldFailStatusConsistency()
    {
        var json = BuildValidDraftJson().Replace(
            "\"notifyParty\": { \"rawValue\": null, \"status\": \"NOT_FOUND\", \"evidence\": [] }",
            "\"notifyParty\": { \"rawValue\": \"SOMEONE\", \"status\": \"NOT_FOUND\", \"evidence\": [] }");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "INVALID_FIELD_STATUS" && i.FieldPath == "notifyParty");
    }

    [Fact]
    public void Validate_NonExistentBlockId_ShouldReturnInvalidEvidenceId()
    {
        var json = BuildValidDraftJson().Replace("\"P1_B01\"", "\"P99_DOES_NOT_EXIST\"");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "INVALID_EVIDENCE_ID" && i.FieldPath == "bookingNo");
    }

    [Fact]
    public void Validate_ExampleNamespaceBlockId_ShouldReturnInvalidEvidenceId()
    {
        var json = BuildValidDraftJson().Replace("\"P1_B01\"", "\"EXAMPLE_01:P1_B01\"");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "INVALID_EVIDENCE_ID" && i.FieldPath == "bookingNo");
    }

    [Fact]
    public void Validate_QuoteNotInBlock_ShouldReturnEvidenceQuoteMismatch()
    {
        var json = BuildValidDraftJson().Replace("BOOKING NO: YMLU12345678", "FABRICATED QUOTE YMLU12345678");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "EVIDENCE_QUOTE_MISMATCH" && i.FieldPath == "bookingNo");
    }

    [Fact]
    public void Validate_QuoteExistsButDoesNotSupportRawValue_ShouldReturnEvidenceValueMismatch()
    {
        // Quote "BOOKING NO:" exists in P1_B01, but does NOT contain rawValue "YMLU99999999"
        var json = BuildValidDraftJson()
            .Replace("\"rawValue\": \"YMLU12345678\"", "\"rawValue\": \"YMLU99999999\"")
            .Replace("\"quote\": \"BOOKING NO: YMLU12345678\"", "\"quote\": \"BOOKING NO:\"");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "EVIDENCE_VALUE_MISMATCH" && i.FieldPath == "bookingNo");
    }

    [Fact]
    public void Validate_ContainerMixingDifferentTableRows_ShouldReturnCrossFieldMismatch()
    {
        // containerNo from Row 2 (P1_T1_R2_C1) mixed with isoType from Row 3 (P1_T1_R3_C2)
        var json = BuildValidDraftJson()
            .Replace("\"rawValue\": \"40HQ\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C2\", \"quote\": \"40HQ\" }]",
                     "\"rawValue\": \"AMBIGUOUS_TYPE\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R3_C2\", \"quote\": \"AMBIGUOUS_TYPE\" }]");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "CROSS_FIELD_MISMATCH" && i.FieldPath == "containers.items[0]");
    }

    [Fact]
    public void Validate_MissingRequiredField_ShouldReturnMissingRequiredField()
    {
        var json = BuildValidDraftJson().Replace(
            "\"shipper\": { \"rawValue\": \"ABC TRADING CO., LTD\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B02\", \"quote\": \"SHIPPER: ABC TRADING CO., LTD\" }] }",
            "\"shipper\": { \"rawValue\": null, \"status\": \"NOT_FOUND\", \"evidence\": [] }");
        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "MISSING_REQUIRED_FIELD" && i.FieldPath == "shipper");
    }

    [Fact]
    public void Validate_BadContainerChecksumAndBadWeightUnit_ShouldBlock()
    {
        var json = BuildValidDraftJson()
            .Replace("\"rawValue\": \"TGHU1234567\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C1\", \"quote\": \"TGHU1234567\" }]",
                     "\"rawValue\": \"MSCU7654321\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R4_C1\", \"quote\": \"MSCU7654321\" }]")
            .Replace("\"rawValue\": \"18500 KGS\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C3\", \"quote\": \"18500 KGS\" }]",
                     "\"rawValue\": \"12000 BADUNIT\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R3_C3\", \"quote\": \"12000 BADUNIT\" }]");

        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "INVALID_FORMAT_OR_CHECKSUM" && i.FieldPath == "containers.items[0].containerNo");
        Assert.Contains(res.Issues, i => i.ErrorCode == "INVALID_FORMAT_OR_CHECKSUM" && i.FieldPath == "containers.items[0].grossWeight");
    }

    [Fact]
    public void Validate_MasterDataNotFoundAndAmbiguous_ShouldBlock()
    {
        var json = BuildValidDraftJson()
            .Replace("\"rawValue\": \"KAOHSIUNG\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B04\", \"quote\": \"PORT OF LOADING: KAOHSIUNG\" }]",
                     "\"rawValue\": \"AMBIGUOUS_PORT\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B06\", \"quote\": \"PORT OF LOADING: AMBIGUOUS_PORT\" }]")
            .Replace("\"rawValue\": \"LOS ANGELES\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B05\", \"quote\": \"PORT OF DISCHARGE: LOS ANGELES\" }]",
                     "\"rawValue\": \"UNKNOWN_PORT\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B07\", \"quote\": \"PORT OF DISCHARGE: UNKNOWN_PORT\" }]")
            .Replace("\"rawValue\": \"40HQ\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C2\", \"quote\": \"40HQ\" }]",
                     "\"rawValue\": \"UNKNOWN_TYPE\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R4_C2\", \"quote\": \"UNKNOWN_TYPE\" }]");

        var res = _validator.Validate(json, BuildSampleRepresentation(), "SI_V1", "1.0");

        Assert.False(res.IsAutoApprovable);
        Assert.Contains(res.Issues, i => i.ErrorCode == "MASTER_DATA_AMBIGUOUS" && i.FieldPath == "portOfLoading");
        Assert.Contains(res.Issues, i => i.ErrorCode == "MASTER_DATA_NOT_FOUND" && i.FieldPath == "portOfDischarge");
        Assert.Contains(res.Issues, i => i.ErrorCode == "MASTER_DATA_NOT_FOUND" && i.FieldPath == "containers.items[0].isoType");
    }

    [Fact]
    public void Validate_ManualOriginRevalidation_ShouldPassWhenAllowedAndFailWhenDisallowed()
    {
        var manualJson = BuildValidDraftJson().Replace(
            "\"bookingNo\": { \"rawValue\": \"YMLU12345678\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B01\", \"quote\": \"BOOKING NO: YMLU12345678\" }] }",
            "\"bookingNo\": { \"rawValue\": \"MANUAL999999\", \"status\": \"PRESENT\", \"origin\": \"MANUAL\", \"evidence\": [{ \"page\": 1, \"bbox\": [0.1, 0.1, 0.4, 0.12], \"quote\": \"MANUAL999999\" }] }");

        var modelOnlyRes = _validator.Validate(manualJson, BuildSampleRepresentation(), "SI_V1", "1.0", allowManualOrigin: false);
        Assert.False(modelOnlyRes.IsAutoApprovable);

        var humanRes = _validator.Validate(manualJson, BuildSampleRepresentation(), "SI_V1", "1.0", allowManualOrigin: true);
        Assert.True(humanRes.IsAutoApprovable, string.Join("; ", humanRes.Issues.Select(i => i.Message)));
        Assert.Contains("\"origin\": \"MANUAL\"", humanRes.NormalizedFinalJson);
    }

    [Fact]
    public void ValidationResult_WarningApprovalLogic_ShouldRequireExplicitAcknowledgement()
    {
        var res = new ValidationResult
        {
            NormalizedFinalJson = "{}",
            Issues = new List<ValidationIssue>
            {
                new() { ErrorCode = "WARN_MINOR_01", Severity = ValidationSeverity.WARNING, Message = "Minor warning" }
            }
        };

        Assert.False(res.IsAutoApprovable);
        Assert.False(res.CanHumanApprove(null));
        Assert.False(res.CanHumanApprove(new[] { "OTHER_WARN" }));
        Assert.True(res.CanHumanApprove(new[] { "WARN_MINOR_01" }));
    }

    [Fact]
    public void Validate_ConfigurableCrossFieldRules_DisabledByDefaultAndEnforcedWhenEnabled()
    {
        // Same POL and POD (KAOHSIUNG -> KAOHSIUNG)
        var samePortJson = BuildValidDraftJson().Replace(
            "\"portOfDischarge\": { \"rawValue\": \"LOS ANGELES\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B05\", \"quote\": \"PORT OF DISCHARGE: LOS ANGELES\" }] }",
            "\"portOfDischarge\": { \"rawValue\": \"KAOHSIUNG\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_B04\", \"quote\": \"PORT OF LOADING: KAOHSIUNG\" }] }");

        // Default rules: RequirePolNotEqualPod = false (Spec 7.7)
        var defaultRes = _validator.Validate(samePortJson, BuildSampleRepresentation(), "SI_V1", "1.0");
        Assert.True(defaultRes.IsAutoApprovable);

        // When explicitly enabled by business config:
        var strictRules = new SiV1ValidationRulesConfig
        {
            CrossFieldRules = new CrossFieldRulesConfig { RequirePolNotEqualPod = true }
        };
        var strictRes = _validator.Validate(samePortJson, BuildSampleRepresentation(), "SI_V1", "1.0", rulesOverride: strictRules);
        Assert.False(strictRes.IsAutoApprovable);
        Assert.Contains(strictRes.Issues, i => i.ErrorCode == "CROSS_FIELD_MISMATCH" && i.FieldPath == "portOfDischarge");
    }
}
