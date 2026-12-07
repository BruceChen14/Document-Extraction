using System.Diagnostics;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.DomainCore;

public sealed class TaskRuntime : ITaskRuntime
{
    private readonly ITaskRegistry _taskRegistry;
    private readonly Dictionary<string, IDomainTaskHandler> _handlers;
    private readonly ITaskExecutionRepository _executionRepository;

    public TaskRuntime(
        ITaskRegistry taskRegistry,
        IEnumerable<IDomainTaskHandler> handlers,
        ITaskExecutionRepository executionRepository)
    {
        _taskRegistry = taskRegistry;
        _handlers = handlers.ToDictionary(h => h.TaskId, StringComparer.OrdinalIgnoreCase);
        _executionRepository = executionRepository;
    }

    public async Task<TaskExecutionResult> DispatchAsync(
        TaskExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(context.TaskId))
        {
            throw new ArgumentException("TaskId is required.", nameof(context));
        }

        var taskDef = _taskRegistry.GetTask(context.TaskId);
        if (taskDef == null)
        {
            throw new KeyNotFoundException($"Task '{context.TaskId}' is not registered in Task Registry.");
        }

        if (!taskDef.Enabled)
        {
            throw new InvalidOperationException($"Task '{context.TaskId}' is currently disabled.");
        }

        if (!_handlers.TryGetValue(taskDef.TaskId, out var handler))
        {
            throw new InvalidOperationException($"No runtime handler is registered for task '{taskDef.TaskId}'.");
        }

        var executionId = string.IsNullOrWhiteSpace(context.ExecutionId)
            ? $"EXE-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..32]
            : context.ExecutionId;

        var normalizedContext = context with
        {
            ExecutionId = executionId,
            TaskId = taskDef.TaskId
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await handler.ExecuteAsync(normalizedContext, cancellationToken);
            sw.Stop();

            var finalResult = result with
            {
                ExecutionId = executionId,
                TaskId = taskDef.TaskId,
                IsDryRun = normalizedContext.DryRun,
                DurationMs = result.DurationMs > 0 ? result.DurationMs : sw.ElapsedMilliseconds
            };

            await RecordExecutionAsync(normalizedContext, finalResult, cancellationToken);
            return finalResult;
        }
        catch (Exception ex)
        {
            sw.Stop();

            var failedRecord = new TaskExecution
            {
                ExecutionId = executionId,
                TaskId = taskDef.TaskId,
                DocId = normalizedContext.DocId,
                TargetSchema = normalizedContext.TargetSchema,
                ModelProfileId = normalizedContext.ModelProfileOverride,
                IsDryRun = normalizedContext.DryRun,
                Status = "FAILED",
                DurationMs = sw.ElapsedMilliseconds,
                ErrorCode = ex.GetType().Name,
                CreatedAt = DateTime.UtcNow
            };

            await TryPersistExecutionAsync(failedRecord, cancellationToken);
            throw;
        }
    }

    private async Task RecordExecutionAsync(
        TaskExecutionContext context,
        TaskExecutionResult result,
        CancellationToken cancellationToken)
    {
        var record = new TaskExecution
        {
            ExecutionId = result.ExecutionId,
            TaskId = result.TaskId,
            DocId = context.DocId,
            TargetSchema = result.TargetSchema ?? context.TargetSchema,
            ModelProfileId = result.ModelProfileId ?? context.ModelProfileOverride,
            ModelName = result.ResolvedModelName,
            InferenceMode = result.InferenceMode,
            IsDryRun = context.DryRun,
            Status = result.Success ? "SUCCEEDED" : "FAILED",
            DurationMs = result.DurationMs,
            PromptTokens = result.PromptTokens,
            CompletionTokens = result.CompletionTokens,
            ErrorCode = result.ErrorCode,
            CreatedAt = DateTime.UtcNow
        };

        await TryPersistExecutionAsync(record, cancellationToken);
    }

    private async Task TryPersistExecutionAsync(TaskExecution record, CancellationToken cancellationToken)
    {
        try
        {
            await _executionRepository.AddAsync(record, cancellationToken);
            await _executionRepository.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Execution logging must never fail the primary domain task result
        }
    }
}
