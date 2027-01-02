using System.Text;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Services;

public class AssembledPrompt
{
    public string PromptMode { get; set; } = "full";
    public string SystemPrompt { get; set; } = "";
    public List<ExtractionChatTurn> FewShotTurns { get; set; } = new();
    public string UserPrompt { get; set; } = "";
    public string SchemaJson { get; set; } = "";
    public int CanonicalSampleCount { get; set; }
    public int EstimatedTotalTokens { get; set; }
}

public class PromptAssemblyService
{
    public const string PromptModeFull = "full";
    public const string PromptModeZeroShot = "zero_shot";
    public const string PromptModeMinimal = "minimal";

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

    /// <summary>
    /// Single canonical minimal system header generator shared by inference (promptMode="minimal")
    /// and training dataset export to eliminate Train-Serve Skew.
    /// Format: TASK=&lt;ACTION&gt; SCHEMA=&lt;TARGET_SCHEMA&gt; VERSION=&lt;SCHEMA_VERSION&gt; MODE=EVIDENCE_STRICT[_SPARSE]
    /// </summary>
    public static string BuildMinimalSystemHeader(
        string taskId,
        string targetSchema,
        string schemaVersion,
        string? outputFormat = null)
    {
        var taskAction = ResolveTaskAction(taskId);
        var normalizedSchema = (targetSchema ?? string.Empty).Trim().ToUpperInvariant();
        var normalizedVersion = (schemaVersion ?? string.Empty).Trim();
        var normalizedFormat = outputFormat?.Trim().ToLowerInvariant();
        var mode = normalizedFormat switch
        {
            "sparse" => "EVIDENCE_STRICT_SPARSE",
            "sparse_ref" => "EVIDENCE_STRICT_SPARSE_REF",
            _ => "EVIDENCE_STRICT"
        };
        return $"TASK={taskAction} SCHEMA={normalizedSchema} VERSION={normalizedVersion} MODE={mode}";
    }

    public AssembledPrompt Assemble(
        string targetSchema,
        string schemaVersion,
        string promptVersion,
        string targetDerivedText,
        IReadOnlyList<CanonicalSample> canonicalSamples)
    {
        var inferredMode = canonicalSamples.Count > 0 ? PromptModeFull : PromptModeZeroShot;
        return Assemble(
            targetSchema,
            schemaVersion,
            promptVersion,
            targetDerivedText,
            canonicalSamples,
            promptMode: inferredMode,
            taskId: "shipping.document.extract");
    }

    public AssembledPrompt Assemble(
        string targetSchema,
        string schemaVersion,
        string promptVersion,
        string targetDerivedText,
        IReadOnlyList<CanonicalSample> canonicalSamples,
        string? promptMode,
        string taskId = "shipping.document.extract",
        string? outputFormat = null)
    {
        var normalizedMode = NormalizePromptMode(promptMode);
        var schemaJson = _configProvider.LoadSchemaJson(targetSchema, schemaVersion);

        if (normalizedMode == PromptModeMinimal)
        {
            var minimalSystemPrompt = BuildMinimalSystemHeader(taskId, targetSchema, schemaVersion, outputFormat);
            var minimalUserPrompt =
                "<TARGET_DOCUMENT>\n" +
                $"{targetDerivedText.Trim()}\n" +
                "</TARGET_DOCUMENT>";

            var minimalTokens =
                _derivedTextBuilder.EstimateTokens(minimalSystemPrompt) +
                _derivedTextBuilder.EstimateTokens(minimalUserPrompt);

            return new AssembledPrompt
            {
                PromptMode = PromptModeMinimal,
                SystemPrompt = minimalSystemPrompt,
                FewShotTurns = new List<ExtractionChatTurn>(),
                UserPrompt = minimalUserPrompt,
                SchemaJson = schemaJson,
                CanonicalSampleCount = 0,
                EstimatedTotalTokens = minimalTokens
            };
        }

        var systemPrompt = _configProvider.LoadSystemPrompt(targetSchema, promptVersion);
        var effectiveSamples = normalizedMode == PromptModeFull
            ? canonicalSamples
            : Array.Empty<CanonicalSample>();

        // Build isolated multi-turn few-shot conversation turns so local 7B/8B models
        // never confuse EXAMPLE documents with the final TARGET_DOCUMENT.
        var fewShotTurns = new List<ExtractionChatTurn>(effectiveSamples.Count);
        var totalEstimatedTokens = _derivedTextBuilder.EstimateTokens(systemPrompt);

        for (int i = 0; i < effectiveSamples.Count; i++)
        {
            var sample = effectiveSamples[i];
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
        sb.AppendLine("2. Extract STRICTLY from <TARGET_DOCUMENT> above. NEVER copy ANY field value, entity name, identifier, quote, or blockId from previous example turns.");
        sb.AppendLine("3. Every PRESENT field MUST include rawValue (exact text from <TARGET_DOCUMENT>, no unit or code normalization) and evidence with the exact TARGET blockId (without the TARGET: prefix) and a verbatim quote from that block.");
        sb.AppendLine("4. If a field is NOT present in <TARGET_DOCUMENT>, set status to \"NOT_FOUND\", rawValue to null, and evidence to [].");
        sb.AppendLine("</OUTPUT_REQUIREMENTS>");

        var userPrompt = sb.ToString();
        totalEstimatedTokens += _derivedTextBuilder.EstimateTokens(userPrompt);

        return new AssembledPrompt
        {
            PromptMode = normalizedMode,
            SystemPrompt = systemPrompt,
            FewShotTurns = fewShotTurns,
            UserPrompt = userPrompt,
            SchemaJson = schemaJson,
            CanonicalSampleCount = effectiveSamples.Count,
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

    private static string NormalizePromptMode(string? promptMode)
    {
        if (string.IsNullOrWhiteSpace(promptMode))
        {
            return PromptModeFull;
        }

        var normalized = promptMode.Trim().ToLowerInvariant();
        return normalized switch
        {
            PromptModeFull => PromptModeFull,
            PromptModeZeroShot => PromptModeZeroShot,
            PromptModeMinimal => PromptModeMinimal,
            _ => throw new ArgumentException(
                $"Unsupported promptMode '{promptMode}'. Allowed values: '{PromptModeFull}', '{PromptModeZeroShot}', '{PromptModeMinimal}'.",
                nameof(promptMode))
        };
    }

    private static string ResolveTaskAction(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return "EXTRACT";
        }

        var trimmed = taskId.Trim();
        var lastDot = trimmed.LastIndexOf('.');
        var segment = lastDot >= 0 && lastDot < trimmed.Length - 1
            ? trimmed[(lastDot + 1)..]
            : trimmed;
        return segment.ToUpperInvariant();
    }
}
