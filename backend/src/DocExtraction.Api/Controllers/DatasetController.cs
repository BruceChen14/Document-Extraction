using System.Text;
using System.Text.Json;
using DocExtraction.Application.Services;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/dataset")]
public class DatasetController : ControllerBase
{
    private readonly DatasetExportService _exportService;

    public DatasetController(DatasetExportService exportService)
    {
        _exportService = exportService;
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export(
        [FromQuery] string? targetSchema = null,
        [FromQuery] string? templateGroup = null,
        [FromQuery] bool onlyHumanCorrected = false,
        [FromQuery] string format = "jsonl",
        CancellationToken cancellationToken = default)
    {
        var records = await _exportService.ExportSamplesAsync(
            targetSchema,
            templateGroup,
            onlyHumanCorrected,
            cancellationToken);

        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new
            {
                count = records.Count,
                targetSchema,
                templateGroup,
                onlyHumanCorrected,
                items = records
            });
        }

        var sb = new StringBuilder();
        foreach (var rec in records)
        {
            sb.AppendLine(JsonSerializer.Serialize(rec));
        }

        return Content(sb.ToString(), "application/x-ndjson; charset=utf-8");
    }
}
