using DocExtraction.Application.Interfaces;
using Microsoft.Extensions.Configuration;

namespace DocExtraction.Infrastructure.Config;

public class FileExtractionConfigProvider : IExtractionConfigProvider
{
    private readonly string _configRoot;

    public FileExtractionConfigProvider(IConfiguration configuration)
    {
        _configRoot = ConfigPathResolver.ResolveConfigRoot(configuration["Config:RootPath"]);
    }

    public string LoadSchemaJson(string targetSchema, string schemaVersion)
    {
        var fileName = $"{targetSchema.Trim().ToLowerInvariant()}.schema.json";
        var path = Path.Combine(_configRoot, "schemas", fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Schema definition file not found at '{path}'.");
        }
        return File.ReadAllText(path);
    }

    public string LoadSystemPrompt(string targetSchema, string promptVersion)
    {
        // Prefer versioned prompt file if present, otherwise default schema system prompt
        var versioned = Path.Combine(_configRoot, "prompts", $"{promptVersion.Trim().ToLowerInvariant()}.system.md");
        if (File.Exists(versioned))
        {
            return File.ReadAllText(versioned);
        }

        var defaultPath = Path.Combine(_configRoot, "prompts", $"{targetSchema.Trim().ToLowerInvariant()}.system.md");
        if (!File.Exists(defaultPath))
        {
            throw new FileNotFoundException($"System prompt file not found at '{defaultPath}'.");
        }
        return File.ReadAllText(defaultPath);
    }

    public string? LoadValidationRulesJson(string targetSchema)
    {
        var fileName = $"{targetSchema.Trim().ToLowerInvariant()}.rules.json";
        var path = Path.Combine(_configRoot, "schemas", fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public string? ResolveCanonicalSamplesSeedPath(string targetSchema)
    {
        var fileName = $"{targetSchema.Trim().ToLowerInvariant()}.samples.json";
        var path = Path.Combine(_configRoot, "canonical_samples", fileName);
        return File.Exists(path) ? path : null;
    }

    public string? ResolveMasterDataPath(string fileName)
    {
        var path = Path.Combine(_configRoot, "master_data", fileName);
        return File.Exists(path) ? path : null;
    }
}
