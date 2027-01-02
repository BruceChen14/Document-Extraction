using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Validation;
using Xunit;

namespace DocExtraction.Tests.Unit.Services;

public class ExtractionResultViewServiceTests
{
    [Fact]
    public void BuildTableSections_MapsDdlColumnsDraftDiffAndProjectedRows()
    {
        var spec = new DocumentSchemaSpec
        {
            TargetSchema = "DG_REQUEST_V1",
            SchemaVersion = "1.0",
            DisplayName = "DG Request",
            Header = new HeaderSpec
            {
                TargetTable = "POWER_AUTOMATE_DGREQUEST_HEADER",
                PrimaryKey = new PrimaryKeySpec { Column = "REQUEST_KEY_NO", Strategy = "AUTO_INCREMENT" },
                ConstantColumns = new Dictionary<string, string>
                {
                    ["REQUEST_FLAG"] = "N",
                    ["REQUEST_IN_USER"] = "DOC_EXTRACT"
                },
                Fields = new List<FieldSpec>
                {
                    new() { Key = "operator", Label = "Operator", Column = "REQUEST_OPERATOR", DataType = "string", Required = false },
                    new() { Key = "bookingRef", Label = "Booking Ref", Column = "REQUEST_REF", DataType = "string", Required = true }
                }
            },
            ChildGroups = new List<ChildGroupSpec>
            {
                new()
                {
                    Key = "goods",
                    Label = "Dangerous Goods",
                    TargetTable = "POWER_AUTOMATE_DGREQUEST_GOODS",
                    ForeignKeyColumn = "REQUEST_KEY_NO",
                    LineNoColumn = "REQUEST_SEQ",
                    Required = true,
                    Fields = new List<FieldSpec>
                    {
                        new() { Key = "unNo", Label = "UN No.", Column = "REQUEST_UNNO", DataType = "string", Required = true },
                        new() { Key = "imdgClass", Label = "IMDG Class", Column = "REQUEST_CLASS", DataType = "string", Required = true }
                    }
                }
            }
        };

        var draftJson = """
        {
          "schema": "DG_REQUEST_V1",
          "schemaVersion": "1.0",
          "operator": { "rawValue": "TSL", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p1", "quote": "TSL" }] },
          "bookingRef": { "rawValue": "BK-WRONG", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p2", "quote": "BK-WRONG" }] },
          "goods": {
            "status": "PRESENT",
            "items": [
              {
                "unNo": { "rawValue": "2794", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p3", "quote": "UN 2794" }] },
                "imdgClass": { "rawValue": "8", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p3", "quote": "Class 8" }] }
              }
            ],
            "evidence": []
          }
        }
        """;

        var verifiedJson = """
        {
          "schema": "DG_REQUEST_V1",
          "schemaVersion": "1.0",
          "operator": { "rawValue": "TSL", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p1", "quote": "TSL" }] },
          "bookingRef": { "rawValue": "BK-FIXED-001", "status": "PRESENT", "origin": "MANUAL", "evidence": [{ "blockId": "email_p2", "quote": "BK-FIXED-001" }] },
          "goods": {
            "status": "PRESENT",
            "items": [
              {
                "unNo": { "rawValue": "2794", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p3", "quote": "UN 2794" }] },
                "imdgClass": { "rawValue": "8", "status": "PRESENT", "origin": "MODEL", "evidence": [{ "blockId": "email_p3", "quote": "Class 8" }] }
              }
            ],
            "evidence": []
          }
        }
        """;

        var ddlCols = new Dictionary<string, IReadOnlyList<DatabaseTableColumnInfo>>(StringComparer.OrdinalIgnoreCase)
        {
            ["POWER_AUTOMATE_DGREQUEST_HEADER"] = new List<DatabaseTableColumnInfo>
            {
                new() { Ordinal = 0, Name = "REQUEST_KEY_NO", SqlType = "INTEGER", NotNull = true, IsPrimaryKey = true },
                new() { Ordinal = 1, Name = "REQUEST_OPERATOR", SqlType = "TEXT", NotNull = false },
                new() { Ordinal = 2, Name = "REQUEST_REF", SqlType = "TEXT", NotNull = false },
                new() { Ordinal = 3, Name = "REQUEST_FLAG", SqlType = "TEXT", NotNull = false },
                new() { Ordinal = 4, Name = "REQUEST_IN_USER", SqlType = "TEXT", NotNull = false },
                new() { Ordinal = 5, Name = "REQUEST_APPROVAL_NO", SqlType = "TEXT", NotNull = false }
            }
        };

        var projectedRows = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["POWER_AUTOMATE_DGREQUEST_HEADER"] = new List<Dictionary<string, object?>>
            {
                new(StringComparer.OrdinalIgnoreCase)
                {
                    ["REQUEST_KEY_NO"] = 42L,
                    ["REQUEST_OPERATOR"] = "TSL",
                    ["REQUEST_REF"] = "BK-FIXED-001",
                    ["REQUEST_FLAG"] = "N"
                }
            }
        };

        var issues = new List<ValidationIssue>
        {
            new()
            {
                ErrorCode = "REGEX_MISMATCH",
                Severity = ValidationSeverity.WARNING,
                FieldPath = "goods.items[0].unNo",
                Message = "Check UN format"
            }
        };

        var sections = ExtractionResultViewService.BuildTableSections(
            spec,
            draftJson,
            verifiedJson,
            finalJson: null,
            issues: issues,
            ddlColumnsByTable: ddlCols,
            projectedRowsByTable: projectedRows,
            docId: "DOC-TEST-1",
            projectedHeaderPk: "42");

        Assert.Equal(2, sections.Count);

        var header = sections[0];
        Assert.Equal("POWER_AUTOMATE_DGREQUEST_HEADER", header.TableName);
        Assert.Equal("HEADER", header.Role);
        Assert.Equal(6, header.Columns.Count);
        Assert.True(header.Columns[0].IsPrimaryKey);
        Assert.Equal("REQUEST_APPROVAL_NO", header.Columns[5].ColumnName);
        Assert.False(header.Columns[5].IsMapped);

        Assert.Single(header.ModelRows);
        Assert.Equal("BK-WRONG", header.ModelRows[0].Cells["REQUEST_REF"].Value);
        Assert.Equal("N", header.ModelRows[0].Cells["REQUEST_FLAG"].Value);
        Assert.Equal("42", header.ModelRows[0].Cells["REQUEST_KEY_NO"].Value);

        Assert.Single(header.FinalRows);
        var finalRefCell = header.FinalRows[0].Cells["REQUEST_REF"];
        Assert.Equal("BK-FIXED-001", finalRefCell.Value);
        Assert.True(finalRefCell.ChangedFromModel);
        Assert.Equal("BK-WRONG", finalRefCell.ModelValue);

        Assert.Single(header.ProjectedDbRows);
        Assert.Equal(42L, header.ProjectedDbRows[0]["REQUEST_KEY_NO"]);

        var goods = sections[1];
        Assert.Equal("POWER_AUTOMATE_DGREQUEST_GOODS", goods.TableName);
        Assert.Equal("CHILD", goods.Role);
        Assert.Single(goods.ModelRows);
        var unCell = goods.ModelRows[0].Cells["REQUEST_UNNO"];
        Assert.Equal("2794", unCell.Value);
        Assert.Single(unCell.Evidence);
        Assert.Single(unCell.Issues);
        Assert.Equal("1", goods.ModelRows[0].Cells["REQUEST_SEQ"].Value);
    }
}
