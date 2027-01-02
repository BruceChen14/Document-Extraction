using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Rules;
using Xunit;

namespace DocExtraction.Tests.Unit.SchemaSpec;

public class DdlAndClassificationTests
{
    private const string SampleDgDdl = """
        -- Master DG Bookings table (SQL Server / SQLite hybrid style)
        CREATE TABLE [dbo].[dg_bookings] (
            id INT IDENTITY(1,1) PRIMARY KEY,
            booking_no VARCHAR(64) NOT NULL,
            shipper_name NVARCHAR(256) NOT NULL,
            emergency_contact NVARCHAR(128) NOT NULL,
            shipment_date DATE NULL,
            data_source VARCHAR(32) NULL,
            create_user VARCHAR(64) NULL,
            created_at DATETIME NOT NULL
        );

        CREATE TABLE [dbo].[dg_booking_items] (
            id INT IDENTITY(1,1) PRIMARY KEY,
            booking_id INT NOT NULL REFERENCES dg_bookings(id),
            line_no INT NOT NULL,
            un_number VARCHAR(16) NOT NULL,
            imdg_class VARCHAR(16) NOT NULL,
            packing_group VARCHAR(8) NULL,
            flash_point_c DECIMAL(10,2) NULL,
            flash_point_raw VARCHAR(32) NULL,
            gross_weight_kg DECIMAL(12,2) NULL,
            gross_weight_raw VARCHAR(32) NULL,
            net_weight_kg DECIMAL(12,2) NULL
        );
        """;

    [Fact]
    public void DdlSchemaParser_ShouldParseMasterDetailTablesKeysAndColumns()
    {
        var tables = DdlSchemaParser.Parse(SampleDgDdl);
        Assert.Equal(2, tables.Count);

        var header = tables[0];
        Assert.Equal("dg_bookings", header.TableName);
        Assert.Contains("id", header.PrimaryKeyColumns);
        Assert.True(header.Columns.Single(c => c.Name == "booking_no").IsNotNull);

        var child = tables[1];
        Assert.Equal("dg_booking_items", child.TableName);
        Assert.Single(child.ForeignKeys);
        Assert.Equal("booking_id", child.ForeignKeys[0].ColumnName);
        Assert.Equal("dg_bookings", child.ForeignKeys[0].ReferencedTable);
    }

    [Fact]
    public void SchemaDraftGenerator_ShouldProduceDraftSpecWithFilteredSystemColsAndPairedRawColumns()
    {
        var result = SchemaDraftGenerator.GenerateDraftFromDdl(new DdlDraftGenerationRequest
        {
            TargetSchema = "DG_BOOKING_V1",
            DisplayName = "DG Booking",
            DdlSql = SampleDgDdl
        });

        var spec = result.DraftSpec;
        Assert.Equal("DG_BOOKING_V1", spec.TargetSchema);
        Assert.Equal("DRAFT", spec.Maturity);
        Assert.Equal("dg_bookings", spec.Header.TargetTable);
        Assert.Equal("AUTO_INCREMENT", spec.Header.PrimaryKey?.Strategy);
        Assert.Null(spec.Header.IdempotencyColumn);

        // System columns filtered and populated into constantColumns
        Assert.Contains("dg_bookings.created_at", result.FilteredSystemColumns);
        Assert.Contains("dg_bookings.data_source", result.FilteredSystemColumns);
        Assert.Equal("$UTC_NOW", spec.Header.ConstantColumns["created_at"]);
        Assert.Equal("DOC_EXTRACT", spec.Header.ConstantColumns["data_source"]);
        Assert.DoesNotContain(spec.Header.Fields, f => f.Column == "created_at");

        // Header fields inferred accurately
        Assert.Contains(spec.Header.Fields, f => f.Key == "bookingNo" && f.Required && f.Column == "booking_no");
        Assert.Contains(spec.Header.Fields, f => f.Key == "shipmentDate" && f.DataType == "date");

        // Child group linked via HEADER_PK with paired rawColumns
        Assert.Single(spec.ChildGroups);
        var grp = spec.ChildGroups[0];
        Assert.Equal("dg_booking_items", grp.TargetTable);
        Assert.Equal("booking_id", grp.ForeignKeyColumn);
        Assert.Equal("HEADER_PK", grp.ParentKeySource);
        Assert.Equal("line_no", grp.LineNoColumn);

        var flash = grp.Fields.Single(f => f.Key == "flashPoint");
        Assert.Equal("temperature_c", flash.DataType);
        Assert.Equal("flash_point_c", flash.Column);
        Assert.Equal("flash_point_raw", flash.RawColumn);

        var gross = grp.Fields.Single(f => f.Key == "grossWeight");
        Assert.Equal("weight_kg", gross.DataType);
        Assert.Equal("gross_weight_kg", gross.Column);
        Assert.Equal("gross_weight_raw", gross.RawColumn);

        // Generated JSON schema & preview must be valid JSON containing keys
        Assert.Contains("\"dgBookingItems\"", result.ExtractionJsonSchema);
        Assert.Contains("\"flashPoint\"", result.SampleOutputPreview);

        // ValidateSpec passes against original DDL and catches a nonexistent column
        var okReport = SchemaDraftGenerator.ValidateSpec(spec, SampleDgDdl);
        Assert.True(okReport.IsValid, string.Join("; ", okReport.Errors));

        spec.Header.Fields[0].Column = "nonexistent_col";
        var badReport = SchemaDraftGenerator.ValidateSpec(spec, SampleDgDdl);
        Assert.False(badReport.IsValid);
        Assert.Contains(badReport.Errors, e => e.Contains("nonexistent_col"));
    }

    [Fact]
    public void DocumentStateMachine_ShouldAllowV23SkippedAndReclassifyTransitions()
    {
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PARSED, DocumentStatus.SKIPPED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PARSED, DocumentStatus.PENDING_REVIEW));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PENDING_REVIEW, DocumentStatus.PARSED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PENDING_REVIEW, DocumentStatus.EXTRACTING));
        Assert.False(DocumentStateMachine.CanTransition(DocumentStatus.SKIPPED, DocumentStatus.EXTRACTING));
    }

    [Fact]
    public void RuleClassifier_ShouldDistinguishSiOogDgAndUnknown()
    {
        var schemas = new List<DocumentSchemaSpec>
        {
            new() { TargetSchema = "SI_V1", SchemaVersion = "1.0", DisplayName = "Shipping Instruction" },
            new() { TargetSchema = "OOG_V1", SchemaVersion = "1.0", DisplayName = "OOG Request" },
            new() { TargetSchema = "DG_BOOKING_V1", SchemaVersion = "1.0", DisplayName = "DG Booking" }
        };

        var emptyRepr = new DocumentRepresentationDto();

        var dgRes = ShippingDocumentClassifyTaskHandler.ClassifyByRules(
            "DANGEROUS GOODS DECLARATION\nUN 1993 FLAMMABLE LIQUID IMDG CLASS 3 PACKING GROUP II FLASH POINT 23 C",
            emptyRepr, schemas);
        Assert.Equal("DG_BOOKING_V1", dgRes.PredictedSchema);
        Assert.True(dgRes.Confidence >= 0.75);

        var oogRes = ShippingDocumentClassifyTaskHandler.ClassifyByRules(
            "OUT OF GAUGE (OOG) CARGO REQUEST\n40FT FLAT RACK OVER HEIGHT 80 CM OVER WIDTH 40 CM",
            emptyRepr, schemas);
        Assert.Equal("OOG_V1", oogRes.PredictedSchema);
        Assert.True(oogRes.Confidence >= 0.75);

        var siRes = ShippingDocumentClassifyTaskHandler.ClassifyByRules(
            "SHIPPING INSTRUCTION\nBOOKING NO: YMLU12345678\nSHIPPER: ABC\nCONSIGNEE: XYZ\nPORT OF LOADING: KAOHSIUNG",
            emptyRepr, schemas);
        Assert.Equal("SI_V1", siRes.PredictedSchema);
        Assert.True(siRes.Confidence >= 0.75);

        var unknownRes = ShippingDocumentClassifyTaskHandler.ClassifyByRules(
            "Hello team, let's schedule lunch at noon tomorrow.",
            emptyRepr, schemas);
        Assert.Equal("UNKNOWN", unknownRes.PredictedSchema);
        Assert.True(unknownRes.Confidence < 0.70);
    }
}
