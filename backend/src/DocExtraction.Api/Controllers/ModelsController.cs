using DocExtraction.Application.DomainCore;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

[ApiController]
[Route("api/models")]
public class ModelsController : ControllerBase
{
    private readonly IModelRegistry _modelRegistry;

    public ModelsController(IModelRegistry modelRegistry)
    {
        _modelRegistry = modelRegistry;
    }

    [HttpGet]
    public IActionResult ListModels(
        [FromQuery] string? taskId = null,
        [FromQuery] string? targetSchema = null,
        [FromQuery] string? status = null)
    {
        var profiles = _modelRegistry.ListProfiles(taskId, targetSchema, status);
        return Ok(new
        {
            registryVersion = _modelRegistry.RegistryVersion,
            profiles
        });
    }

    [HttpGet("{profileId}")]
    [ProducesResponseType(typeof(ModelProfile), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetModel(string profileId)
    {
        var profile = _modelRegistry.GetProfile(profileId);
        if (profile == null)
        {
            return NotFound(new { error = $"Model profile '{profileId}' not found." });
        }
        return Ok(profile);
    }
}
