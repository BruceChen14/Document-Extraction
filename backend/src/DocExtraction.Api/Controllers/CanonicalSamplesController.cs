using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/canonical-samples")]
public class CanonicalSamplesController : ControllerBase
{
    private readonly ICanonicalSampleRepository _repository;

    public CanonicalSamplesController(ICanonicalSampleRepository repository)
    {
        _repository = repository;
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? targetSchema = null,
        [FromQuery] string? schemaVersion = null,
        CancellationToken cancellationToken = default)
    {
        var samples = await _repository.ListAsync(targetSchema, schemaVersion, cancellationToken);
        return Ok(samples);
    }

    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateCanonicalSampleRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.SampleName) ||
            string.IsNullOrWhiteSpace(request.DerivedText) ||
            string.IsNullOrWhiteSpace(request.ExpectedJson))
        {
            return BadRequest(new { error = "SampleName, DerivedText, and ExpectedJson are required." });
        }

        try
        {
            using var _ = JsonDocument.Parse(request.ExpectedJson);
        }
        catch (JsonException ex)
        {
            return BadRequest(new { error = $"ExpectedJson must be valid JSON: {ex.Message}" });
        }

        var sample = new CanonicalSample
        {
            TargetSchema = request.TargetSchema.Trim().ToUpperInvariant(),
            SchemaVersion = string.IsNullOrWhiteSpace(request.SchemaVersion) ? "1.0" : request.SchemaVersion.Trim(),
            SourceType = string.IsNullOrWhiteSpace(request.SourceType) ? null : request.SourceType.Trim().ToUpperInvariant(),
            SampleName = request.SampleName.Trim(),
            DerivedText = request.DerivedText,
            ExpectedJson = request.ExpectedJson,
            IsActive = request.IsActive,
            DisplayOrder = request.DisplayOrder,
            CreatedAt = DateTime.UtcNow
        };

        await _repository.AddAsync(sample, cancellationToken);
        await _repository.SaveChangesAsync(cancellationToken);

        return StatusCode(StatusCodes.Status201Created, sample);
    }

    [HttpPatch("{id:int}/active")]
    public async Task<IActionResult> SetActive(
        int id,
        [FromBody] UpdateCanonicalSampleActiveRequest request,
        CancellationToken cancellationToken = default)
    {
        var sample = await _repository.GetByIdAsync(id, cancellationToken);
        if (sample == null)
        {
            return NotFound(new { error = $"Canonical sample {id} not found." });
        }

        sample.IsActive = request.IsActive;
        await _repository.SaveChangesAsync(cancellationToken);
        return Ok(sample);
    }
}
