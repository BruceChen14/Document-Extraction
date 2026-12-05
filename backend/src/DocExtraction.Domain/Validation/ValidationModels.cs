using System.Text.Json.Serialization;

namespace DocExtraction.Domain.Validation;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ValidationSeverity
{
    BLOCKING_ERROR,
    WARNING,
    INFO
}

public class ValidationIssue
{
    public string ErrorCode { get; set; } = "";
    public ValidationSeverity Severity { get; set; }
    public string FieldPath { get; set; } = "$";
    public string Message { get; set; } = "";
    public string? RawValue { get; set; }
}

public class ValidationResult
{
    public string ValidatorVersion { get; set; } = "1.0";
    public List<ValidationIssue> Issues { get; set; } = new();
    public string? NormalizedFinalJson { get; set; }

    public int BlockingErrorCount => Issues.Count(i => i.Severity == ValidationSeverity.BLOCKING_ERROR);
    public int WarningCount => Issues.Count(i => i.Severity == ValidationSeverity.WARNING);

    /// <summary>
    /// Auto-approval requires ZERO blocking errors and ZERO warnings (Spec 7.1 & 7.8).
    /// </summary>
    public bool IsAutoApprovable => BlockingErrorCount == 0 && WarningCount == 0 && !string.IsNullOrWhiteSpace(NormalizedFinalJson);

    /// <summary>
    /// Human approval requires ZERO blocking errors, and all remaining warnings must be explicitly acknowledged (Spec 9.5).
    /// </summary>
    public bool CanHumanApprove(IEnumerable<string>? acknowledgedWarningCodes = null)
    {
        if (BlockingErrorCount > 0 || string.IsNullOrWhiteSpace(NormalizedFinalJson))
        {
            return false;
        }

        var ackSet = new HashSet<string>(acknowledgedWarningCodes ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        return Issues
            .Where(i => i.Severity == ValidationSeverity.WARNING)
            .All(w => ackSet.Contains(w.ErrorCode));
    }
}
