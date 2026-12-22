namespace DocExtraction.Application.DTOs;

public class OutputOptions
{
    /// <summary>
    /// FILE (default for V1), HTTP, DATABASE, or DISABLED.
    /// </summary>
    public string Mode { get; set; } = "FILE";

    /// <summary>
    /// When true, also projects approved documents into schema-specific target DB tables via DatabaseTableOutputAdapter.
    /// </summary>
    public bool EnableDatabaseProjection { get; set; } = false;

    /// <summary>
    /// Directory where FileOutputAdapter writes exported Final JSON payloads.
    /// </summary>
    public string ExportPath { get; set; } = "./data/exports";

    /// <summary>
    /// Maximum failed dispatch attempts before marking message DEAD_LETTER.
    /// </summary>
    public int RetryLimit { get; set; } = 5;

    /// <summary>
    /// Polling interval for the single serialized V1 background dispatcher.
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 3;

    /// <summary>
    /// Retry backoff schedule in seconds (Spec 12.2 default: 10s, 30s, 2m, 10m, 30m).
    /// </summary>
    public int[] BackoffSeconds { get; set; } = new[] { 10, 30, 120, 600, 1800 };

    /// <summary>
    /// Enables/disables the background polling hosted service.
    /// </summary>
    public bool EnableBackgroundDispatcher { get; set; } = true;

    /// <summary>
    /// Optional downstream HTTP endpoint when Mode == "HTTP".
    /// </summary>
    public string? HttpEndpointUrl { get; set; }

    /// <summary>
    /// Optional timeout for HTTP output adapter calls.
    /// </summary>
    public int HttpTimeoutSeconds { get; set; } = 30;

    public bool IsEnabled => !string.Equals(Mode, "DISABLED", StringComparison.OrdinalIgnoreCase);

    public int GetBackoffSeconds(int retryCount)
    {
        if (BackoffSeconds == null || BackoffSeconds.Length == 0)
        {
            return 10;
        }

        var index = Math.Clamp(retryCount - 1, 0, BackoffSeconds.Length - 1);
        return Math.Max(1, BackoffSeconds[index]);
    }
}

public class OutboxMessageDto
{
    public long Id { get; set; }
    public string DocId { get; set; } = null!;
    public string DispatchKey { get; set; } = null!;
    public string Status { get; set; } = null!;
    public int RetryCount { get; set; }
    public DateTime NextRetryAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
}

public class DispatchItemResultDto
{
    public long OutboxId { get; set; }
    public string DocId { get; set; } = null!;
    public string DispatchKey { get; set; } = null!;
    public string OutboxStatus { get; set; } = null!;
    public string? Destination { get; set; }
    public string? Error { get; set; }
}

public class DispatchBatchResultDto
{
    public int ProcessedCount { get; set; }
    public int SentCount { get; set; }
    public int RetryScheduledCount { get; set; }
    public int DeadLetterCount { get; set; }
    public List<DispatchItemResultDto> Results { get; set; } = new();
}
