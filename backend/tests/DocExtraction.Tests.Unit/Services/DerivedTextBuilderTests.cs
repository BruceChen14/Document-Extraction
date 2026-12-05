using DocExtraction.Application.DTOs;
using DocExtraction.Application.Services;
using Xunit;

namespace DocExtraction.Tests.Unit.Services;

public class DerivedTextBuilderTests
{
    private readonly DerivedTextBuilder _builder = new();

    [Fact]
    public void Build_PdfWithTextAndTable_ShouldPreserveReadingOrderAndTableRows()
    {
        var repr = new DocumentRepresentationDto
        {
            DocId = "DOC-1",
            SourceType = "PDF_NATIVE",
            Pages = new List<PageRepresentationDto>
            {
                new()
                {
                    PageNum = 1,
                    Blocks = new List<DocumentBlockDto>
                    {
                        new() { BlockId = "P1_B02", Type = "text", Text = "SHIPPER: ABC TRADING", ReadingOrder = 2 },
                        new() { BlockId = "P1_B01", Type = "text", Text = "BOOKING NO: YMLU12345678", ReadingOrder = 1 },
                        new() { BlockId = "P1_T1_R2_C2", Type = "table_cell", Text = "40HQ", ReadingOrder = 6, TableId = "P1_T1", Row = 2, Col = 2 },
                        new() { BlockId = "P1_T1_R1_C1", Type = "table_cell", Text = "CONTAINER NO.", ReadingOrder = 3, TableId = "P1_T1", Row = 1, Col = 1 },
                        new() { BlockId = "P1_T1_R1_C2", Type = "table_cell", Text = "TYPE", ReadingOrder = 4, TableId = "P1_T1", Row = 1, Col = 2 },
                        new() { BlockId = "P1_T1_R2_C1", Type = "table_cell", Text = "TGHU1234567", ReadingOrder = 5, TableId = "P1_T1", Row = 2, Col = 1 }
                    }
                }
            }
        };

        var result = _builder.Build(repr, "TARGET");

        Assert.Equal("1.0", result.BuilderVersion);
        Assert.True(result.EstimatedTokens > 0);
        Assert.Equal(6, result.IncludedBlockIds.Count);

        var idxB01 = result.DerivedText.IndexOf("[TARGET:P1_B01] BOOKING NO: YMLU12345678", StringComparison.Ordinal);
        var idxB02 = result.DerivedText.IndexOf("[TARGET:P1_B02] SHIPPER: ABC TRADING", StringComparison.Ordinal);
        var idxTable = result.DerivedText.IndexOf("=== TARGET TABLE P1_T1 ===", StringComparison.Ordinal);
        var idxRow2 = result.DerivedText.IndexOf("[TARGET:P1_T1_R2_C1] TGHU1234567 | [TARGET:P1_T1_R2_C2] 40HQ", StringComparison.Ordinal);

        Assert.True(idxB01 >= 0);
        Assert.True(idxB02 > idxB01);
        Assert.True(idxTable > idxB02);
        Assert.True(idxRow2 > idxTable);
    }

    [Fact]
    public void Build_Email_ShouldExcludeQuotedHistoryByDefault()
    {
        var repr = new DocumentRepresentationDto
        {
            DocId = "DOC-EML-1",
            SourceType = "EMAIL",
            Email = new EmailRepresentationDto
            {
                Headers = new EmailHeadersDto
                {
                    Subject = "Weight Update",
                    FromAddress = "ops@example.com",
                    ToAddresses = new List<string> { "docs@carrier.example" }
                },
                Blocks = new List<DocumentBlockDto>
                {
                    new() { BlockId = "E_BODY_B001", Type = "text", Text = "Updated gross weight: 19000 KGS", ReadingOrder = 1, Section = "LATEST_BODY" },
                    new() { BlockId = "E_QUOTE_B001", Type = "text", Text = "Old weight: 18500 KGS", ReadingOrder = 2, Section = "QUOTED_HISTORY" }
                }
            }
        };

        var result = _builder.Build(repr, "TARGET", includeQuotedHistory: false);

        Assert.Contains("Subject: Weight Update", result.DerivedText);
        Assert.Contains("[TARGET:E_BODY_B001] Updated gross weight: 19000 KGS", result.DerivedText);
        Assert.DoesNotContain("E_QUOTE_B001", result.DerivedText);
        Assert.DoesNotContain("18500 KGS", result.DerivedText);
        Assert.Equal(1, result.ExcludedQuotedBlockCount);
    }
}
