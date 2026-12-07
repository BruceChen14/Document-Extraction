using DocExtraction.Application.DomainCore;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

public sealed class ExecuteTaskRequest
{
    public string? DocId { get; set; }
    public string? TargetSchema { get; set; }
    public string? SchemaVersion { get; set; }
    public string? ModelProfileOverride { get; set; }
    public bool DryRun { get; set; } = false;
    public Dictionary<string, object?>? Parameters { get; set; }
}

[ApiController]
[Route("api/tasks")]
public class TasksController : ControllerBase
{
    private readonly ITaskRegistry _taskRegistry;
    private readonly ITaskRuntime _taskRuntime;
    private readonly ITaskExecutionRepository _executionRepository;

    public TasksController(
        ITaskRegistry taskRegistry,
        ITaskRuntime taskRuntime,
        ITaskExecutionRepository executionRepository)
    {
        _taskRegistry = taskRegistry;
        _taskRuntime = taskRuntime;
        _executionRepository = executionRepository;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<TaskDefinition>), StatusCodes.Status200OK)]
    public IActionResult ListTasks()
    {
        return Ok(_taskRegistry.ListTasks());
    }

    [HttpGet("executions")]
    public async Task<IActionResult> ListExecutions(
        [FromQuery] string? docId = null,
        [FromQuery] string? taskId = null,
        [FromQuery] bool? isDryRun = null,
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var executions = await _executionRepository.QueryAsync(docId, taskId, isDryRun, limit, cancellationToken);
        return Ok(executions);
    }

    [HttpGet("{taskId}")]
    [ProducesResponseType(typeof(TaskDefinition), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetTask(string taskId)
    {
        var task = _taskRegistry.GetTask(taskId);
        if (task == null)
        {
            return NotFound(new { error = $"Task '{taskId}' not found." });
        }
        return Ok(task);
    }

    [HttpPost("{taskId}/execute")]
    [ProducesResponseType(typeof(TaskExecutionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ExecuteTask(
        string taskId,
        [FromBody] ExecuteTaskRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return BadRequest(new { error = "Request body is required." });
        }

        try
        {
            var correlationId = HttpContext?.Items["CorrelationId"]?.ToString() ?? HttpContext?.TraceIdentifier;
            var context = new TaskExecutionContext
            {
                ExecutionId = string.Empty,
                TaskId = taskId,
                CorrelationId = correlationId,
                DocId = request.DocId,
                TargetSchema = request.TargetSchema,
                SchemaVersion = request.SchemaVersion,
                ModelProfileOverride = request.ModelProfileOverride,
                DryRun = request.DryRun,
                Parameters = request.Parameters ?? new Dictionary<string, object?>()
            };

            var result = await _taskRuntime.DispatchAsync(context, cancellationToken);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidStateTransitionException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }
}
