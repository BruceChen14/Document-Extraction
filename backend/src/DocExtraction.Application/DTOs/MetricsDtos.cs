namespace DocExtraction.Application.DTOs;

public class MetricsOverviewResponse
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? TargetSchema { get; set; }

    public int IngestionCount { get; set; }
    public int ParseAttemptCount { get; set; }
    public int ParseSuccessCount { get; set; }
    public double? ParseSuccessRate { get; set; }

    public int ExtractionAttemptCount { get; set; }
    public int ExtractionSuccessCount { get; set; }
    public double? ExtractionSuccessRate { get; set; }

    /// <summary>
    /// Documents that reached a validation/routing decision (auto-approved or sent to human review).
    /// </summary>
    public int DecidedDocumentCount { get; set; }

    /// <summary>
    /// Counted strictly via historical AutoApprovedAt != null (Spec 13.2), NOT current status.
    /// </summary>
    public int AutoApprovedCount { get; set; }
    public double? AutoApprovalCoverage { get; set; }

    /// <summary>
    /// Documents that entered PENDING_REVIEW (current pending, human-approved, rejected, or REVIEW_REQUIRED event).
    /// </summary>
    public int HumanReviewCount { get; set; }
    public double? HumanReviewRate { get; set; }

    public int HumanApprovedCount { get; set; }
    public int PendingReviewCount { get; set; }
    public int ProcessingFailedCount { get; set; }
    public int RejectedCount { get; set; }
    public int DispatchPendingCount { get; set; }
    public int DispatchedCount { get; set; }

    public int DispatchAttemptCount { get; set; }
    public int DispatchSuccessCount { get; set; }
    public int DispatchDeadLetterCount { get; set; }
    public double? DispatchSuccessRate { get; set; }

    public Dictionary<string, int> StatusBreakdown { get; set; } = new();
}

public class MetricsQualityResponse
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? TargetSchema { get; set; }

    // Auto-Approval Precision + 95% Wilson Confidence Interval (Spec 13.2)
    public int AutoApprovedTotalCount { get; set; }
    public int AutoApprovalSampleAuditedCount { get; set; }
    public int AutoApprovalAuditPassCount { get; set; }
    public int AutoApprovalAuditFailCount { get; set; }
    public double? AutoApprovalPrecision { get; set; }
    public double? PrecisionWilsonLower95 { get; set; }
    public double? PrecisionWilsonUpper95 { get; set; }
    public int MinimumSampleSizeForConfidence { get; set; } = 20;
    public string PrecisionSampleStatus { get; set; } = "INSUFFICIENT_SAMPLE";
    public string PrecisionNote { get; set; } = string.Empty;

    // Exact Match Rate after canonical JSON normalization (Spec 13.2)
    public int ExactMatchEvaluatedCount { get; set; }
    public int ExactMatchCount { get; set; }
    public double? ExactMatchRate { get; set; }
    public int HumanReviewedEvaluatedCount { get; set; }
    public int HumanReviewedExactMatchCount { get; set; }
    public double? HumanReviewedExactMatchRate { get; set; }
    public string ExactMatchPopulationNote { get; set; } = string.Empty;

    // Evidence Validity Rate (Spec 13.1)
    public int EvidenceEvaluatedFieldCount { get; set; }
    public int EvidenceValidFieldCount { get; set; }
    public double? EvidenceValidityRate { get; set; }
}

public class FieldAccuracyMetricDto
{
    public string FieldName { get; set; } = string.Empty;
    public int EvaluatedCount { get; set; }
    public int MatchedCount { get; set; }
    public double? AccuracyRate { get; set; }
    public int ValidationIssueCount { get; set; }
    public List<string> TopErrorCodes { get; set; } = new();
}

public class MetricsFieldsResponse
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? TargetSchema { get; set; }
    public int EvaluatedDocumentCount { get; set; }
    public List<FieldAccuracyMetricDto> Fields { get; set; } = new();
}

public class AutoApprovalAuditCandidateDto
{
    public string DocId { get; set; } = string.Empty;
    public string? OriginalFilename { get; set; }
    public string TargetSchema { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ModelName { get; set; }
    public string? PromptVersion { get; set; }
    public DateTime AutoApprovedAt { get; set; }
    public bool IsAudited { get; set; }
    public string? AuditVerdict { get; set; }
    public string? AuditedBy { get; set; }
    public DateTime? AuditedAt { get; set; }
    public string? AuditNote { get; set; }
}

public class AutoApprovalAuditSampleResponse
{
    public double RequestedSampleRate { get; set; }
    public int TotalAutoApprovedCount { get; set; }
    public int TargetSampleCount { get; set; }
    public int AuditedCount { get; set; }
    public int PendingAuditCount { get; set; }
    public List<AutoApprovalAuditCandidateDto> Candidates { get; set; } = new();
}

public class SubmitAutoApprovalAuditRequest
{
    public bool IsCorrect { get; set; }
    public string? Reviewer { get; set; }
    public List<string>? IncorrectFields { get; set; }
    public string? Note { get; set; }
}

public class SubmitAutoApprovalAuditResponse
{
    public string DocId { get; set; } = string.Empty;
    public string Verdict { get; set; } = string.Empty;
    public string Reviewer { get; set; } = string.Empty;
    public DateTime AuditedAt { get; set; }
}
