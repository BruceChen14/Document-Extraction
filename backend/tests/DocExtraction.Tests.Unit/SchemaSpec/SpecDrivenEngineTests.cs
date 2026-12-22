using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Services;
using DocExtraction.Application.Validation;
using DocExtraction.Infrastructure.Config;
using DocExtraction.Infrastructure.Output;
using Xunit;

namespace DocExtraction.Tests.Unit.SchemaSpec;

public class SpecDrivenEngineTests
{
    private sealed class StubMasterData : IMasterDataService
    {
        public MasterDataLookupResult LookupPort(string rawPortName) => new() { Found = false };
        public MasterDataLookupResult LookupContainerType(string rawContainerType) => new() { Found = false };
    }

    private sealed class StubConfig : IExtractionConfigProvider
    {
        public string LoadSchemaJson(string targetSchema, string schemaVersion) => "{}";
        public string LoadSystemPrompt(string targetSchema, string promptVersion) => "";
        public string? LoadValidationRulesJson(string targetSchema) => null;
        public string? ResolveCanonicalSamplesSeedPath(string targetSchema) => null;
        public string? ResolveMasterDataPath(string fileName) => null;
    }

    private sealed class InMemorySchemaRegistry : ISchemaRegistry
    {
        private readonly Dictionary<string, DocumentSchemaSpec> _specs;
        public string RegistryVersion => "1.0";

        public InMemorySchemaRegistry(params DocumentSchemaSpec[] specs)
        {
            _specs = specs.ToDictionary(s => s.TargetSchema, StringComparer.OrdinalIgnoreCase);
        }

        public IReadOnlyList<DocumentSchemaSpec> ListSchemas(bool includeDisabled = false) => _specs.Values.ToList();
        public DocumentSchemaSpec? GetSpec(string targetSchema, string? schemaVersion = null) =>
            _specs.TryGetValue(targetSchema, out var s) ? s : null;
        public bool IsSupported(string targetSchema, string? schemaVersion = null) => _specs.ContainsKey(targetSchema);
        public string? ResolvePackDirectory(string targetSchema) => null;
        public IReadOnlyList<SchemaLoadError> GetLoadErrors() => Array.Empty<SchemaLoadError>();
    }

    private static DocumentSchemaSpec BuildSampleDgSpec() => new()
    {
        TargetSchema = "DG_TEST_V1",
        SchemaVersion = "1.0",
        DisplayName = "DG Test Schema",
        Maturity = "DRAFT",
        Enabled = true,
        ValidatorPlugin = null, // ZERO C# plugins!
        ProjectionPlugin = null,
        Header = new HeaderSpec
        {
            TargetTable = "dg_test_headers",
            Fields = new List<FieldSpec>
            {
                new() { Key = "bookingNo", Label = "Booking No", DataType = "string", Required = true, Column = "booking_no" },
                new() { Key = "shipmentDate", Label = "Shipment Date", DataType = "date", Required = false, Column = "shipment_date" },
                new() { Key = "emergencyContact", Label = "24h Emergency Contact", DataType = "string", Required = true, Column = "emergency_contact" }
            }
        },
        ChildGroups = new List<ChildGroupSpec>
        {
            new()
            {
                Key = "dgItems",
                Label = "DG Items",
                TargetTable = "dg_test_items",
                ForeignKeyColumn = "header_id",
                ParentKeySource = "HEADER_PK",
                LineNoColumn = "line_no",
                Required = true,
                Fields = new List<FieldSpec>
                {
                    new() { Key = "unNumber", Label = "UN No", DataType = "string", Regex = @"^(UN)?\s*\d{4}$", Required = true, Column = "un_number" },
                    new() { Key = "imdgClass", Label = "IMDG Class", DataType = "string", Required = true, Column = "imdg_class" },
                    new() { Key = "packingGroup", Label = "Packing Group", DataType = "enum", AllowedValues = new() { "I", "II", "III" }, Required = false, Column = "packing_group" },
                    new() { Key = "flashPoint", Label = "Flash Point", DataType = "temperature_c", Required = false, Column = "flash_point_c", RawColumn = "flash_point_raw" },
                    new() { Key = "grossWeight", Label = "Gross Weight", DataType = "weight_kg", Required = false, Column = "gross_weight_kg", RawColumn = "gross_weight_raw" },
                    new() { Key = "netWeight", Label = "Net Weight", DataType = "weight_kg", Required = false, Column = "net_weight_kg" }
                },
                RowRules = new List<DeclarativeRuleSpec>
                {
                    new() { Type = "LTE", Left = "netWeight", Right = "grossWeight", Message = "Net weight must not exceed gross weight." },
                    new() { Type = "REQUIRED_WHEN", Field = "flashPoint", WhenField = "imdgClass", WhenEquals = "3", Message = "Flash point is required for Class 3 flammable liquids." }
                }
            }
        }
    };

    [Fact]
    public void ExtractionJsonSchemaGenerator_ShouldGenerateStrictContractFromSpec()
    {
        var spec = BuildSampleDgSpec();
        var schemaJson = ExtractionJsonSchemaGenerator.Generate(spec);

        using var doc = JsonDocument.Parse(schemaJson);
        var root = doc.RootElement;
        Assert.Equal("object", root.GetProperty("type").GetString());
        Assert.False(root.GetProperty("additionalProperties").GetBoolean());

        var props = root.GetProperty("properties");
        Assert.True(props.TryGetProperty("bookingNo", out _));
        Assert.True(props.TryGetProperty("emergencyContact", out _));
        Assert.True(props.TryGetProperty("dgItems", out _));

        var defs = root.GetProperty("$defs");
        Assert.True(defs.TryGetProperty("dgItemsItem", out var dgItemDef));
        Assert.True(dgItemDef.GetProperty("properties").TryGetProperty("unNumber", out _));
        Assert.True(dgItemDef.GetProperty("properties").TryGetProperty("flashPoint", out _));
    }

    [Fact]
    public void BuiltInValueParsers_ShouldParseDimensionTemperatureNumberAndDate()
    {
        var d1 = BuiltInValueParsers.ParseDimensionCm("4.2 m");
        Assert.True(d1.Success);
        Assert.Equal(420.0, d1.Value);

        var d2 = BuiltInValueParsers.ParseDimensionCm("1250 mm");
        Assert.True(d2.Success);
        Assert.Equal(125.0, d2.Value);

        var t1 = BuiltInValueParsers.ParseTemperatureC("-18 °C");
        Assert.True(t1.Success);
        Assert.Equal(-18.0, t1.Value);

        var t2 = BuiltInValueParsers.ParseTemperatureC("68 F");
        Assert.True(t2.Success);
        Assert.Equal(20.0, t2.Value);

        var n1 = BuiltInValueParsers.ParseNumber("1,250.5");
        Assert.True(n1.Success);
        Assert.Equal(1250.5, n1.Value);

        var dt = BuiltInValueParsers.ParseDate("15 Dec 2026");
        Assert.True(dt.Success);
        Assert.Equal("2026-12-15", dt.IsoDate);
    }

    [Fact]
    public void DeterministicValidator_PureConfigNewSchema_ShouldValidateAndEnforceDeclarativeRules()
    {
        var spec = BuildSampleDgSpec();
        var registry = new InMemorySchemaRegistry(spec);
        var validator = new DeterministicValidator(new StubMasterData(), new StubConfig(), registry);

        var repr = new DocumentRepresentationDto
        {
            DocId = "DOC-DG-UNIT",
            SourceType = "PDF_NATIVE",
            TargetSchema = "DG_TEST_V1",
            Pages = new List<PageRepresentationDto>
            {
                new()
                {
                    PageNum = 1,
                    Blocks = new List<DocumentBlockDto>
                    {
                        new() { BlockId = "P1_B01", Type = "text", Text = "BOOKING: DG-8801", ReadingOrder = 1 },
                        new() { BlockId = "P1_B02", Type = "text", Text = "DATE: 2026-12-20", ReadingOrder = 2 },
                        new() { BlockId = "P1_B03", Type = "text", Text = "24H CONTACT: +886-900-111-222", ReadingOrder = 3 },
                        new() { BlockId = "P1_T1_R2_C1", Type = "table_cell", Text = "UN 1993", TableId = "P1_T1", Row = 2, Col = 1, ReadingOrder = 4 },
                        new() { BlockId = "P1_T1_R2_C2", Type = "table_cell", Text = "3", TableId = "P1_T1", Row = 2, Col = 2, ReadingOrder = 5 },
                        new() { BlockId = "P1_T1_R2_C3", Type = "table_cell", Text = "II", TableId = "P1_T1", Row = 2, Col = 3, ReadingOrder = 6 },
                        new() { BlockId = "P1_T1_R2_C4", Type = "table_cell", Text = "23 C", TableId = "P1_T1", Row = 2, Col = 4, ReadingOrder = 7 },
                        new() { BlockId = "P1_T1_R2_C5", Type = "table_cell", Text = "500 KGS", TableId = "P1_T1", Row = 2, Col = 5, ReadingOrder = 8 },
                        new() { BlockId = "P1_T1_R2_C6", Type = "table_cell", Text = "420 KGS", TableId = "P1_T1", Row = 2, Col = 6, ReadingOrder = 9 },
                        new() { BlockId = "P1_T1_R2_C7", Type = "table_cell", Text = "600 KGS", TableId = "P1_T1", Row = 2, Col = 7, ReadingOrder = 10 },
                        new() { BlockId = "P1_T1_R2_C8", Type = "table_cell", Text = "BADUN", TableId = "P1_T1", Row = 2, Col = 8, ReadingOrder = 11 }
                    }
                }
            }
        };

        var validDraft = """
        {
          "schema": "DG_TEST_V1",
          "schemaVersion": "1.0",
          "bookingNo": { "rawValue": "DG-8801", "status": "PRESENT", "evidence": [{ "blockId": "P1_B01", "quote": "BOOKING: DG-8801" }] },
          "shipmentDate": { "rawValue": "2026-12-20", "status": "PRESENT", "evidence": [{ "blockId": "P1_B02", "quote": "DATE: 2026-12-20" }] },
          "emergencyContact": { "rawValue": "+886-900-111-222", "status": "PRESENT", "evidence": [{ "blockId": "P1_B03", "quote": "24H CONTACT: +886-900-111-222" }] },
          "dgItems": {
            "status": "PRESENT",
            "items": [
              {
                "unNumber": { "rawValue": "UN 1993", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C1", "quote": "UN 1993" }] },
                "imdgClass": { "rawValue": "3", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C2", "quote": "3" }] },
                "packingGroup": { "rawValue": "II", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C3", "quote": "II" }] },
                "flashPoint": { "rawValue": "23 C", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C4", "quote": "23 C" }] },
                "grossWeight": { "rawValue": "500 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C5", "quote": "500 KGS" }] },
                "netWeight": { "rawValue": "420 KGS", "status": "PRESENT", "evidence": [{ "blockId": "P1_T1_R2_C6", "quote": "420 KGS" }] }
              }
            ],
            "evidence": [{ "blockId": "P1_T1_R2_C1", "quote": "UN 1993" }]
          }
        }
        """;

        var ok = validator.Validate(validDraft, repr, "DG_TEST_V1", "1.0");
        Assert.True(ok.IsAutoApprovable, string.Join("; ", ok.Issues.Select(i => $"{i.ErrorCode}:{i.Message}")));

        using var finalDoc = JsonDocument.Parse(ok.NormalizedFinalJson!);
        var dgRow = finalDoc.RootElement.GetProperty("data").GetProperty("dgItems")[0];
        Assert.Equal(23.0, dgRow.GetProperty("flashPointC").GetDouble());
        Assert.Equal(500.0, dgRow.GetProperty("grossWeightKg").GetDouble());
        Assert.Equal(420.0, dgRow.GetProperty("netWeightKg").GetDouble());

        // Violate regex (BADUN), LTE (net 600 > gross 500), and REQUIRED_WHEN (Class 3 without flashPoint)
        var badDraft = validDraft
            .Replace("\"rawValue\": \"UN 1993\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C1\", \"quote\": \"UN 1993\" }]",
                     "\"rawValue\": \"BADUN\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C8\", \"quote\": \"BADUN\" }]")
            .Replace("\"rawValue\": \"23 C\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C4\", \"quote\": \"23 C\" }]",
                     "\"rawValue\": null, \"status\": \"NOT_FOUND\", \"evidence\": []")
            .Replace("\"rawValue\": \"420 KGS\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C6\", \"quote\": \"420 KGS\" }]",
                     "\"rawValue\": \"600 KGS\", \"status\": \"PRESENT\", \"evidence\": [{ \"blockId\": \"P1_T1_R2_C7\", \"quote\": \"600 KGS\" }]");

        var bad = validator.Validate(badDraft, repr, "DG_TEST_V1", "1.0");
        Assert.False(bad.IsAutoApprovable);
        Assert.Contains(bad.Issues, i => i.ErrorCode == "INVALID_FORMAT_OR_CHECKSUM" && i.FieldPath == "dgItems.items[0].unNumber");
        Assert.Contains(bad.Issues, i => i.ErrorCode == "CROSS_FIELD_MISMATCH" && i.FieldPath == "dgItems.items[0].netWeight");
        Assert.Contains(bad.Issues, i => i.ErrorCode == "MISSING_REQUIRED_FIELD" && i.FieldPath == "dgItems.items[0].flashPoint");
    }

    [Fact]
    public void FileSchemaRegistry_BrokenPack_ShouldBeIsolatedWithoutBreakingHealthySchemas()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"SchemaIsolation_{Guid.NewGuid():N}");
        try
        {
            var schemasDir = Path.Combine(tempRoot, "schemas");
            Directory.CreateDirectory(Path.Combine(schemasDir, "good_v1"));
            Directory.CreateDirectory(Path.Combine(schemasDir, "broken_v1"));

            File.WriteAllText(Path.Combine(schemasDir, "schema_registry.json"), """
            {
              "registryVersion": "1.0",
              "schemas": [
                { "targetSchema": "GOOD_V1", "schemaVersion": "1.0", "packDirectory": "good_v1", "enabled": true },
                { "targetSchema": "BROKEN_V1", "schemaVersion": "1.0", "packDirectory": "broken_v1", "enabled": true }
              ]
            }
            """);

            File.WriteAllText(Path.Combine(schemasDir, "good_v1", "spec.json"), """
            {
              "targetSchema": "GOOD_V1",
              "schemaVersion": "1.0",
              "displayName": "Good Schema",
              "enabled": true,
              "header": { "targetTable": "good_tbl", "fields": [] },
              "childGroups": []
            }
            """);

            File.WriteAllText(Path.Combine(schemasDir, "broken_v1", "spec.json"), "{ invalid json !!!");

            var registry = new FileSchemaRegistry(tempRoot);
            Assert.True(registry.IsSupported("GOOD_V1", "1.0"));
            Assert.False(registry.IsSupported("BROKEN_V1", "1.0"));
            Assert.Single(registry.ListSchemas());
            Assert.Single(registry.GetLoadErrors());
            Assert.Equal("BROKEN_V1", registry.GetLoadErrors()[0].TargetSchema);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void GenericTableProjectionHandler_IdentifierValidation_ShouldRejectSqlInjection()
    {
        Assert.Equal("dg_bookings", GenericTableProjectionHandler.ValidateIdentifier("dg_bookings", "test"));
        Assert.Throws<ArgumentException>(() => GenericTableProjectionHandler.ValidateIdentifier("dg_bookings; DROP TABLE documents;--", "test"));
        Assert.Throws<ArgumentException>(() => GenericTableProjectionHandler.ValidateIdentifier("1invalid", "test"));
        Assert.Throws<ArgumentException>(() => GenericTableProjectionHandler.ValidateIdentifier("bad-name", "test"));
    }
}
