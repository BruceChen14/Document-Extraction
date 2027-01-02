using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Services;

public class MetricsService
{
    public const string AuditPassAction = "AUTO_APPROVAL_AUDIT_PASS";
    public const string AuditFailAction = "AUTO_APPROVAL_AUDIT_FAIL";
    public const int DefaultMinSampleSize = 20;

    private static readonly HashSet<string> EvidenceErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "INVALID_EVIDENCE_ID",
        "EVIDENCE_QUOTE_MISMATCH",
        "EVIDENCE_VALUE_MISMATCH",
        "MISSING_EVIDENCE"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IMetricsRepository _metricsRepository;
    private readonly IDocumentRepository _documentRepository;
    private readonly IMasterDataService _masterDataService;
    private readonly ISchemaRegistry? _schemaRegistry;

    public MetricsService(
        IMetricsRepository metricsRepository,
        IDocumentRepository documentRepository,
        IMasterDataService masterDataService,
        ISchemaRegistry? schemaRegistry = null)
    {
        _metricsRepository = metricsRepository;
        _documentRepository = documentRepository;
        _masterDataService = masterDataService;
        _schemaRegistry = schemaRegistry;
    }

    public async Task<MetricsOverviewResponse> GetOverviewAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var docs = await _metricsRepository.GetDocumentsForMetricsAsync(fromUtc, toUtc, targetSchema, cancellationToken);

        int parseAttempts = 0;
        int parseSuccesses = 0;
        int extractionAttempts = 0;
        int extractionSuccesses = 0;
        int autoApprovedCount = 0;
        int humanReviewCount = 0;
        int humanApprovedCount = 0;
        int pendingReviewCount = 0;
        int processingFailedCount = 0;
        int rejectedCount = 0;
        int dispatchPendingCount = 0;
        int dispatchedCount = 0;

        int dispatchAttempts = 0;
        int dispatchSuccesses = 0;
        int dispatchDeadLetters = 0;

        var statusBreakdown = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var doc in docs)
        {
            var statusKey = doc.Status.ToString();
            statusBreakdown[statusKey] = statusBreakdown.GetValueOrDefault(statusKey) + 1;

            // Parse metrics
            var parseFailed = doc.Status == DocumentStatus.PROCESSING_FAILED &&
                              string.Equals(doc.ErrorStage, "PARSING", StringComparison.OrdinalIgnoreCase);
            var parseStarted = doc.ParsedAt.HasValue ||
                               parseFailed ||
                               doc.Events.Any(e => e.ToStatus == DocumentStatus.PARSING.ToString());
            if (parseStarted)
            {
                parseAttempts++;
                if (doc.ParsedAt.HasValue)
                {
                    parseSuccesses++;
                }
            }

            // Extraction metrics
            var extractFailed = doc.Status == DocumentStatus.PROCESSING_FAILED &&
                                string.Equals(doc.ErrorStage, "EXTRACTION", StringComparison.OrdinalIgnoreCase);
            var extractStarted = doc.ExtractedAt.HasValue ||
                                 extractFailed ||
                                 doc.Events.Any(e => e.ToStatus == DocumentStatus.EXTRACTING.ToString());
            if (extractStarted)
            {
                extractionAttempts++;
                if (doc.ExtractedAt.HasValue && !string.IsNullOrWhiteSpace(doc.DraftJson))
                {
                    extractionSuccesses++;
                }
            }

            // Auto-approval counted strictly via historical AutoApprovedAt (Spec 13.2)
            if (doc.AutoApprovedAt.HasValue)
            {
                autoApprovedCount++;
            }

            // Human review counted if document ever entered PENDING_REVIEW (or was human approved/rejected)
            var enteredHumanReview = doc.Status == DocumentStatus.PENDING_REVIEW ||
                                     doc.HumanApprovedAt.HasValue ||
                                     doc.Status == DocumentStatus.REJECTED ||
                                     doc.Events.Any(e => e.ToStatus == DocumentStatus.PENDING_REVIEW.ToString());
            if (enteredHumanReview)
            {
                humanReviewCount++;
            }

            if (doc.HumanApprovedAt.HasValue) humanApprovedCount++;
            if (doc.Status == DocumentStatus.PENDING_REVIEW) pendingReviewCount++;
            if (doc.Status == DocumentStatus.PROCESSING_FAILED) processingFailedCount++;
            if (doc.Status == DocumentStatus.REJECTED) rejectedCount++;
            if (doc.Status == DocumentStatus.DISPATCH_PENDING) dispatchPendingCount++;
            if (doc.Status == DocumentStatus.DISPATCHED) dispatchedCount++;

            // Outbox / Dispatch metrics
            foreach (var msg in doc.OutboxMessages)
            {
                var attempted = msg.Status == OutboxStatus.SENT ||
                                msg.Status == OutboxStatus.DEAD_LETTER ||
                                msg.RetryCount > 0;
                if (attempted)
                {
                    dispatchAttempts++;
                    if (msg.Status == OutboxStatus.SENT) dispatchSuccesses++;
                    if (msg.Status == OutboxStatus.DEAD_LETTER) dispatchDeadLetters++;
                }
            }
        }

        // Decided documents: documents that either auto-approved or entered human review
        var decidedCount = docs.Count(d =>
            d.AutoApprovedAt.HasValue ||
            d.Status == DocumentStatus.PENDING_REVIEW ||
            d.HumanApprovedAt.HasValue ||
            d.Status == DocumentStatus.REJECTED ||
            d.Events.Any(e => e.ToStatus == DocumentStatus.PENDING_REVIEW.ToString()));

        return new MetricsOverviewResponse
        {
            From = fromUtc,
            To = toUtc,
            TargetSchema = targetSchema,
            IngestionCount = docs.Count,
            ParseAttemptCount = parseAttempts,
            ParseSuccessCount = parseSuccesses,
            ParseSuccessRate = Ratio(parseSuccesses, parseAttempts),
            ExtractionAttemptCount = extractionAttempts,
            ExtractionSuccessCount = extractionSuccesses,
            ExtractionSuccessRate = Ratio(extractionSuccesses, extractionAttempts),
            DecidedDocumentCount = decidedCount,
            AutoApprovedCount = autoApprovedCount,
            AutoApprovalCoverage = Ratio(autoApprovedCount, decidedCount),
            HumanReviewCount = humanReviewCount,
            HumanReviewRate = Ratio(humanReviewCount, decidedCount),
            HumanApprovedCount = humanApprovedCount,
            PendingReviewCount = pendingReviewCount,
            ProcessingFailedCount = processingFailedCount,
            RejectedCount = rejectedCount,
            DispatchPendingCount = dispatchPendingCount,
            DispatchedCount = dispatchedCount,
            DispatchAttemptCount = dispatchAttempts,
            DispatchSuccessCount = dispatchSuccesses,
            DispatchDeadLetterCount = dispatchDeadLetters,
            DispatchSuccessRate = Ratio(dispatchSuccesses, dispatchAttempts),
            StatusBreakdown = statusBreakdown
        };
    }

    public async Task<MetricsQualityResponse> GetQualityAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var docs = await _metricsRepository.GetDocumentsForMetricsAsync(fromUtc, toUtc, targetSchema, cancellationToken);

        var autoApprovedDocs = docs.Where(d => d.AutoApprovedAt.HasValue).ToList();
        int auditedCount = 0;
        int auditPassCount = 0;
        int auditFailCount = 0;

        int exactMatchEvaluated = 0;
        int exactMatchPassed = 0;
        int humanEvaluated = 0;
        int humanExactMatch = 0;

        int evidenceFieldsTotal = 0;
        int evidenceFieldsValid = 0;

        foreach (var doc in docs)
        {
            // 1. Auto-approval sampling audit verdict (latest audit record wins)
            var latestAudit = GetLatestAutoApprovalAudit(doc);
            if (doc.AutoApprovedAt.HasValue && latestAudit != null)
            {
                auditedCount++;
                if (latestAudit.Action == AuditPassAction) auditPassCount++;
                else auditFailCount++;
            }

            // 2. Exact Match Rate: include Human-Approved ground truth AND Audited Auto-Approved docs
            // (Avoids selection bias of ONLY measuring human-reviewed docs per Spec 13.2)
            if (doc.HumanApprovedAt.HasValue && !string.IsNullOrWhiteSpace(doc.DraftJson) && !string.IsNullOrWhiteSpace(doc.FinalJson))
            {
                var docSpec = _schemaRegistry?.GetSpec(doc.TargetSchema, doc.SchemaVersion);
                var cmp = MetricsComparisonHelper.CompareDraftAndFinal(doc.DraftJson, doc.FinalJson, _masterDataService, docSpec);
                if (cmp.IsComparable)
                {
                    exactMatchEvaluated++;
                    humanEvaluated++;
                    if (cmp.IsExactMatch)
                    {
                        exactMatchPassed++;
                        humanExactMatch++;
                    }
                }
            }
            else if (doc.AutoApprovedAt.HasValue && latestAudit != null)
            {
                // Audited auto-approved document has human-verified ground truth verdict
                exactMatchEvaluated++;
                if (latestAudit.Action == AuditPassAction)
                {
                    exactMatchPassed++;
                }
            }

            // 3. Evidence Validity Rate across all validated documents with DraftJson
            if (!string.IsNullOrWhiteSpace(doc.DraftJson) &&
                (!string.IsNullOrWhiteSpace(doc.ValidationErrors) || doc.Events.Any(e => e.EventType == "VALIDATION_COMPLETED")))
            {
                var presentFields = ExtractPresentFieldPathsFromDraft(doc.DraftJson);
                if (presentFields.Count > 0)
                {
                    var issues = ExtractInitialDraftIssues(doc);
                    var failedEvidencePaths = issues
                        .Where(i => EvidenceErrorCodes.Contains(i.ErrorCode))
                        .Select(i => i.FieldPath)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    evidenceFieldsTotal += presentFields.Count;
                    evidenceFieldsValid += presentFields.Count(fp => !failedEvidencePaths.Contains(fp));
                }
            }
        }

        double? precision = Ratio(auditPassCount, auditedCount);
        double? ciLower = null;
        double? ciUpper = null;
        string sampleStatus;
        string precisionNote;

        if (auditedCount == 0)
        {
            sampleStatus = "INSUFFICIENT_SAMPLE";
            precisionNote = "尚未累積任何自動放行抽檢樣本（樣本不足），無法估計 Auto-Approval Precision。";
        }
        else
        {
            var (lo, hi) = MetricsComparisonHelper.ComputeWilsonConfidenceInterval(auditPassCount, auditedCount);
            ciLower = lo;
            ciUpper = hi;

            if (auditedCount < DefaultMinSampleSize)
            {
                sampleStatus = "INSUFFICIENT_SAMPLE";
                precisionNote = $"目前抽檢樣本僅 {auditedCount} 筆（低於建議下限 {DefaultMinSampleSize} 筆，樣本不足），95% Wilson CI 為 [{lo * 100:F1}%, {hi * 100:F1}%]，不可宣稱已達 99.5%。";
            }
            else
            {
                sampleStatus = "SUFFICIENT";
                precisionNote = $"已抽檢 {auditedCount} 筆自動放行文件，95% Wilson CI 為 [{lo * 100:F1}%, {hi * 100:F1}%]。";
            }
        }

        var populationNote = auditedCount > 0
            ? $"Exact Match 綜合計算人工覆核核准（{humanEvaluated} 筆）與抽檢驗證之自動放行文件（{auditedCount} 筆），避免僅統計覆核件造成的選擇偏差。"
            : $"目前僅含人工覆核核准文件（{humanEvaluated} 筆）；建議抽檢自動放行文件以消除選擇偏差（Spec 13.2）。";

        return new MetricsQualityResponse
        {
            From = fromUtc,
            To = toUtc,
            TargetSchema = targetSchema,
            AutoApprovedTotalCount = autoApprovedDocs.Count,
            AutoApprovalSampleAuditedCount = auditedCount,
            AutoApprovalAuditPassCount = auditPassCount,
            AutoApprovalAuditFailCount = auditFailCount,
            AutoApprovalPrecision = precision,
            PrecisionWilsonLower95 = ciLower,
            PrecisionWilsonUpper95 = ciUpper,
            MinimumSampleSizeForConfidence = DefaultMinSampleSize,
            PrecisionSampleStatus = sampleStatus,
            PrecisionNote = precisionNote,
            ExactMatchEvaluatedCount = exactMatchEvaluated,
            ExactMatchCount = exactMatchPassed,
            ExactMatchRate = Ratio(exactMatchPassed, exactMatchEvaluated),
            HumanReviewedEvaluatedCount = humanEvaluated,
            HumanReviewedExactMatchCount = humanExactMatch,
            HumanReviewedExactMatchRate = Ratio(humanExactMatch, humanEvaluated),
            ExactMatchPopulationNote = populationNote,
            EvidenceEvaluatedFieldCount = evidenceFieldsTotal,
            EvidenceValidFieldCount = evidenceFieldsValid,
            EvidenceValidityRate = Ratio(evidenceFieldsValid, evidenceFieldsTotal)
        };
    }

    public async Task<MetricsFieldsResponse> GetFieldAccuracyAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var docs = await _metricsRepository.GetDocumentsForMetricsAsync(fromUtc, toUtc, targetSchema, cancellationToken);

        // Dynamically determine field list from Schema Registry (zero SI hardcoding)
        var orderedFieldNames = new List<string>();
        var knownFieldSet = new HashSet<string>(StringComparer.Ordinal);

        void RegisterField(string fieldName)
        {
            if (!string.IsNullOrWhiteSpace(fieldName) && knownFieldSet.Add(fieldName))
            {
                orderedFieldNames.Add(fieldName);
            }
        }

        if (!string.IsNullOrWhiteSpace(targetSchema))
        {
            var spec = _schemaRegistry?.GetSpec(targetSchema);
            if (spec != null)
            {
                foreach (var k in spec.GetAllRootFieldKeys()) RegisterField(k);
            }
        }
        else if (_schemaRegistry != null)
        {
            var distinctSchemas = docs.Select(d => d.TargetSchema).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinctSchemas.Count == 0)
            {
                foreach (var s in _schemaRegistry.ListSchemas())
                {
                    foreach (var k in s.GetAllRootFieldKeys()) RegisterField(k);
                }
            }
            else
            {
                foreach (var sch in distinctSchemas)
                {
                    var spec = _schemaRegistry.GetSpec(sch);
                    if (spec != null)
                    {
                        foreach (var k in spec.GetAllRootFieldKeys()) RegisterField(k);
                    }
                }
            }
        }

        // Legacy fallback when no schema registry is injected (e.g. unit tests using SI_V1 directly)
        if (orderedFieldNames.Count == 0 &&
            (string.IsNullOrWhiteSpace(targetSchema) || string.Equals(targetSchema, "SI_V1", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var k in MetricsComparisonHelper.SiV1FieldNames) RegisterField(k);
        }

        var evaluatedByField = new Dictionary<string, int>(StringComparer.Ordinal);
        var matchedByField = new Dictionary<string, int>(StringComparer.Ordinal);
        var errorCountsByField = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        void EnsureFieldBuckets(string fieldName)
        {
            RegisterField(fieldName);
            if (!evaluatedByField.ContainsKey(fieldName)) evaluatedByField[fieldName] = 0;
            if (!matchedByField.ContainsKey(fieldName)) matchedByField[fieldName] = 0;
            if (!errorCountsByField.ContainsKey(fieldName)) errorCountsByField[fieldName] = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        foreach (var f in orderedFieldNames.ToList()) EnsureFieldBuckets(f);

        int evaluatedDocs = 0;

        foreach (var doc in docs)
        {
            var docSpec = _schemaRegistry?.GetSpec(doc.TargetSchema, doc.SchemaVersion);
            var docFieldNames = docSpec != null
                ? docSpec.GetAllRootFieldKeys().ToList()
                : (string.Equals(doc.TargetSchema, "SI_V1", StringComparison.OrdinalIgnoreCase)
                    ? MetricsComparisonHelper.SiV1FieldNames.ToList()
                    : orderedFieldNames.ToList());

            foreach (var df in docFieldNames) EnsureFieldBuckets(df);

            // Aggregate initial draft validation error codes per field across all validated docs
            foreach (var issue in ExtractInitialDraftIssues(doc))
            {
                var rootField = MapFieldPathToRootField(issue.FieldPath, knownFieldSet);
                if (rootField != null)
                {
                    EnsureFieldBuckets(rootField);
                    var map = errorCountsByField[rootField];
                    map[issue.ErrorCode] = map.GetValueOrDefault(issue.ErrorCode) + 1;
                }
            }

            // Ground-truth field-level comparison
            if (doc.HumanApprovedAt.HasValue && !string.IsNullOrWhiteSpace(doc.DraftJson) && !string.IsNullOrWhiteSpace(doc.FinalJson))
            {
                var cmp = MetricsComparisonHelper.CompareDraftAndFinal(doc.DraftJson, doc.FinalJson, _masterDataService, docSpec);
                if (cmp.IsComparable)
                {
                    evaluatedDocs++;
                    foreach (var kv in cmp.FieldMatches)
                    {
                        EnsureFieldBuckets(kv.Key);
                        evaluatedByField[kv.Key]++;
                        if (kv.Value) matchedByField[kv.Key]++;
                    }
                }
            }
            else if (doc.AutoApprovedAt.HasValue)
            {
                var latestAudit = GetLatestAutoApprovalAudit(doc);
                if (latestAudit != null)
                {
                    evaluatedDocs++;
                    var failedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (latestAudit.Action == AuditFailAction && !string.IsNullOrWhiteSpace(latestAudit.FieldPath))
                    {
                        foreach (var f in latestAudit.FieldPath.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            failedFields.Add(f);
                        }
                    }

                    foreach (var field in docFieldNames)
                    {
                        EnsureFieldBuckets(field);
                        evaluatedByField[field]++;
                        if (latestAudit.Action == AuditPassAction || !failedFields.Contains(field))
                        {
                            matchedByField[field]++;
                        }
                    }
                }
            }
        }

        var fields = orderedFieldNames.Select(field =>
        {
            var errMap = errorCountsByField[field];
            return new FieldAccuracyMetricDto
            {
                FieldName = field,
                EvaluatedCount = evaluatedByField[field],
                MatchedCount = matchedByField[field],
                AccuracyRate = Ratio(matchedByField[field], evaluatedByField[field]),
                ValidationIssueCount = errMap.Values.Sum(),
                TopErrorCodes = errMap
                    .OrderByDescending(kv => kv.Value)
                    .Take(3)
                    .Select(kv => $"{kv.Key} ({kv.Value})")
                    .ToList()
            };
        }).ToList();

        return new MetricsFieldsResponse
        {
            From = fromUtc,
            To = toUtc,
            TargetSchema = targetSchema,
            EvaluatedDocumentCount = evaluatedDocs,
            Fields = fields
        };
    }

    public async Task<AutoApprovalAuditSampleResponse> GetAutoApprovalAuditSampleAsync(
        double sampleRate = 0.05,
        int limit = 20,
        string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        sampleRate = Math.Clamp(sampleRate, 0.01, 1.0);
        limit = Math.Clamp(limit, 1, 100);

        var docs = await _metricsRepository.GetDocumentsForMetricsAsync(
            fromUtc: null, toUtc: null, targetSchema: targetSchema, cancellationToken: cancellationToken);

        var autoApproved = docs
            .Where(d => d.AutoApprovedAt.HasValue)
            .OrderByDescending(d => d.AutoApprovedAt)
            .ToList();

        int targetSample = autoApproved.Count == 0
            ? 0
            : Math.Max(1, (int)Math.Ceiling(autoApproved.Count * sampleRate));

        var allCandidates = autoApproved.Select(d =>
        {
            var latest = GetLatestAutoApprovalAudit(d);
            return new AutoApprovalAuditCandidateDto
            {
                DocId = d.DocId,
                OriginalFilename = d.OriginalFilename,
                TargetSchema = d.TargetSchema,
                SchemaVersion = d.SchemaVersion,
                Status = d.Status.ToString(),
                ModelName = d.ModelName,
                PromptVersion = d.PromptVersion,
                AutoApprovedAt = d.AutoApprovedAt!.Value,
                IsAudited = latest != null,
                AuditVerdict = latest?.Action == AuditPassAction ? "PASS" : latest?.Action == AuditFailAction ? "FAIL" : null,
                AuditedBy = latest?.Reviewer,
                AuditedAt = latest?.CreatedAt,
                AuditNote = latest?.Note
            };
        }).ToList();

        // Surface unaudited candidates first (deterministic sampling priority), followed by recently audited items
        var ordered = allCandidates
            .OrderBy(c => c.IsAudited ? 1 : 0)
            .ThenByDescending(c => c.AutoApprovedAt)
            .Take(limit)
            .ToList();

        int auditedCount = allCandidates.Count(c => c.IsAudited);

        return new AutoApprovalAuditSampleResponse
        {
            RequestedSampleRate = sampleRate,
            TotalAutoApprovedCount = autoApproved.Count,
            TargetSampleCount = targetSample,
            AuditedCount = auditedCount,
            PendingAuditCount = Math.Max(0, targetSample - auditedCount),
            Candidates = ordered
        };
    }

    public async Task<SubmitAutoApprovalAuditResponse> SubmitAutoApprovalAuditAsync(
        string docId,
        SubmitAutoApprovalAuditRequest request,
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (!doc.AutoApprovedAt.HasValue)
        {
            throw new InvalidOperationException($"Document '{docId}' was not auto-approved and cannot be audited as an auto-approval sample.");
        }

        var now = DateTime.UtcNow;
        var reviewer = string.IsNullOrWhiteSpace(request.Reviewer) ? "auditor_local" : request.Reviewer.Trim();
        var action = request.IsCorrect ? AuditPassAction : AuditFailAction;
        var verdict = request.IsCorrect ? "PASS" : "FAIL";
        var fieldPath = (!request.IsCorrect && request.IncorrectFields != null && request.IncorrectFields.Count > 0)
            ? string.Join(",", request.IncorrectFields.Select(f => f.Trim()).Where(f => !string.IsNullOrEmpty(f)))
            : null;

        doc.ReviewAudits.Add(new ReviewAudit
        {
            DocId = doc.DocId,
            Reviewer = reviewer,
            Action = action,
            FieldPath = fieldPath,
            Note = request.Note?.Trim(),
            CreatedAt = now
        });

        await _documentRepository.AddEventAsync(new DocumentEvent
        {
            DocId = doc.DocId,
            EventType = "AUTO_APPROVAL_AUDITED",
            FromStatus = doc.Status.ToString(),
            ToStatus = doc.Status.ToString(),
            DetailsJson = JsonSerializer.Serialize(new
            {
                verdict,
                reviewer,
                incorrectFields = request.IncorrectFields ?? new List<string>(),
                modelName = doc.ModelName,
                promptVersion = doc.PromptVersion,
                note = request.Note?.Trim()
            }),
            CreatedAt = now
        }, cancellationToken);

        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new SubmitAutoApprovalAuditResponse
        {
            DocId = doc.DocId,
            Verdict = verdict,
            Reviewer = reviewer,
            AuditedAt = now
        };
    }

    private static ReviewAudit? GetLatestAutoApprovalAudit(Document doc)
    {
        return doc.ReviewAudits
            .Where(a => a.Action == AuditPassAction || a.Action == AuditFailAction)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.AuditId)
            .FirstOrDefault();
    }

    private static List<ValidationIssue> ExtractInitialDraftIssues(Document doc)
    {
        // Prefer immutable VALIDATION_COMPLETED event's fieldIssues so post-human-approval clearing doesn't erase draft error metrics
        var valEvent = doc.Events
            .Where(e => e.EventType == "VALIDATION_COMPLETED" && !string.IsNullOrWhiteSpace(e.DetailsJson))
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.EventId)
            .FirstOrDefault();

        if (valEvent?.DetailsJson != null)
        {
            try
            {
                using var parsed = JsonDocument.Parse(valEvent.DetailsJson);
                if (parsed.RootElement.TryGetProperty("fieldIssues", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<ValidationIssue>();
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var fp = item.TryGetProperty("fieldPath", out var fpEl) && fpEl.ValueKind == JsonValueKind.String ? fpEl.GetString() ?? "" : "";
                        var ec = item.TryGetProperty("errorCode", out var ecEl) && ecEl.ValueKind == JsonValueKind.String ? ecEl.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(ec))
                        {
                            list.Add(new ValidationIssue { FieldPath = fp, ErrorCode = ec });
                        }
                    }
                    return list;
                }
            }
            catch
            {
                // Fallback to doc.ValidationErrors below
            }
        }

        return ParseValidationIssues(doc.ValidationErrors);
    }

    private static List<ValidationIssue> ParseValidationIssues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<ValidationIssue>();
        try
        {
            return JsonSerializer.Deserialize<List<ValidationIssue>>(json, JsonOptions) ?? new List<ValidationIssue>();
        }
        catch
        {
            return new List<ValidationIssue>();
        }
    }

    private static List<string> ExtractPresentFieldPathsFromDraft(string draftJson)
    {
        var paths = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(draftJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return paths;

            // Dynamically traverse all scalar fields and repeating child groups (zero SI hardcoding)
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is "schema" or "schemaVersion") continue;
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;

                if (prop.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var sub in item.EnumerateObject())
                            {
                                if (sub.Value.ValueKind == JsonValueKind.Object &&
                                    sub.Value.TryGetProperty("status", out var st) &&
                                    st.ValueKind == JsonValueKind.String &&
                                    st.GetString() == "PRESENT")
                                {
                                    paths.Add($"{prop.Name}.items[{idx}].{sub.Name}");
                                }
                            }
                        }
                        idx++;
                    }
                }
                else if (prop.Value.TryGetProperty("status", out var st) &&
                         st.ValueKind == JsonValueKind.String &&
                         st.GetString() == "PRESENT")
                {
                    paths.Add(prop.Name);
                }
            }
        }
        catch
        {
            // Ignore malformed draft JSON
        }

        return paths;
    }

    private static string? MapFieldPathToRootField(string fieldPath, HashSet<string> knownFields)
    {
        if (string.IsNullOrWhiteSpace(fieldPath)) return null;
        var clean = fieldPath.Trim().TrimStart('$', '.');
        if (string.IsNullOrWhiteSpace(clean)) return null;

        var sepIdx = clean.IndexOfAny(new[] { '.', '[' });
        var root = sepIdx >= 0 ? clean[..sepIdx] : clean;
        if (string.IsNullOrWhiteSpace(root)) return null;

        // Match case-insensitively to preserve canonical casing if already registered
        var existing = knownFields.FirstOrDefault(f => string.Equals(f, root, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;

        // Exclude envelope metadata keys
        if (root is "schema" or "schemaVersion") return null;
        return root;
    }

    private static double? Ratio(int numerator, int denominator)
    {
        return denominator <= 0 ? null : Math.Round((double)numerator / denominator, 4);
    }
}
