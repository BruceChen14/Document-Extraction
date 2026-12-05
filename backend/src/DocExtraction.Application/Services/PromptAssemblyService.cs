using System.Text;
using System.Text.RegularExpressions;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Services;

public class AssembledPrompt
{
    public string SystemPrompt { get; set; } = "";
    public string UserPrompt { get; set; } = "";
    public string SchemaJson { get; set; } = "";
    public int CanonicalSampleCount { get; set; }
    public int EstimatedTotalTokens { get; set; }
}

public class PromptAssemblyService
{
    // Matches [P1_B01], [TARGET:P1_B01], [E_BODY_T1_R2_C1], etc.
    private static readonly Regex BlockTagRegex = new(
        @"\[(?:(?:TARGET|EXAMPLE_\d+):)?([A-Z][A-Z0-9_]+)\]",
        RegexOptions.Compiled);

    private static readonly Regex TableHeaderRegex = new(
        @"===\s*(?:(?:TARGET|EXAMPLE_\d+)\s+)?TABLE\s+([A-Z0-9_]+)\s*===",
        RegexOptions.Compiled);

    private readonly IExtractionConfigProvider _configProvider;
    private readonly IDerivedTextBuilder _derivedTextBuilder;

    public PromptAssemblyService(
        IExtractionConfigProvider configProvider,
        IDerivedTextBuilder derivedTextBuilder)
    {
        _configProvider = configProvider;
        _derivedTextBuilder = derivedTextBuilder;
    }

    public AssembledPrompt Assemble(
        string targetSchema,
        string schemaVersion,
        string promptVersion,
        string targetDerivedText,
        IReadOnlyList<CanonicalSample> canonicalSamples)
    {
        var systemPrompt = _configProvider.LoadSystemPrompt(targetSchema, promptVersion);
        var schemaJson = _configProvider.LoadSchemaJson(targetSchema, schemaVersion);

        var sb = new StringBuilder();

        sb.AppendLine("<SCHEMA>");
        sb.AppendLine(schemaJson.Trim());
        sb.AppendLine("</SCHEMA>");
        sb.AppendLine();

        if (canonicalSamples.Count > 0)
        {
            sb.AppendLine("<EXAMPLES>");
            for (int i = 0; i < canonicalSamples.Count; i++)
            {
                var sample = canonicalSamples[i];
                var exampleNs = $"EXAMPLE_{i + 1:00}";
                var isolatedText = ApplyExampleNamespace(sample.DerivedText, exampleNs);

                sb.AppendLine($"<EXAMPLE id=\"{exampleNs}\" name=\"{sample.SampleName}\">");
                sb.AppendLine("<EXAMPLE_DOCUMENT>");
                sb.AppendLine(isolatedText);
                sb.AppendLine("</EXAMPLE_DOCUMENT>");
                sb.AppendLine("<EXAMPLE_OUTPUT>");
                sb.AppendLine(sample.ExpectedJson.Trim());
                sb.AppendLine("</EXAMPLE_OUTPUT>");
                sb.AppendLine("</EXAMPLE>");
            }
            sb.AppendLine("</EXAMPLES>");
            sb.AppendLine();
        }

        sb.AppendLine("<TARGET_DOCUMENT>");
        sb.AppendLine(targetDerivedText.Trim());
        sb.AppendLine("</TARGET_DOCUMENT>");
        sb.AppendLine();

        sb.AppendLine("<OUTPUT_REQUIREMENTS>");
        sb.AppendLine($"1. Return ONLY a single valid JSON object matching schema \"{targetSchema}\" version \"{schemaVersion}\".");
        sb.AppendLine("2. Extract strictly from <TARGET_DOCUMENT>. NEVER cite or copy any blockId, quote, or value from <EXAMPLES>.");
        sb.AppendLine("3. Every PRESENT field MUST include rawValue (unconverted raw text) and at least one evidence item citing a TARGET blockId (without the TARGET: prefix) and verbatim quote.");
        sb.AppendLine("4. If a field is absent in <TARGET_DOCUMENT>, set status to \"NOT_FOUND\", rawValue to null, and evidence to [].");
        sb.AppendLine("</OUTPUT_REQUIREMENTS>");

        var userPrompt = sb.ToString();
        var estimatedTokens = _derivedTextBuilder.EstimateTokens(systemPrompt) +
                              _derivedTextBuilder.EstimateTokens(userPrompt);

        return new AssembledPrompt
        {
            SystemPrompt = systemPrompt,
            UserPrompt = userPrompt,
            SchemaJson = schemaJson,
            CanonicalSampleCount = canonicalSamples.Count,
            EstimatedTotalTokens = estimatedTokens
        };
    }

    public static string ApplyExampleNamespace(string sampleDerivedText, string exampleNamespace)
    {
        var text = TableHeaderRegex.Replace(
            sampleDerivedText.Trim(),
            $"=== {exampleNamespace} TABLE $1 ===");
        text = BlockTagRegex.Replace(text, $"[{exampleNamespace}:$1]");
        return text;
    }
}
