using DocExtraction.Application.DTOs;
using DocExtraction.Application.Services;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MetricsController : ControllerBase
{
    private readonly MetricsService _metricsService;

    public MetricsController(MetricsService metricsService)
    {
        _metricsService = metricsService;
    }

    [HttpGet("overview")]
    [ProducesResponseType(typeof(MetricsOverviewResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOverview(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _metricsService.GetOverviewAsync(NormalizeUtc(from), NormalizeUtc(to), targetSchema, cancellationToken);
        return Ok(result);
    }

    [HttpGet("quality")]
    [ProducesResponseType(typeof(MetricsQualityResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetQuality(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _metricsService.GetQualityAsync(NormalizeUtc(from), NormalizeUtc(to), targetSchema, cancellationToken);
        return Ok(result);
    }

    [HttpGet("fields")]
    [ProducesResponseType(typeof(MetricsFieldsResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetFields(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _metricsService.GetFieldAccuracyAsync(NormalizeUtc(from), NormalizeUtc(to), targetSchema, cancellationToken);
        return Ok(result);
    }

    [HttpGet("audit-sample")]
    [ProducesResponseType(typeof(AutoApprovalAuditSampleResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAuditSample(
        [FromQuery] double rate = 0.05,
        [FromQuery] int limit = 20,
        [FromQuery] string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _metricsService.GetAutoApprovalAuditSampleAsync(rate, limit, targetSchema, cancellationToken);
        return Ok(result);
    }

    [HttpPost("audit-sample/{docId}")]
    [ProducesResponseType(typeof(SubmitAutoApprovalAuditResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SubmitAutoApprovalAudit(
        string docId,
        [FromBody] SubmitAutoApprovalAuditRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _metricsService.SubmitAutoApprovalAuditAsync(docId, request, cancellationToken);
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

    private static DateTime? NormalizeUtc(DateTime? dt)
    {
        if (!dt.HasValue) return null;
        return dt.Value.Kind switch
        {
            DateTimeKind.Utc => dt.Value,
            DateTimeKind.Local => dt.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc)
        };
    }
}
