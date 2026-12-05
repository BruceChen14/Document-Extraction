using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Services;

/// <summary>
/// Single serialized V1 Outbox dispatcher service (Spec 3.5 & 12.2).
/// Strictly avoids multi-worker leases/claims and NEVER invokes external adapters inside a SQLite transaction.
/// </summary>
public class OutboxDispatcherService
{
    private readonly IOutboxRepository _outboxRepository;
    private readonly IDocumentRepository _documentRepository;
    private readonly IDocumentOutputAdapter _outputAdapter;
    private readonly OutputOptions _options;
    private readonly Func<DateTime> _utcNowProvider;

    public OutboxDispatcherService(
        IOutboxRepository outboxRepository,
        IDocumentRepository documentRepository,
        IDocumentOutputAdapter outputAdapter,
        OutputOptions options,
        Func<DateTime>? utcNowProvider = null)
    {
        _outboxRepository = outboxRepository;
        _documentRepository = documentRepository;
        _outputAdapter = outputAdapter;
        _options = options;
        _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public async Task<DispatchBatchResultDto> ProcessDueMessagesAsync(
        int maxBatchSize = 20,
        CancellationToken cancellationToken = default)
    {
        var summary = new DispatchBatchResultDto();
        if (!_options.IsEnabled)
        {
            return summary;
        }

        var now = _utcNowProvider();
        var dueMessages = await _outboxRepository.GetDueMessagesAsync(now, maxBatchSize, cancellationToken);
        if (dueMessages.Count == 0)
        {
            return summary;
        }

        foreach (var message in dueMessages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 1. Invoke Output Adapter OUTSIDE any database transaction (Spec Rule 9 & 12.1)
            OutputResult outputResult;
            try
            {
                outputResult = await _outputAdapter.SendAsync(
                    message.DispatchKey,
                    message.PayloadJson,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                outputResult = OutputResult.Fail("OUTPUT_FAILED", ex.Message);
            }

            // 2. Persist state change in a short atomic SQLite SaveChanges call
            var attemptTime = _utcNowProvider();
            var doc = await _documentRepository.GetByIdAsync(message.DocId, includeDetails: false, cancellationToken);

            if (outputResult.Success)
            {
                message.Status = OutboxStatus.SENT;
                message.SentAt = attemptTime;
                message.LastError = null;

                var details = JsonSerializer.Serialize(new
                {
                    outboxId = message.Id,
                    dispatchKey = message.DispatchKey,
                    adapter = _outputAdapter.AdapterName,
                    destination = outputResult.Destination,
                    httpStatusCode = outputResult.HttpStatusCode
                });

                if (doc != null)
                {
                    doc.ProcessingError = null;
                    doc.ErrorStage = null;

                    if (doc.Status == DocumentStatus.DISPATCH_PENDING)
                    {
                        var dispatchedEvent = doc.TransitionTo(
                            DocumentStatus.DISPATCHED,
                            "DISPATCH_SUCCEEDED",
                            details);
                        await _documentRepository.AddEventAsync(dispatchedEvent, cancellationToken);
                    }
                    else
                    {
                        await _documentRepository.AddEventAsync(new DocumentEvent
                        {
                            DocId = doc.DocId,
                            EventType = "DISPATCH_SUCCEEDED",
                            FromStatus = doc.Status.ToString(),
                            ToStatus = doc.Status.ToString(),
                            DetailsJson = details,
                            CreatedAt = attemptTime
                        }, cancellationToken);
                    }
                }

                await _outboxRepository.SaveChangesAsync(cancellationToken);

                summary.SentCount++;
                summary.Results.Add(new DispatchItemResultDto
                {
                    OutboxId = message.Id,
                    DocId = message.DocId,
                    DispatchKey = message.DispatchKey,
                    OutboxStatus = message.Status.ToString(),
                    Destination = outputResult.Destination
                });
            }
            else
            {
                message.RetryCount += 1;
                var errorCode = string.IsNullOrWhiteSpace(outputResult.ErrorCode) ? "OUTPUT_FAILED" : outputResult.ErrorCode;
                var formattedError = Truncate($"[{errorCode}] {outputResult.ErrorMessage ?? "Unknown output error"}", 2000);
                message.LastError = formattedError;

                var retryLimit = Math.Max(1, _options.RetryLimit);
                var isDeadLetter = message.RetryCount >= retryLimit;

                if (isDeadLetter)
                {
                    message.Status = OutboxStatus.DEAD_LETTER;
                    summary.DeadLetterCount++;
                }
                else
                {
                    message.Status = OutboxStatus.RETRY_WAIT;
                    var delaySec = _options.GetBackoffSeconds(message.RetryCount);
                    message.NextRetryAt = attemptTime.AddSeconds(delaySec);
                    summary.RetryScheduledCount++;
                }

                var failDetails = JsonSerializer.Serialize(new
                {
                    outboxId = message.Id,
                    dispatchKey = message.DispatchKey,
                    adapter = _outputAdapter.AdapterName,
                    errorCode,
                    error = outputResult.ErrorMessage,
                    httpStatusCode = outputResult.HttpStatusCode,
                    retryCount = message.RetryCount,
                    retryLimit,
                    nextRetryAt = isDeadLetter ? (DateTime?)null : message.NextRetryAt
                });

                if (doc != null)
                {
                    doc.ProcessingError = formattedError;
                    doc.ErrorStage = "OUTPUT";
                    doc.UpdatedAt = attemptTime;

                    await _documentRepository.AddEventAsync(new DocumentEvent
                    {
                        DocId = doc.DocId,
                        EventType = isDeadLetter ? "DISPATCH_DEAD_LETTER" : "DISPATCH_FAILED",
                        FromStatus = doc.Status.ToString(),
                        ToStatus = doc.Status.ToString(),
                        DetailsJson = failDetails,
                        CreatedAt = attemptTime
                    }, cancellationToken);
                }

                await _outboxRepository.SaveChangesAsync(cancellationToken);

                summary.Results.Add(new DispatchItemResultDto
                {
                    OutboxId = message.Id,
                    DocId = message.DocId,
                    DispatchKey = message.DispatchKey,
                    OutboxStatus = message.Status.ToString(),
                    Error = formattedError
                });
            }

            summary.ProcessedCount++;
        }

        return summary;
    }

    public async Task<OutboxMessageDto> RetryMessageAsync(long outboxId, CancellationToken cancellationToken = default)
    {
        var message = await _outboxRepository.GetByIdAsync(outboxId, cancellationToken);
        if (message == null)
        {
            throw new KeyNotFoundException($"Outbox message '{outboxId}' not found.");
        }

        if (message.Status != OutboxStatus.DEAD_LETTER && message.Status != OutboxStatus.RETRY_WAIT)
        {
            throw new InvalidOperationException(
                $"Outbox message '{outboxId}' is in status '{message.Status}'. Only DEAD_LETTER or RETRY_WAIT messages can be retried.");
        }

        var now = _utcNowProvider();
        message.Status = OutboxStatus.PENDING;
        message.RetryCount = 0;
        message.NextRetryAt = now;
        message.LastError = null;

        var doc = await _documentRepository.GetByIdAsync(message.DocId, includeDetails: false, cancellationToken);
        if (doc != null)
        {
            doc.ProcessingError = null;
            doc.ErrorStage = null;
            doc.UpdatedAt = now;

            if (doc.Status == DocumentStatus.PROCESSING_FAILED)
            {
                var ev = doc.TransitionTo(
                    DocumentStatus.DISPATCH_PENDING,
                    "DISPATCH_RETRY_REQUESTED",
                    JsonSerializer.Serialize(new { outboxId = message.Id, dispatchKey = message.DispatchKey }));
                await _documentRepository.AddEventAsync(ev, cancellationToken);
            }
            else
            {
                await _documentRepository.AddEventAsync(new DocumentEvent
                {
                    DocId = doc.DocId,
                    EventType = "DISPATCH_RETRY_REQUESTED",
                    FromStatus = doc.Status.ToString(),
                    ToStatus = doc.Status.ToString(),
                    DetailsJson = JsonSerializer.Serialize(new { outboxId = message.Id, dispatchKey = message.DispatchKey }),
                    CreatedAt = now
                }, cancellationToken);
            }
        }

        await _outboxRepository.SaveChangesAsync(cancellationToken);

        return ToDto(message);
    }

    public static OutboxMessageDto ToDto(OutboxMessage message) => new()
    {
        Id = message.Id,
        DocId = message.DocId,
        DispatchKey = message.DispatchKey,
        Status = message.Status.ToString(),
        RetryCount = message.RetryCount,
        NextRetryAt = message.NextRetryAt,
        LastError = message.LastError,
        CreatedAt = message.CreatedAt,
        SentAt = message.SentAt
    };

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
