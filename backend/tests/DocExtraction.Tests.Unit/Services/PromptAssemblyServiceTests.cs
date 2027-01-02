using System.Text.Json;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Entities;
using Xunit;

namespace DocExtraction.Tests.Unit.Services;

public class PromptAssemblyServiceTests
{
    private class StubConfigProvider : IExtractionConfigProvider
    {
        public bool SystemPromptLoaded { get; private set; }
        public string LoadSchemaJson(string targetSchema, string schemaVersion) => "{\"type\":\"object\"}";
        public string LoadSystemPrompt(string targetSchema, string promptVersion)
        {
            SystemPromptLoaded = true;
            return "SYSTEM PROMPT RULES";
        }
        public string? LoadValidationRulesJson(string targetSchema) => null;
        public string? ResolveCanonicalSamplesSeedPath(string targetSchema) => null;
        public string? ResolveMasterDataPath(string fileName) => null;
    }

    [Fact]
    public void Assemble_WithCanonicalSamples_ShouldIsolateExampleAndTargetNamespaces()
    {
        var svc = new PromptAssemblyService(new StubConfigProvider(), new DerivedTextBuilder());
        var samples = new List<CanonicalSample>
        {
            new()
            {
                SampleName = "SampleA",
                DerivedText = "[TARGET:P1_B01] BOOKING NO: SAMPLE111\n=== TARGET TABLE P1_T1 ===\n[P1_T1_R1_C1] TGHU0000001",
                ExpectedJson = "{\"bookingNo\":{\"rawValue\":\"SAMPLE111\"}}"
            }
        };

        var assembled = svc.Assemble("SI_V1", "1.0", "SI_V1_PROMPT_1", "[TARGET:P1_B01] BOOKING NO: REAL999", samples);

        Assert.Equal(1, assembled.CanonicalSampleCount);
        Assert.Single(assembled.FewShotTurns);

        var turn1 = assembled.FewShotTurns[0];
        Assert.Contains("[EXAMPLE_01:P1_B01] BOOKING NO: SAMPLE111", turn1.UserContent);
        Assert.Contains("=== EXAMPLE_01 TABLE P1_T1 ===", turn1.UserContent);
        Assert.Contains("[EXAMPLE_01:P1_T1_R1_C1] TGHU0000001", turn1.UserContent);
        Assert.DoesNotContain("[TARGET:", turn1.UserContent);
        Assert.Contains("SAMPLE111", turn1.AssistantContent);

        Assert.Contains("[TARGET:P1_B01] BOOKING NO: REAL999", assembled.UserPrompt);
        Assert.DoesNotContain("SAMPLE111", assembled.UserPrompt);
    }

    [Fact]
    public void Assemble_WithNoSamples_ShouldBuildZeroShotPrompt()
    {
        var svc = new PromptAssemblyService(new StubConfigProvider(), new DerivedTextBuilder());
        var assembled = svc.Assemble("SI_V1", "1.0", "SI_V1_PROMPT_1", "[TARGET:P1_B01] BOOKING NO: ZERO123", Array.Empty<CanonicalSample>());

        Assert.Equal(0, assembled.CanonicalSampleCount);
        Assert.Empty(assembled.FewShotTurns);
        Assert.DoesNotContain("EXAMPLE_01", assembled.UserPrompt);
        Assert.Contains("<TARGET_DOCUMENT>", assembled.UserPrompt);
        Assert.Contains("[TARGET:P1_B01] BOOKING NO: ZERO123", assembled.UserPrompt);
        Assert.DoesNotContain("booking number, port, container number", assembled.UserPrompt);
    }

    [Fact]
    public void BuildMinimalSystemHeader_ShouldProduceCanonicalFormat()
    {
        var extractHeader = PromptAssemblyService.BuildMinimalSystemHeader("shipping.document.extract", "DG_BOOKING_V1", "1.0");
        Assert.Equal("TASK=EXTRACT SCHEMA=DG_BOOKING_V1 VERSION=1.0 MODE=EVIDENCE_STRICT", extractHeader);

        var classifyHeader = PromptAssemblyService.BuildMinimalSystemHeader("shipping.document.classify", "si_v1", "1.0");
        Assert.Equal("TASK=CLASSIFY SCHEMA=SI_V1 VERSION=1.0 MODE=EVIDENCE_STRICT", classifyHeader);
    }

    [Fact]
    public void Assemble_MinimalMode_ShouldSkipLongSystemPromptAndFewShot()
    {
        var config = new StubConfigProvider();
        var svc = new PromptAssemblyService(config, new DerivedTextBuilder());
        var samples = new List<CanonicalSample>
        {
            new()
            {
                SampleName = "SampleA",
                DerivedText = "[TARGET:P1_B01] BOOKING NO: SAMPLE111",
                ExpectedJson = "{\"bookingNo\":{\"rawValue\":\"SAMPLE111\"}}"
            }
        };

        var assembled = svc.Assemble(
            "SI_V1",
            "1.0",
            "MINIMAL_TASK_HEADER_V1",
            "[TARGET:P1_B01] BOOKING NO: REAL999",
            samples,
            promptMode: PromptAssemblyService.PromptModeMinimal,
            taskId: "shipping.document.extract");

        Assert.False(config.SystemPromptLoaded, "Minimal mode must not load long system.md prompt.");
        Assert.Equal(PromptAssemblyService.PromptModeMinimal, assembled.PromptMode);
        Assert.Equal("TASK=EXTRACT SCHEMA=SI_V1 VERSION=1.0 MODE=EVIDENCE_STRICT", assembled.SystemPrompt);
        Assert.Empty(assembled.FewShotTurns);
        Assert.Equal(0, assembled.CanonicalSampleCount);
        Assert.Equal("<TARGET_DOCUMENT>\n[TARGET:P1_B01] BOOKING NO: REAL999\n</TARGET_DOCUMENT>", assembled.UserPrompt);
        Assert.DoesNotContain("<OUTPUT_REQUIREMENTS>", assembled.UserPrompt);
    }

    [Fact]
    public void Assemble_ZeroShotMode_ShouldLoadSystemPromptButIgnoreSamples()
    {
        var config = new StubConfigProvider();
        var svc = new PromptAssemblyService(config, new DerivedTextBuilder());
        var samples = new List<CanonicalSample>
        {
            new()
            {
                SampleName = "SampleA",
                DerivedText = "[TARGET:P1_B01] SAMPLE",
                ExpectedJson = "{}"
            }
        };

        var assembled = svc.Assemble(
            "SI_V1",
            "1.0",
            "SI_V1_PROMPT_1",
            "[TARGET:P1_B01] REAL",
            samples,
            promptMode: PromptAssemblyService.PromptModeZeroShot);

        Assert.True(config.SystemPromptLoaded);
        Assert.Equal("SYSTEM PROMPT RULES", assembled.SystemPrompt);
        Assert.Equal(PromptAssemblyService.PromptModeZeroShot, assembled.PromptMode);
        Assert.Empty(assembled.FewShotTurns);
        Assert.Equal(0, assembled.CanonicalSampleCount);
    }

    [Fact]
    public void BuildMinimalSystemHeader_SparseFormat_ShouldEmitSparseMode()
    {
        var header = PromptAssemblyService.BuildMinimalSystemHeader("shipping.document.extract", "DG_REQUEST_V1", "1.0", "sparse");
        Assert.Equal("TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT_SPARSE", header);
    }

    [Fact]
    public void SparseExtractionHydrator_ShouldFillMissingFieldsAndPreserveUnknownKeys()
    {
        var spec = new DocumentSchemaSpec
        {
            TargetSchema = "DG_REQUEST_V1",
            SchemaVersion = "1.0",
            Header = new HeaderSpec
            {
                Fields = new List<FieldSpec>
                {
                    new() { Key = "operator", Label = "Operator" },
                    new() { Key = "bookingRef", Label = "Booking Ref", Required = true }
                }
            },
            ChildGroups = new List<ChildGroupSpec>
            {
                new()
                {
                    Key = "goods",
                    Label = "Goods",
                    Fields = new List<FieldSpec>
                    {
                        new() { Key = "unNo", Label = "UN No" },
                        new() { Key = "flashPoint", Label = "Flash Point" }
                    }
                },
                new()
                {
                    Key = "segGroups",
                    Label = "Seg Groups",
                    Fields = new List<FieldSpec>
                    {
                        new() { Key = "segGroupCode", Label = "Seg Group" }
                    }
                }
            }
        };

        var sparseJson = """
        {
          "schema": "DG_REQUEST_V1",
          "schemaVersion": "1.0",
          "bookingRef": { "rawValue": "BK123", "evidence": [{"blockId": "E_BODY_B001", "quote": "BK123"}] },
          "goods": {
            "items": [
              {
                "unNo": { "rawValue": "1247" },
                "hallucinatedSubKey": { "rawValue": "BAD", "status": "PRESENT", "evidence": [] }
              }
            ]
          },
          "hallucinatedRootKey": { "rawValue": "BAD", "status": "PRESENT", "evidence": [] }
        }
        """;

        var hydrated = SparseExtractionHydrator.HydrateToFullSchema(sparseJson, spec, "DG_REQUEST_V1", "1.0");
        using var doc = JsonDocument.Parse(hydrated);
        var root = doc.RootElement;

        Assert.Equal("NOT_FOUND", root.GetProperty("operator").GetProperty("status").GetString());
        Assert.Equal("BK123", root.GetProperty("bookingRef").GetProperty("rawValue").GetString());
        Assert.Equal("PRESENT", root.GetProperty("bookingRef").GetProperty("status").GetString());
        Assert.Equal("PRESENT", root.GetProperty("goods").GetProperty("status").GetString());
        Assert.Equal("NOT_FOUND", root.GetProperty("segGroups").GetProperty("status").GetString());
        Assert.Equal(0, root.GetProperty("segGroups").GetProperty("items").GetArrayLength());

        var g0 = root.GetProperty("goods").GetProperty("items")[0];
        Assert.Equal("1247", g0.GetProperty("unNo").GetProperty("rawValue").GetString());
        Assert.Equal("PRESENT", g0.GetProperty("unNo").GetProperty("status").GetString());
        Assert.Equal("NOT_FOUND", g0.GetProperty("flashPoint").GetProperty("status").GetString());

        // Must preserve unknown keys so DeterministicValidator still flags them
        Assert.True(g0.TryGetProperty("hallucinatedSubKey", out _));
        Assert.True(root.TryGetProperty("hallucinatedRootKey", out _));
    }
}
