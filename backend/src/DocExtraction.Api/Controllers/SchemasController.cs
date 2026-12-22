using DocExtraction.Application.SchemaSpec;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/schemas")]
public class SchemasController : ControllerBase
{
    private readonly ISchemaRegistry _schemaRegistry;

    public SchemasController(ISchemaRegistry schemaRegistry)
    {
        _schemaRegistry = schemaRegistry;
    }

    [HttpGet]
    public IActionResult ListSchemas([FromQuery] bool includeDisabled = false)
    {
        var schemas = _schemaRegistry.ListSchemas(includeDisabled).Select(s => new
        {
            targetSchema = s.TargetSchema,
            schemaVersion = s.SchemaVersion,
            displayName = s.DisplayName,
            description = s.Description,
            maturity = s.Maturity,
            enabled = s.Enabled,
            modelProfileOverride = s.ModelProfileOverride,
            validatorPlugin = s.ValidatorPlugin,
            projectionPlugin = s.ProjectionPlugin,
            headerTargetTable = s.Header.TargetTable,
            headerFieldCount = s.Header.Fields.Count,
            childGroupCount = s.ChildGroups.Count
        }).ToList();

        return Ok(new
        {
            registryVersion = _schemaRegistry.RegistryVersion,
            schemas,
            loadErrors = _schemaRegistry.GetLoadErrors()
        });
    }

    [HttpGet("{targetSchema}")]
    public IActionResult GetSchema(
        string targetSchema,
        [FromQuery] string? schemaVersion = null,
        [FromQuery] bool includeJsonSchema = false)
    {
        var spec = _schemaRegistry.GetSpec(targetSchema, schemaVersion);
        if (spec == null)
        {
            return NotFound(new { error = $"Schema '{targetSchema}' not found in Schema Registry." });
        }

        if (!includeJsonSchema)
        {
            return Ok(spec);
        }

        return Ok(new
        {
            spec,
            extractionJsonSchema = ExtractionJsonSchemaGenerator.Generate(spec),
            sampleOutputPreview = ExtractionJsonSchemaGenerator.GenerateSampleOutputPreview(spec)
        });
    }
}
