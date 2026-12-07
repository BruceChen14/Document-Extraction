using System.Text.Json;
using DocExtraction.Application.DomainCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocExtraction.Infrastructure.Config;

public sealed class FileModelRegistry : IModelRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly Dictionary<string, ModelProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    public string RegistryVersion { get; }

    public FileModelRegistry(IConfiguration configuration, ILogger<FileModelRegistry>? logger = null)
        : this(ConfigPathResolver.ResolveConfigRoot(configuration["Config:RootPath"]), logger)
    {
    }

    public FileModelRegistry(string configRoot, ILogger<FileModelRegistry>? logger = null)
    {
        var registryPath = Path.Combine(configRoot, "models", "model_registry.json");
        if (!File.Exists(registryPath))
        {
            logger?.LogWarning("Model registry file not found at '{RegistryPath}'. Model Registry will start empty.", registryPath);
            RegistryVersion = "0.0";
            return;
        }

        var json = File.ReadAllText(registryPath);
        var doc = JsonSerializer.Deserialize<ModelRegistryDocument>(json, JsonOptions);
        RegistryVersion = doc?.RegistryVersion ?? "1.0";

        if (doc?.Profiles == null) return;

        foreach (var profile in doc.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.ProfileId))
            {
                logger?.LogWarning("Skipping model profile without profileId in '{RegistryPath}'.", registryPath);
                continue;
            }

            _profiles[profile.ProfileId.Trim()] = profile;
        }
    }

    public ModelProfile? GetProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        return _profiles.TryGetValue(profileId.Trim(), out var profile) ? profile : null;
    }

    public IReadOnlyList<ModelProfile> ListProfiles(string? taskId = null, string? targetSchema = null, string? status = null)
    {
        IEnumerable<ModelProfile> query = _profiles.Values;

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var normalizedTask = taskId.Trim();
            query = query.Where(p => MatchesList(p.ApplicableTasks, normalizedTask));
        }

        if (!string.IsNullOrWhiteSpace(targetSchema))
        {
            var normalizedSchema = targetSchema.Trim();
            query = query.Where(p => MatchesList(p.ApplicableSchemas, normalizedSchema));
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim();
            query = query.Where(p => string.Equals(p.Status, normalizedStatus, StringComparison.OrdinalIgnoreCase));
        }

        return query.OrderBy(p => p.ProfileId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ModelProfile ResolveProfile(TaskDefinition task, string? targetSchema = null, string? profileOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(profileOverride))
        {
            var overridden = GetProfile(profileOverride);
            if (overridden == null)
            {
                throw new KeyNotFoundException($"Model profile '{profileOverride}' not found in Model Registry.");
            }

            if (overridden.ApplicableTasks.Count > 0 && !MatchesList(overridden.ApplicableTasks, task.TaskId))
            {
                throw new InvalidOperationException(
                    $"Model profile '{overridden.ProfileId}' is not applicable to task '{task.TaskId}'.");
            }

            return overridden;
        }

        if (!string.IsNullOrWhiteSpace(targetSchema) &&
            task.SchemaModelOverrides.TryGetValue(targetSchema.Trim(), out var schemaProfileId) &&
            !string.IsNullOrWhiteSpace(schemaProfileId))
        {
            var schemaProfile = GetProfile(schemaProfileId);
            if (schemaProfile != null)
            {
                return schemaProfile;
            }
        }

        if (!string.IsNullOrWhiteSpace(task.DefaultModelProfile))
        {
            var defaultProfile = GetProfile(task.DefaultModelProfile);
            if (defaultProfile != null)
            {
                return defaultProfile;
            }
        }

        var fallback = ListProfiles(task.TaskId, targetSchema, status: "ACTIVE").FirstOrDefault()
            ?? ListProfiles(task.TaskId, status: "ACTIVE").FirstOrDefault();

        if (fallback != null)
        {
            return fallback;
        }

        throw new InvalidOperationException(
            $"No active model profile could be resolved for task '{task.TaskId}' and schema '{targetSchema ?? "*"}'.");
    }

    private static bool MatchesList(IReadOnlyCollection<string> list, string target)
    {
        if (list.Count == 0) return true;
        return list.Any(item =>
            string.Equals(item, "*", StringComparison.Ordinal) ||
            string.Equals(item, target, StringComparison.OrdinalIgnoreCase));
    }
}
