using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Services;
using Xunit;

namespace DocExtraction.Tests.Unit.Services;

public class SparseExtractionHydratorTests
{
    private static DocumentSchemaSpec BuildDgMiniSpec() => new()
    {
        TargetSchema = "DG_REQUEST_V1",
        SchemaVersion = "1.0",
        Header = new HeaderSpec
        {
            TargetTable = "POWER_AUTOMATE_DGREQUEST_HEADER",
            Fields = new List<FieldSpec>
            {
                new() { Key = "bookingRef", Column = "BOOKING_REF", DataType = "string", Required = true },
                new() { Key = "reqNo", Column = "REQ_NO", DataType = "string", Required = false }
            }
        },
        ChildGroups = new List<ChildGroupSpec>
        {
            new()
            {
                Key = "goods",
                TargetTable = "POWER_AUTOMATE_DGREQUEST_GOODS",
                Fields = new List<FieldSpec>
                {
                    new() { Key = "unNo", Column = "UN_NO", DataType = "string", Required = true },
                    new() { Key = "outerPkgType", Column = "OUTER_PKG_TYPE", DataType = "string", Required = false }
                }
            }
        }
    };

    private static DocumentRepresentationDto BuildRepresentation() => new()
    {
        Email = new EmailRepresentationDto
        {
            Blocks = new List<DocumentBlockDto>
            {
                new() { BlockId = "E_BODY_B005", Text = "Booking ref no. : 100BK6027765" },
                new() { BlockId = "E_BODY_B018", Text = "15: UN No : 3082" },
                new() { BlockId = "E_BODY_B022", Text = "22: Packing : 400 x 3H1" }
            }
        }
    };

    [Fact]
    public void HydrateToFullSchema_SparseRef_BackfillsQuotesFromBlockIdsAndRemovesRefKeys()
    {
        var compactJson = """
        {
          "schema": "DG_REQUEST_V1",
          "schemaVersion": "1.0",
          "bookingRef": { "rawValue": "100BK6027765", "blockId": "E_BODY_B005" },
          "goods": {
            "items": [
              {
                "unNo": { "rawValue": "3082", "blockId": "E_BODY_B018" },
                "outerPkgType": { "rawValue": "3H1", "blockIds": ["E_BODY_B022", "E_BODY_B022"] }
              }
            ]
          }
        }
        """;

        var hydrated = SparseExtractionHydrator.HydrateToFullSchema(
            compactJson,
            BuildDgMiniSpec(),
            "DG_REQUEST_V1",
            "1.0",
            BuildRepresentation());

        using var doc = JsonDocument.Parse(hydrated);
        var root = doc.RootElement;

        var bookingRef = root.GetProperty("bookingRef");
        Assert.Equal("PRESENT", bookingRef.GetProperty("status").GetString());
        Assert.Equal("100BK6027765", bookingRef.GetProperty("rawValue").GetString());
        Assert.False(bookingRef.TryGetProperty("blockId", out _));
        var brEv = bookingRef.GetProperty("evidence");
        Assert.Equal(1, brEv.GetArrayLength());
        Assert.Equal("E_BODY_B005", brEv[0].GetProperty("blockId").GetString());
        Assert.Equal("Booking ref no. : 100BK6027765", brEv[0].GetProperty("quote").GetString());

        // Missing header field hydrated to NOT_FOUND
        Assert.Equal("NOT_FOUND", root.GetProperty("reqNo").GetProperty("status").GetString());

        // Child item hydrated with deduplicated blockIds and exact quotes
        var good0 = root.GetProperty("goods").GetProperty("items")[0];
        var pkg = good0.GetProperty("outerPkgType");
        Assert.False(pkg.TryGetProperty("blockIds", out _));
        Assert.Equal(1, pkg.GetProperty("evidence").GetArrayLength());
        Assert.Equal("22: Packing : 400 x 3H1", pkg.GetProperty("evidence")[0].GetProperty("quote").GetString());
    }

    [Fact]
    public void HydrateToFullSchema_SparseRef_UnknownBlockIdKeepsEmptyQuoteForValidatorToReject()
    {
        var compactJson = """
        {
          "schema": "DG_REQUEST_V1",
          "schemaVersion": "1.0",
          "bookingRef": { "rawValue": "FAKE123", "blockId": "E_BODY_B999" }
        }
        """;

        var hydrated = SparseExtractionHydrator.HydrateToFullSchema(
            compactJson,
            BuildDgMiniSpec(),
            "DG_REQUEST_V1",
            "1.0",
            BuildRepresentation());

        using var doc = JsonDocument.Parse(hydrated);
        var ev = doc.RootElement.GetProperty("bookingRef").GetProperty("evidence")[0];
        Assert.Equal("E_BODY_B999", ev.GetProperty("blockId").GetString());
        Assert.Equal(string.Empty, ev.GetProperty("quote").GetString());
    }

    [Fact]
    public void BuildMinimalSystemHeader_SupportsSparseRefMode()
    {
        Assert.Equal(
            "TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE_REF",
            PromptAssemblyService.BuildMinimalSystemHeader("shipping.document.extract", "DG_REQUEST_V1", "1.0", "sparse_ref"));
        Assert.Equal(
            "TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE",
            PromptAssemblyService.BuildMinimalSystemHeader("shipping.document.extract", "DG_REQUEST_V1", "1.0", "sparse"));
    }
}
