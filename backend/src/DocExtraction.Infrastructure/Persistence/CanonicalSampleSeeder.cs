using System.Text.Json;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace DocExtraction.Infrastructure.Persistence;

public static class CanonicalSampleSeeder
{
    private class SeedSampleEntry
    {
        public string TargetSchema { get; set; } = "SI_V1";
        public string SchemaVersion { get; set; } = "1.0";
        public string? SourceType { get; set; }
        public string SampleName { get; set; } = "";
        public int DisplayOrder { get; set; }
        public bool IsActive { get; set; } = true;
        public string DerivedText { get; set; } = "";
        public JsonElement ExpectedJson { get; set; }
    }

    public static async Task SeedAsync(
        ICanonicalSampleRepository repository,
        IExtractionConfigProvider configProvider,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        ISchemaRegistry? schemaRegistry = null)
    {
        var targetSchemas = schemaRegistry != null
            ? schemaRegistry.ListSchemas(includeDisabled: false).Select(s => s.TargetSchema).ToList()
            : new List<string> { "SI_V1" };

        foreach (var targetSchema in targetSchemas)
        {
            await SeedForSchemaAsync(repository, configProvider, targetSchema, logger, cancellationToken);
        }
    }

    private static async Task SeedForSchemaAsync(
        ICanonicalSampleRepository repository,
        IExtractionConfigProvider configProvider,
        string targetSchema,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var seedPath = configProvider.ResolveCanonicalSamplesSeedPath(targetSchema);
        if (string.IsNullOrWhiteSpace(seedPath) || !File.Exists(seedPath))
        {
            logger?.LogDebug("No canonical samples seed file found for schema '{TargetSchema}'.", targetSchema);
            return;
        }

        var json = await File.ReadAllTextAsync(seedPath, cancellationToken);
        var entries = JsonSerializer.Deserialize<List<SeedSampleEntry>>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        if (entries == null || entries.Count == 0)
        {
            return;
        }

        var added = 0;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.SampleName))
            {
                continue;
            }

            var entrySchema = string.IsNullOrWhiteSpace(entry.TargetSchema) ? targetSchema : entry.TargetSchema;
            if (await repository.ExistsByNameAsync(entrySchema, entry.SchemaVersion, entry.SampleName, cancellationToken))
            {
                continue;
            }

            var expectedJsonString = entry.ExpectedJson.ValueKind == JsonValueKind.String
                ? entry.ExpectedJson.GetString() ?? "{}"
                : JsonSerializer.Serialize(entry.ExpectedJson, new JsonSerializerOptions { WriteIndented = true });

            await repository.AddAsync(new CanonicalSample
            {
                TargetSchema = entrySchema,
                SchemaVersion = entry.SchemaVersion,
                SourceType = entry.SourceType,
                SampleName = entry.SampleName,
                DerivedText = entry.DerivedText,
                ExpectedJson = expectedJsonString,
                IsActive = entry.IsActive,
                DisplayOrder = entry.DisplayOrder,
                CreatedAt = DateTime.UtcNow
            }, cancellationToken);
            added++;
        }

        if (added > 0)
        {
            await repository.SaveChangesAsync(cancellationToken);
            logger?.LogInformation("Seeded {Count} canonical samples for '{TargetSchema}' from {Path}", added, targetSchema, seedPath);
        }
    }
}
