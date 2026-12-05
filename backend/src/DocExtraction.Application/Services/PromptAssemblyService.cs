using System.Text;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Services;

public class AssembledPrompt
{
    public string SystemPrompt { get; set; } = "";
    public List<ExtractionChatTurn> FewShotTurns { get; set; } = new();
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

        // Build isolated multi-turn few-shot conversation turns so local 7B/8B models
        // never confuse EXAMPLE documents with the final TARGET_DOCUMENT.
        var fewShotTurns = new List<ExtractionChatTurn>(canonicalSamples.Count);
        var totalEstimatedTokens = _derivedTextBuilder.EstimateTokens(systemPrompt);

        for (int i = 0; i < canonicalSamples.Count; i++)
        {
            var sample = canonicalSamples[i];
            var exampleNs = $"EXAMPLE_{i + 1:00}";
            var isolatedText = ApplyExampleNamespace(sample.DerivedText, exampleNs);

            var exampleUser =
                $"<EXAMPLE_DOCUMENT id=\"{exampleNs}\" name=\"{sample.SampleName}\">\n" +
                $"{isolatedText}\n" +
                "</EXAMPLE_DOCUMENT>\n" +
                $"Extract schema \"{targetSchema}\" version \"{schemaVersion}\" strictly from this document.";

            var exampleAssistant = sample.ExpectedJson.Trim();

            fewShotTurns.Add(new ExtractionChatTurn
            {
                UserContent = exampleUser,
                AssistantContent = exampleAssistant
            });

            totalEstimatedTokens += _derivedTextBuilder.EstimateTokens(exampleUser) +
                                    _derivedTextBuilder.EstimateTokens(exampleAssistant);
        }

        var sb = new StringBuilder();
        sb.AppendLine("<TARGET_DOCUMENT>");
        sb.AppendLine(targetDerivedText.Trim());
        sb.AppendLine("</TARGET_DOCUMENT>");
        sb.AppendLine();
        sb.AppendLine("<OUTPUT_REQUIREMENTS>");
        sb.AppendLine($"1. Return ONLY a single valid JSON object matching schema \"{targetSchema}\" version \"{schemaVersion}\".");
        sb.AppendLine("2. Extract STRICTLY from <TARGET_DOCUMENT> above. NEVER copy ANY company name, booking number, port, container number, quote, or blockId from previous example turns.");
        sb.AppendLine("3. Every PRESENT field MUST include rawValue (exact text from <TARGET_DOCUMENT>, no unit or UN/LOCODE conversion) and evidence with the exact TARGET blockId (without the TARGET: prefix) and a verbatim quote from that block.");
        sb.AppendLine("4. If a field is NOT present in <TARGET_DOCUMENT>, set status to \"NOT_FOUND\", rawValue to null, and evidence to [].");
        sb.AppendLine("</OUTPUT_REQUIREMENTS>");

        var userPrompt = sb.ToString();
        totalEstimatedTokens += _derivedTextBuilder.EstimateTokens(userPrompt);

        return new AssembledPrompt
        {
            SystemPrompt = systemPrompt,
            FewShotTurns = fewShotTurns,
            UserPrompt = userPrompt,
            SchemaJson = schemaJson,
            CanonicalSampleCount = canonicalSamples.Count,
            EstimatedTotalTokens = totalEstimatedTokens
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
