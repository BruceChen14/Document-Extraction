using DocExtraction.Application.DTOs;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

public sealed class DryRunExtractionRequest
{
    public string? ModelProfileOverride { get; set; }
}

[ApiController]
[Route("api/extraction-results")]
public sealed class ExtractionResultsController : ControllerBase
{
    private readonly ExtractionResultViewService _viewService;

    public ExtractionResultsController(ExtractionResultViewService viewService)
    {
        _viewService = viewService;
    }

    [HttpGet]
    [ProducesResponseType(typeof(ExtractionResultListResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListResults(
        [FromQuery] string? targetSchema = null,
        [FromQuery] DocumentStatus? status = null,
        [FromQuery] string? modelProfileId = null,
        [FromQuery] string? templateGroup = null,
        [FromQuery] string? ingestionSource = null,
        [FromQuery] string? requiredModels = null,
        [FromQuery] string? goodsMode = null,
        [FromQuery] string? sourceTag = null,
        [FromQuery] string? search = null,
        [FromQuery] bool onlyWithResults = false,
        [FromQuery] bool onlyMultiModel = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 30,
        CancellationToken cancellationToken = default)
    {
        var response = await _viewService.ListResultsAsync(
            targetSchema,
            status,
            modelProfileId,
            search,
            onlyWithResults,
            onlyMultiModel,
            page,
            pageSize,
            cancellationToken,
            templateGroup,
            ingestionSource,
            requiredModels,
            goodsMode,
            sourceTag);
        return Ok(response);
    }

    [HttpGet("{docId}")]
    [ProducesResponseType(typeof(TableDrivenExtractionResultResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetResultDetail(
        string docId,
        [FromQuery] bool includeRepresentation = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var detail = await _viewService.GetResultDetailAsync(docId, includeRepresentation, cancellationToken);
            return Ok(detail);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpPost("{docId}/dry-run")]
    [ProducesResponseType(typeof(DryRunTableExtractionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DryRunModelExtraction(
        string docId,
        [FromBody] DryRunExtractionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var correlationId = HttpContext?.Items["CorrelationId"]?.ToString() ?? HttpContext?.TraceIdentifier;
            var result = await _viewService.ExecuteDryRunTableViewAsync(
                docId,
                request?.ModelProfileOverride,
                correlationId,
                cancellationToken);
            return Ok(result);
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
