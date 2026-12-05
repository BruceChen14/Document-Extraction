using DocExtraction.Application.DTOs;
using DocExtraction.Application.Services;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ReviewsController : ControllerBase
{
    private readonly DocumentReviewService _reviewService;

    public ReviewsController(DocumentReviewService reviewService)
    {
        _reviewService = reviewService;
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<ReviewQueueItemDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetQueue(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var queue = await _reviewService.GetReviewQueueAsync(page, pageSize, cancellationToken);
        return Ok(queue);
    }

    [HttpGet("{docId}")]
    [ProducesResponseType(typeof(ReviewDetailResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDetail(string docId, CancellationToken cancellationToken = default)
    {
        try
        {
            var detail = await _reviewService.GetReviewDetailAsync(docId, cancellationToken);
            return Ok(detail);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpPut("{docId}/draft")]
    [ProducesResponseType(typeof(SaveReviewDraftResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SaveDraft(
        string docId,
        [FromBody] SaveReviewDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _reviewService.SaveDraftAsync(docId, request, cancellationToken);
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
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{docId}/approve")]
    [ProducesResponseType(typeof(ApproveReviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApproveReviewResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Approve(
        string docId,
        [FromBody] ApproveReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _reviewService.ApproveAsync(docId, request, cancellationToken);
            if (!result.Approved)
            {
                return UnprocessableEntity(result);
            }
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
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{docId}/reject")]
    [ProducesResponseType(typeof(RejectReviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Reject(
        string docId,
        [FromBody] RejectReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _reviewService.RejectAsync(docId, request, cancellationToken);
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
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
