using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class OutboxController : ControllerBase
{
    private readonly IOutboxRepository _outboxRepository;
    private readonly OutboxDispatcherService _dispatcherService;
    private readonly OutputOptions _outputOptions;

    public OutboxController(
        IOutboxRepository outboxRepository,
        OutboxDispatcherService dispatcherService,
        OutputOptions outputOptions)
    {
        _outboxRepository = outboxRepository;
        _dispatcherService = dispatcherService;
        _outputOptions = outputOptions;
    }

    [HttpGet]
    public async Task<IActionResult> ListOutbox(
        [FromQuery] string? docId = null,
        [FromQuery] OutboxStatus? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 100) pageSize = 50;

        var total = await _outboxRepository.CountAsync(docId, status, cancellationToken);
        var items = await _outboxRepository.QueryAsync(docId, status, page, pageSize, cancellationToken);

        return Ok(new
        {
            mode = _outputOptions.Mode,
            exportPath = _outputOptions.Mode.Equals("FILE", StringComparison.OrdinalIgnoreCase)
                ? _outputOptions.ExportPath
                : null,
            retryLimit = _outputOptions.RetryLimit,
            total,
            page,
            pageSize,
            items = items.Select(OutboxDispatcherService.ToDto).ToList()
        });
    }

    [HttpPost("dispatch-now")]
    [ProducesResponseType(typeof(DispatchBatchResultDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> DispatchNow(
        [FromQuery] int maxBatchSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (maxBatchSize < 1 || maxBatchSize > 100) maxBatchSize = 20;
        var summary = await _dispatcherService.ProcessDueMessagesAsync(maxBatchSize, cancellationToken);
        return Ok(summary);
    }

    [HttpPost("{id:long}/retry")]
    [ProducesResponseType(typeof(OutboxMessageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RetryOutboxMessage(long id, CancellationToken cancellationToken = default)
    {
        try
        {
            var updated = await _dispatcherService.RetryMessageAsync(id, cancellationToken);
            return Ok(updated);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }
}
