using DocExtraction.Application.DTOs;
using DocExtraction.Application.Services;

namespace DocExtraction.Api.BackgroundServices;

/// <summary>
/// Single serialized V1 Outbox polling BackgroundService (Spec 3.5 & 12.2).
/// Does NOT use multi-worker claim/lease/distributed locks.
/// </summary>
public class OutboxDispatcherBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutputOptions _options;
    private readonly ILogger<OutboxDispatcherBackgroundService> _logger;

    public OutboxDispatcherBackgroundService(
        IServiceScopeFactory scopeFactory,
        OutputOptions options,
        ILogger<OutboxDispatcherBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.IsEnabled || !_options.EnableBackgroundDispatcher)
        {
            _logger.LogInformation(
                "OutboxDispatcherBackgroundService disabled (Mode={Mode}, EnableBackgroundDispatcher={Enabled}).",
                _options.Mode, _options.EnableBackgroundDispatcher);
            return;
        }

        var intervalSeconds = Math.Max(1, _options.PollIntervalSeconds);
        _logger.LogInformation(
            "OutboxDispatcherBackgroundService started (Mode={Mode}, PollInterval={Interval}s, RetryLimit={RetryLimit}).",
            _options.Mode, intervalSeconds, _options.RetryLimit);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcherService>();
                var batch = await dispatcher.ProcessDueMessagesAsync(maxBatchSize: 20, cancellationToken: stoppingToken);
                if (batch.ProcessedCount > 0)
                {
                    _logger.LogInformation(
                        "Outbox batch processed: total={Total}, sent={Sent}, retry={Retry}, deadLetter={DeadLetter}",
                        batch.ProcessedCount, batch.SentCount, batch.RetryScheduledCount, batch.DeadLetterCount);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in OutboxDispatcherBackgroundService polling iteration.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        _logger.LogInformation("OutboxDispatcherBackgroundService stopped.");
    }
}
