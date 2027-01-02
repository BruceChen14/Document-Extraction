using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.DomainCore;

public sealed class DocumentClassificationResult
{
    public string PredictedSchema { get; set; } = "UNKNOWN";
    public string? SchemaVersion { get; set; }
    public double Confidence { get; set; }
    public string Method { get; set; } = "RULES"; // "COVER_EMAIL_RULE", "KEYWORD_RULES", "LLM_FALLBACK"
    public string Reason { get; set; } = string.Empty;
    public List<string> MatchedCues { get; set; } = new();
}

/// <summary>
/// Single-case shipping document auto-classification task (shipping.document.classify):
/// 1. Detects COVER_EMAIL_ONLY (short forwarding email with child attachments) -> transitions PARSED -> SKIPPED.
/// 2. Fast deterministic keyword/cue scoring against enabled schemas in ISchemaRegistry.
/// 3. Lightweight LLM fallback (front blocks only) if rules are uncertain.
/// 4. High confidence (>= 0.70) updates doc.TargetSchema & stays PARSED; low confidence / UNKNOWN -> PENDING_REVIEW (CLASSIFICATION_REQUIRED).
/// </summary>
public sealed class ShippingDocumentClassifyTaskHandler : IDomainTaskHandler
{
    public const string TaskIdValue = "shipping.document.classify";
    public const double AutoClassifyConfidenceThreshold = 0.70;

    private static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly Regex CoverEmailPhraseRegex = new(
        @"\b(please\s+find\s+attached|pls\s+find\s+attached|see\s+attached|attached\s+(herewith|please|is|are)|for\s+your\s+(reference|action|handling)|fyi|forwarded\s+for)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnNumberCueRegex = new(@"\bUN\s*\d{4}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ITaskRegistry _taskRegistry;
    private readonly IModelRegistry _modelRegistry;
    private readonly ISchemaRegistry _schemaRegistry;
    private readonly IDocumentRepository _documentRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDerivedTextBuilder _derivedTextBuilder;
    private readonly IExtractionProvider _extractionProvider;

    public string TaskId => TaskIdValue;

    public ShippingDocumentClassifyTaskHandler(
        ITaskRegistry taskRegistry,
        IModelRegistry modelRegistry,
        ISchemaRegistry schemaRegistry,
        IDocumentRepository documentRepository,
        IFileStorageService fileStorageService,
        IDerivedTextBuilder derivedTextBuilder,
        IExtractionProvider extractionProvider)
    {
        _taskRegistry = taskRegistry;
        _modelRegistry = modelRegistry;
        _schemaRegistry = schemaRegistry;
        _documentRepository = documentRepository;
        _fileStorageService = fileStorageService;
        _derivedTextBuilder = derivedTextBuilder;
        _extractionProvider = extractionProvider;
    }

    public async Task<TaskExecutionResult> ExecuteAsync(
        TaskExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.DocId))
        {
            throw new ArgumentException("DocId is required for task 'shipping.document.classify'.", nameof(context));
        }

        var doc = await _documentRepository.GetByIdAsync(context.DocId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{context.DocId}' not found.");
        }

        if (string.IsNullOrWhiteSpace(doc.DocReprPath) || !_fileStorageService.Exists(doc.DocReprPath))
        {
            throw new InvalidOperationException($"Document '{context.DocId}' does not have a generated DocumentRepresentation. Parse it first.");
        }

        var reprText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
        var representation = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprText)
            ?? throw new InvalidDataException($"Failed to deserialize DocumentRepresentation for '{doc.DocId}'.");

        var derived = _derivedTextBuilder.Build(representation, blockNamespace: "TARGET", includeQuotedHistory: false);
        var enabledSchemas = _schemaRegistry
            .ListSchemas(includeDisabled: false)
            .Where(s => s.AutoClassifyEligible)
            .ToList();

        var skipLlmFallback = ReadBoolParameter(context.Parameters, "disableLlmFallback") ?? false;
        string? resolvedModelName = null;
        string? resolvedProfileId = null;
        string inferenceMode = "rules";
        int? promptTokens = null;
        int? completionTokens = null;

        // 1. Check COVER_EMAIL_ONLY (short forwarding email with child attachments)
        var classification = TryDetectCoverEmailOnly(doc, representation);

        // 2. Fast deterministic keyword/cue rule classifier
        if (classification == null)
        {
            var ruleResult = ClassifyByRules(derived.DerivedText, representation, enabledSchemas);
            if (ruleResult.Confidence >= AutoClassifyConfidenceThreshold)
            {
                classification = ruleResult;
            }
            else if (!skipLlmFallback && enabledSchemas.Count > 0)
            {
                // 3. Lightweight LLM fallback (front ~1500 chars only)
                var taskDef = _taskRegistry.GetTask(TaskId);
                var profile = taskDef != null
                    ? _modelRegistry.ResolveProfile(taskDef, "AUTO", context.ModelProfileOverride)
                    : null;
                resolvedProfileId = profile?.ProfileId;
                inferenceMode = profile?.InferenceMode ?? "prompt";

                var llmAttempt = await TryClassifyWithLlmAsync(
                    doc.DocId,
                    derived.DerivedText,
                    enabledSchemas,
                    profile,
                    cancellationToken);

                resolvedModelName = llmAttempt.ModelName;
                promptTokens = llmAttempt.PromptTokens;
                completionTokens = llmAttempt.CompletionTokens;

                classification = llmAttempt.Result ?? ruleResult;
            }
            else
            {
                classification = ruleResult;
            }
        }

        // Normalize predicted schema against enabled registry
        DocumentSchemaSpec? matchedSpec = null;
        if (!string.Equals(classification.PredictedSchema, "COVER_EMAIL_ONLY", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(classification.PredictedSchema, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
        {
            matchedSpec = enabledSchemas.FirstOrDefault(s =>
                string.Equals(s.TargetSchema, classification.PredictedSchema, StringComparison.OrdinalIgnoreCase));
            if (matchedSpec != null)
            {
                classification.PredictedSchema = matchedSpec.TargetSchema;
                classification.SchemaVersion = matchedSpec.SchemaVersion;
            }
            else
            {
                classification.PredictedSchema = "UNKNOWN";
                classification.Confidence = Math.Min(classification.Confidence, 0.3);
            }
        }

        var classificationJson = JsonSerializer.Serialize(classification, CamelCaseOptions);

        // 4. Persist classification decision when DryRun == false
        if (!context.DryRun)
        {
            doc.ClassificationJson = classificationJson;
            doc.UpdatedAt = DateTime.UtcNow;

            if (string.Equals(classification.PredictedSchema, "COVER_EMAIL_ONLY", StringComparison.OrdinalIgnoreCase))
            {
                if (doc.Status == DocumentStatus.PARSED)
                {
                    var skipEv = doc.TransitionTo(
                        DocumentStatus.SKIPPED,
                        "COVER_EMAIL_SKIPPED",
                        classificationJson);
                    await _documentRepository.AddEventAsync(skipEv, cancellationToken);
                }
            }
            else if (matchedSpec != null && classification.Confidence >= AutoClassifyConfidenceThreshold)
            {
                doc.TargetSchema = matchedSpec.TargetSchema;
                doc.SchemaVersion = matchedSpec.SchemaVersion;

                await _documentRepository.AddEventAsync(new DocumentEvent
                {
                    DocId = doc.DocId,
                    EventType = "DOCUMENT_CLASSIFIED",
                    FromStatus = doc.Status.ToString(),
                    ToStatus = doc.Status.ToString(),
                    DetailsJson = classificationJson,
                    CreatedAt = DateTime.UtcNow
                }, cancellationToken);
            }
            else
            {
                // Low confidence or UNKNOWN -> route to PENDING_REVIEW for human reclassification
                doc.ValidationErrors = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        errorCode = "CLASSIFICATION_REQUIRED",
                        severity = "BLOCKING_ERROR",
                        fieldPath = "$.targetSchema",
                        message = $"Automatic classification uncertain (predicted='{classification.PredictedSchema}', confidence={classification.Confidence:F2}). Please select the target schema and reclassify."
                    }
                }, CamelCaseOptions);

                if (doc.Status == DocumentStatus.PARSED)
                {
                    var reviewEv = doc.TransitionTo(
                        DocumentStatus.PENDING_REVIEW,
                        "CLASSIFICATION_REQUIRED",
                        classificationJson);
                    await _documentRepository.AddEventAsync(reviewEv, cancellationToken);
                }
            }

            await _documentRepository.SaveChangesAsync(cancellationToken);
        }

        var outputPayload = new
        {
            docId = doc.DocId,
            status = doc.Status.ToString(),
            targetSchema = doc.TargetSchema,
            schemaVersion = doc.SchemaVersion,
            dryRun = context.DryRun,
            classification
        };

        return new TaskExecutionResult
        {
            ExecutionId = context.ExecutionId,
            TaskId = TaskId,
            Success = true,
            TargetSchema = classification.PredictedSchema,
            ModelProfileId = resolvedProfileId,
            ResolvedModelName = resolvedModelName,
            InferenceMode = inferenceMode,
            IsDryRun = context.DryRun,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            OutputJson = JsonSerializer.Serialize(outputPayload, CamelCaseOptions)
        };
    }

    private static DocumentClassificationResult? TryDetectCoverEmailOnly(
        Document doc,
        DocumentRepresentationDto repr)
    {
        if (doc.SourceType != SourceType.EMAIL || repr.Email == null)
        {
            return null;
        }

        if (doc.Attachments.Count == 0)
        {
            return null;
        }

        var body = (repr.Email.LatestBodyText ?? "").Trim();
        var hasTableCells = repr.Email.Blocks.Any(b => string.Equals(b.Type, "table_cell", StringComparison.OrdinalIgnoreCase));
        if (hasTableCells)
        {
            return null;
        }

        var looksLikeForwarding = CoverEmailPhraseRegex.IsMatch(body);
        var hasSubstantiveFields =
            body.Contains("PORT OF LOADING", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("SHIPPER:", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("CONSIGNEE:", StringComparison.OrdinalIgnoreCase) ||
            UnNumberCueRegex.IsMatch(body) ||
            body.Contains("OVER HEIGHT", StringComparison.OrdinalIgnoreCase);

        if (!hasSubstantiveFields && (body.Length <= 260 && (looksLikeForwarding || body.Length <= 120)))
        {
            return new DocumentClassificationResult
            {
                PredictedSchema = "COVER_EMAIL_ONLY",
                Confidence = 0.95,
                Method = "COVER_EMAIL_RULE",
                Reason = $"Short email body ({body.Length} chars) with {doc.Attachments.Count} attachment(s) and no substantive cargo fields.",
                MatchedCues = new List<string> { "HAS_ATTACHMENTS", looksLikeForwarding ? "FORWARDING_PHRASE" : "SHORT_BODY" }
            };
        }

        return null;
    }

    public static DocumentClassificationResult ClassifyByRules(
        string derivedText,
        DocumentRepresentationDto repr,
        IReadOnlyList<DocumentSchemaSpec> enabledSchemas)
    {
        var searchCorpus = $"{repr.Email?.Headers?.Subject ?? ""}\n{derivedText}";
        var scores = new List<(DocumentSchemaSpec Spec, double Score, List<string> Cues)>();

        foreach (var spec in enabledSchemas)
        {
            double score = 0;
            var cues = new List<string>();
            var key = spec.TargetSchema.ToUpperInvariant();

            if (key.Contains("DG") || key.Contains("HAZMAT") || key.Contains("DANGEROUS"))
            {
                if (UnNumberCueRegex.IsMatch(searchCorpus)) { score += 4.0; cues.Add("UN_NUMBER"); }
                score += MatchCue(searchCorpus, "DANGEROUS GOODS", 3.5, cues);
                score += MatchCue(searchCorpus, "IMDG", 3.5, cues);
                score += MatchCue(searchCorpus, "FLASH POINT", 2.5, cues);
                score += MatchCue(searchCorpus, "PACKING GROUP", 2.5, cues);
                score += MatchCue(searchCorpus, "PROPER SHIPPING NAME", 3.0, cues);
                score += MatchCue(searchCorpus, "EMERGENCY CONTACT", 1.5, cues);
                score += MatchCue(searchCorpus, "DG BOOKING", 3.5, cues);
            }
            else if (key.Contains("OOG") || key.Contains("OUT_OF_GAUGE"))
            {
                score += MatchCue(searchCorpus, "OUT OF GAUGE", 4.0, cues);
                score += MatchCue(searchCorpus, "OOG", 3.5, cues);
                score += MatchCue(searchCorpus, "FLAT RACK", 3.0, cues);
                score += MatchCue(searchCorpus, "OPEN TOP", 3.0, cues);
                score += MatchCue(searchCorpus, "OVER HEIGHT", 3.0, cues);
                score += MatchCue(searchCorpus, "OVER WIDTH", 3.0, cues);
                score += MatchCue(searchCorpus, "OVER LENGTH", 2.5, cues);
                score += MatchCue(searchCorpus, "LASHING", 1.5, cues);
            }
            else if (key.Contains("SI_"))
            {
                score += MatchCue(searchCorpus, "SHIPPING INSTRUCTION", 4.0, cues);
                score += MatchCue(searchCorpus, "BILL OF LADING", 2.5, cues);
                score += MatchCue(searchCorpus, "BOOKING NO", 1.5, cues);
                score += MatchCue(searchCorpus, "SHIPPER", 1.5, cues);
                score += MatchCue(searchCorpus, "CONSIGNEE", 1.5, cues);
                score += MatchCue(searchCorpus, "PORT OF LOADING", 1.5, cues);
                score += MatchCue(searchCorpus, "PORT OF DISCHARGE", 1.5, cues);
                score += MatchCue(searchCorpus, "CONTAINER NO", 1.5, cues);
            }
            else
            {
                // Generic schema cue matching using displayName & field labels
                if (!string.IsNullOrWhiteSpace(spec.DisplayName))
                {
                    score += MatchCue(searchCorpus, spec.DisplayName, 3.0, cues);
                }
                foreach (var f in spec.Header.Fields.Take(6))
                {
                    if (!string.IsNullOrWhiteSpace(f.Label) && f.Label.Length >= 4)
                    {
                        score += MatchCue(searchCorpus, f.Label, 1.0, cues);
                    }
                }
            }

            scores.Add((spec, score, cues));
        }

        var ordered = scores.OrderByDescending(s => s.Score).ToList();
        if (ordered.Count == 0 || ordered[0].Score <= 0.0)
        {
            return new DocumentClassificationResult
            {
                PredictedSchema = "UNKNOWN",
                Confidence = 0.0,
                Method = "KEYWORD_RULES",
                Reason = "No domain keyword cues matched any enabled schema."
            };
        }

        var top = ordered[0];
        var secondScore = ordered.Count > 1 ? ordered[1].Score : 0.0;
        var margin = top.Score - secondScore;

        // Require clear signal (>= 4.0 score and clear lead over runner-up) for high-confidence rule classification
        double confidence;
        if (top.Score >= 5.0 && margin >= 2.0)
        {
            confidence = Math.Min(0.95, 0.75 + (margin / 20.0));
        }
        else if (top.Score >= 3.5 && secondScore == 0.0)
        {
            confidence = 0.80;
        }
        else
        {
            confidence = Math.Min(0.60, top.Score / 10.0);
        }

        return new DocumentClassificationResult
        {
            PredictedSchema = confidence >= AutoClassifyConfidenceThreshold ? top.Spec.TargetSchema : "UNKNOWN",
            SchemaVersion = confidence >= AutoClassifyConfidenceThreshold ? top.Spec.SchemaVersion : null,
            Confidence = Math.Round(confidence, 3),
            Method = "KEYWORD_RULES",
            Reason = $"Top rule match '{top.Spec.TargetSchema}' (score={top.Score:F1}, runnerUp={secondScore:F1}).",
            MatchedCues = top.Cues
        };
    }

    private async Task<(DocumentClassificationResult? Result, string? ModelName, int? PromptTokens, int? CompletionTokens)> TryClassifyWithLlmAsync(
        string docId,
        string derivedText,
        IReadOnlyList<DocumentSchemaSpec> enabledSchemas,
        ModelProfile? profile,
        CancellationToken cancellationToken)
    {
        var snippet = derivedText.Length <= 1500 ? derivedText : derivedText[..1500];
        var schemaChoices = enabledSchemas.Select(s => s.TargetSchema).Append("UNKNOWN").ToList();
        var schemaDescriptions = string.Join("\n", enabledSchemas.Select(s => $"- {s.TargetSchema}: {s.DisplayName} ({s.Description})"));

        var classifyJsonSchema = JsonSerializer.Serialize(new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "predictedSchema", "confidence", "reason" },
            properties = new
            {
                predictedSchema = new { type = "string", @enum = schemaChoices },
                confidence = new { type = "number", minimum = 0.0, maximum = 1.0 },
                reason = new { type = "string" }
            }
        });

        var systemPrompt =
            "You are a shipping document classifier. Classify the document into ONE of the available schemas, or \"UNKNOWN\" if it does not match any schema. Return strictly valid JSON.";

        var userPrompt =
            $"Available schemas:\n{schemaDescriptions}\n- UNKNOWN: Does not clearly match any listed schema\n\n" +
            $"<DOCUMENT_SNIPPET>\n{snippet}\n</DOCUMENT_SNIPPET>";

        try
        {
            var providerResult = await _extractionProvider.ExtractAsync(
                new ExtractionRequest
                {
                    DocId = docId,
                    TargetSchema = "AUTO",
                    SchemaVersion = "1.0",
                    ModelOverride = profile?.ModelName,
                    SystemPrompt = systemPrompt,
                    UserPrompt = userPrompt,
                    JsonSchemaText = classifyJsonSchema,
                    TemperatureOverride = profile?.Temperature ?? 0.0,
                    ContextWindowOverride = profile?.ContextWindow ?? 4096,
                    MaxOutputTokensOverride = profile?.MaxOutputTokens ?? 512,
                    UseJsonSchemaFormatOverride = true
                },
                cancellationToken);

            if (!providerResult.Success || string.IsNullOrWhiteSpace(providerResult.NormalizedJson))
            {
                return (null, providerResult.ModelName, providerResult.PromptTokens, providerResult.CompletionTokens);
            }

            using var parsed = JsonDocument.Parse(providerResult.NormalizedJson);
            var root = parsed.RootElement;
            var pred = root.TryGetProperty("predictedSchema", out var pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString() ?? "UNKNOWN"
                : "UNKNOWN";
            var conf = root.TryGetProperty("confidence", out var cEl) && cEl.ValueKind == JsonValueKind.Number
                ? Math.Clamp(cEl.GetDouble(), 0.0, 1.0)
                : 0.0;
            var reason = root.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String
                ? rEl.GetString() ?? ""
                : "";

            return (
                new DocumentClassificationResult
                {
                    PredictedSchema = pred,
                    Confidence = Math.Round(conf, 3),
                    Method = "LLM_FALLBACK",
                    Reason = reason
                },
                providerResult.ModelName,
                providerResult.PromptTokens,
                providerResult.CompletionTokens);
        }
        catch
        {
            return (null, profile?.ModelName, null, null);
        }
    }

    private static double MatchCue(string corpus, string phrase, double weight, List<string> matchedCues)
    {
        if (corpus.Contains(phrase, StringComparison.OrdinalIgnoreCase))
        {
            matchedCues.Add(phrase);
            return weight;
        }
        return 0.0;
    }

    private static bool? ReadBoolParameter(IReadOnlyDictionary<string, object?> parameters, string key)
    {
        if (!parameters.TryGetValue(key, out var raw) || raw == null) return null;
        if (raw is bool b) return b;
        if (raw is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
        }
        if (raw is string s && bool.TryParse(s, out var parsed)) return parsed;
        return null;
    }
}
