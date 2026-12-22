using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using Microsoft.Extensions.Configuration;

namespace DocExtraction.Infrastructure.Config;

public class FileExtractionConfigProvider : IExtractionConfigProvider
{
    private readonly string _configRoot;
    private readonly ISchemaRegistry? _schemaRegistry;

    public FileExtractionConfigProvider(IConfiguration configuration, ISchemaRegistry? schemaRegistry = null)
    {
        _configRoot = ConfigPathResolver.ResolveConfigRoot(configuration["Config:RootPath"]);
        _schemaRegistry = schemaRegistry;
    }

    public string LoadSchemaJson(string targetSchema, string schemaVersion)
    {
        // 1. Prefer isolated schema pack in Schema Registry (explicit extraction.schema.json or auto-generated from spec.json)
        if (_schemaRegistry != null)
        {
            var packDir = _schemaRegistry.ResolvePackDirectory(targetSchema);
            if (!string.IsNullOrWhiteSpace(packDir))
            {
                var explicitSchemaPath = Path.Combine(packDir, "extraction.schema.json");
                if (File.Exists(explicitSchemaPath))
                {
                    return File.ReadAllText(explicitSchemaPath);
                }
            }

            var spec = _schemaRegistry.GetSpec(targetSchema, schemaVersion)
                ?? _schemaRegistry.GetSpec(targetSchema);
            if (spec != null)
            {
                return ExtractionJsonSchemaGenerator.Generate(spec);
            }
        }

        // 2. Fallback to V1 legacy flat schema file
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
        var packDir = _schemaRegistry?.ResolvePackDirectory(targetSchema);

        // 1. Prefer versioned prompt inside isolated pack directory
        if (!string.IsNullOrWhiteSpace(packDir))
        {
            if (!string.IsNullOrWhiteSpace(promptVersion))
            {
                var packVersioned = Path.Combine(packDir, $"{promptVersion.Trim().ToLowerInvariant()}.system.md");
                if (File.Exists(packVersioned))
                {
                    return File.ReadAllText(packVersioned);
                }
            }

            var packDefault = Path.Combine(packDir, "system.md");
            if (File.Exists(packDefault))
            {
                return File.ReadAllText(packDefault);
            }
        }

        // 2. Fallback to V1 prompts/ directory
        if (!string.IsNullOrWhiteSpace(promptVersion))
        {
            var versioned = Path.Combine(_configRoot, "prompts", $"{promptVersion.Trim().ToLowerInvariant()}.system.md");
            if (File.Exists(versioned))
            {
                return File.ReadAllText(versioned);
            }
        }

        var defaultPath = Path.Combine(_configRoot, "prompts", $"{targetSchema.Trim().ToLowerInvariant()}.system.md");
        if (File.Exists(defaultPath))
        {
            return File.ReadAllText(defaultPath);
        }

        // 3. Auto-generate a concise spec-driven system prompt when a brand-new spec.json pack has no custom system.md
        var spec = _schemaRegistry?.GetSpec(targetSchema);
        if (spec != null)
        {
            return BuildDefaultSystemPromptFromSpec(spec);
        }

        throw new FileNotFoundException($"System prompt file not found at '{defaultPath}'.");
    }

    public string? LoadValidationRulesJson(string targetSchema)
    {
        var packDir = _schemaRegistry?.ResolvePackDirectory(targetSchema);
        if (!string.IsNullOrWhiteSpace(packDir))
        {
            var packRules = Path.Combine(packDir, "rules.json");
            if (File.Exists(packRules))
            {
                return File.ReadAllText(packRules);
            }
        }

        var fileName = $"{targetSchema.Trim().ToLowerInvariant()}.rules.json";
        var path = Path.Combine(_configRoot, "schemas", fileName);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public string? ResolveCanonicalSamplesSeedPath(string targetSchema)
    {
        var packDir = _schemaRegistry?.ResolvePackDirectory(targetSchema);
        if (!string.IsNullOrWhiteSpace(packDir))
        {
            var packSamples = Path.Combine(packDir, "samples.json");
            if (File.Exists(packSamples))
            {
                return packSamples;
            }
        }

        var fileName = $"{targetSchema.Trim().ToLowerInvariant()}.samples.json";
        var path = Path.Combine(_configRoot, "canonical_samples", fileName);
        return File.Exists(path) ? path : null;
    }

    public string? ResolveMasterDataPath(string fileName)
    {
        var path = Path.Combine(_configRoot, "master_data", fileName);
        return File.Exists(path) ? path : null;
    }

    private static string BuildDefaultSystemPromptFromSpec(DocumentSchemaSpec spec)
    {
        var headerFields = string.Join("\n", spec.Header.Fields.Select(f =>
            $"- {f.Key} ({f.Label}, {(f.Required ? "REQUIRED" : "optional")}): {f.Description ?? f.Label}"));

        var childSections = string.Join("\n", spec.ChildGroups.Select(g =>
        {
            var cols = string.Join(", ", g.Fields.Select(f => $"{f.Key} ({f.Label})"));
            return $"- {g.Key} ({g.Label}, {(g.Required ? "REQUIRED" : "optional")}): repeating items with fields [{cols}]";
        }));

        return $$"""
            You are an evidence-based shipping & logistics document extraction engine for schema "{{spec.TargetSchema}}" v{{spec.SchemaVersion}} ({{spec.DisplayName}}).
            Extract ONLY information explicitly present in <TARGET_DOCUMENT>. Never guess, hallucinate, or normalize units/codes.

            Header fields:
            {{headerFields}}

            {{(string.IsNullOrWhiteSpace(childSections) ? "" : $"Repeating groups:\n{childSections}\n")}}
            Rules:
            1. For every field, return an object with rawValue, status ("PRESENT" | "NOT_FOUND" | "UNREADABLE" | "AMBIGUOUS"), and evidence ([{blockId, quote}]).
            2. Every PRESENT field MUST cite an exact TARGET blockId (without the TARGET: prefix) and a verbatim quote from that block containing rawValue.
            3. If a field is missing, set status="NOT_FOUND", rawValue=null, evidence=[].
            """;
    }
}
