using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Entities;
using Xunit;

namespace DocExtraction.Tests.Unit.Services;

public class PromptAssemblyServiceTests
{
    private class StubConfigProvider : IExtractionConfigProvider
    {
        public string LoadSchemaJson(string targetSchema, string schemaVersion) => "{\"type\":\"object\"}";
        public string LoadSystemPrompt(string targetSchema, string promptVersion) => "SYSTEM PROMPT RULES";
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
        Assert.Contains("<EXAMPLES>", assembled.UserPrompt);
        Assert.Contains("[EXAMPLE_01:P1_B01] BOOKING NO: SAMPLE111", assembled.UserPrompt);
        Assert.Contains("=== EXAMPLE_01 TABLE P1_T1 ===", assembled.UserPrompt);
        Assert.Contains("[EXAMPLE_01:P1_T1_R1_C1] TGHU0000001", assembled.UserPrompt);
        Assert.Contains("[TARGET:P1_B01] BOOKING NO: REAL999", assembled.UserPrompt);

        // Ensure EXAMPLE block never retains TARGET: prefix
        var examplesSection = assembled.UserPrompt[
            assembled.UserPrompt.IndexOf("<EXAMPLES>", StringComparison.Ordinal)..
            assembled.UserPrompt.IndexOf("</EXAMPLES>", StringComparison.Ordinal)];
        Assert.DoesNotContain("[TARGET:", examplesSection);
    }

    [Fact]
    public void Assemble_WithNoSamples_ShouldBuildZeroShotPrompt()
    {
        var svc = new PromptAssemblyService(new StubConfigProvider(), new DerivedTextBuilder());
        var assembled = svc.Assemble("SI_V1", "1.0", "SI_V1_PROMPT_1", "[TARGET:P1_B01] BOOKING NO: ZERO123", Array.Empty<CanonicalSample>());

        Assert.Equal(0, assembled.CanonicalSampleCount);
        Assert.DoesNotContain("</EXAMPLES>", assembled.UserPrompt);
        Assert.DoesNotContain("EXAMPLE_01", assembled.UserPrompt);
        Assert.Contains("<TARGET_DOCUMENT>", assembled.UserPrompt);
        Assert.Contains("[TARGET:P1_B01] BOOKING NO: ZERO123", assembled.UserPrompt);
    }
}
