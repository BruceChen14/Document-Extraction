using System.Text.Json;
using DocExtraction.Application.SchemaSpec;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocExtraction.Infrastructure.Config;

/// <summary>
/// Isolated per-directory Schema Registry.
/// Fault-isolated: if any single schema pack is malformed or missing its spec.json,
/// only that schema is marked unavailable and recorded in LoadErrors; other schemas continue operating normally.
/// </summary>
public sealed class FileSchemaRegistry : ISchemaRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _schemasRoot;
    private readonly Dictionary<string, DocumentSchemaSpec> _specs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _packDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SchemaLoadError> _loadErrors = new();

    public string RegistryVersion { get; }

    public FileSchemaRegistry(IConfiguration configuration, ILogger<FileSchemaRegistry>? logger = null)
        : this(ConfigPathResolver.ResolveConfigRoot(configuration["Config:RootPath"]), logger)
    {
    }

    public FileSchemaRegistry(string configRoot, ILogger<FileSchemaRegistry>? logger = null)
    {
        _schemasRoot = Path.Combine(configRoot, "schemas");
        var registryPath = Path.Combine(_schemasRoot, "schema_registry.json");

        if (!File.Exists(registryPath))
        {
            logger?.LogWarning("Schema registry file not found at '{RegistryPath}'. Schema Registry will start empty.", registryPath);
            RegistryVersion = "0.0";
            return;
        }

        SchemaRegistryDocument? registryDoc;
        try
        {
            registryDoc = JsonSerializer.Deserialize<SchemaRegistryDocument>(File.ReadAllText(registryPath), JsonOptions);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to parse schema_registry.json at '{RegistryPath}'.", registryPath);
            RegistryVersion = "0.0";
            _loadErrors.Add(new SchemaLoadError
            {
                TargetSchema = "*",
                PackDirectory = _schemasRoot,
                ErrorMessage = $"Failed to parse schema_registry.json: {ex.Message}"
            });
            return;
        }

        RegistryVersion = registryDoc?.RegistryVersion ?? "1.0";
        if (registryDoc?.Schemas == null) return;

        foreach (var entry in registryDoc.Schemas)
        {
            if (string.IsNullOrWhiteSpace(entry.TargetSchema) || string.IsNullOrWhiteSpace(entry.PackDirectory))
            {
                _loadErrors.Add(new SchemaLoadError
                {
                    TargetSchema = entry.TargetSchema ?? "(unknown)",
                    PackDirectory = entry.PackDirectory ?? "",
                    ErrorMessage = "Registry entry is missing targetSchema or packDirectory."
                });
                continue;
            }

            var packDir = Path.IsPathRooted(entry.PackDirectory)
                ? entry.PackDirectory
                : Path.Combine(_schemasRoot, entry.PackDirectory);

            var specPath = Path.Combine(packDir, "spec.json");
            try
            {
                if (!File.Exists(specPath))
                {
                    throw new FileNotFoundException($"Schema spec file not found at '{specPath}'.");
                }

                var spec = JsonSerializer.Deserialize<DocumentSchemaSpec>(File.ReadAllText(specPath), JsonOptions);
                if (spec == null || string.IsNullOrWhiteSpace(spec.TargetSchema))
                {
                    throw new InvalidDataException($"Spec file '{specPath}' is invalid or missing targetSchema.");
                }

                // Registry entry's enabled flag can disable a pack without editing spec.json
                spec.Enabled = entry.Enabled && spec.Enabled;
                if (string.IsNullOrWhiteSpace(spec.SchemaVersion))
                {
                    spec.SchemaVersion = string.IsNullOrWhiteSpace(entry.SchemaVersion) ? "1.0" : entry.SchemaVersion;
                }

                // Ensure case-insensitive dictionaries
                spec.Header.ConstantColumns = new Dictionary<string, string>(
                    spec.Header.ConstantColumns ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var group in spec.ChildGroups)
                {
                    group.ConstantColumns = new Dictionary<string, string>(
                        group.ConstantColumns ?? new Dictionary<string, string>(),
                        StringComparer.OrdinalIgnoreCase);
                }

                var key = spec.TargetSchema.Trim();
                _specs[key] = spec;
                _packDirs[key] = packDir;
            }
            catch (Exception ex)
            {
                // Fault isolation: log and record error without blocking other valid schema packs
                logger?.LogError(ex, "Isolated schema pack load failure for '{Schema}' in '{PackDir}'.", entry.TargetSchema, packDir);
                _loadErrors.Add(new SchemaLoadError
                {
                    TargetSchema = entry.TargetSchema,
                    PackDirectory = packDir,
                    ErrorMessage = ex.Message
                });
            }
        }
    }

    public IReadOnlyList<DocumentSchemaSpec> ListSchemas(bool includeDisabled = false)
    {
        IEnumerable<DocumentSchemaSpec> query = _specs.Values;
        if (!includeDisabled)
        {
            query = query.Where(s => s.Enabled);
        }
        return query.OrderBy(s => s.TargetSchema, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public DocumentSchemaSpec? GetSpec(string targetSchema, string? schemaVersion = null)
    {
        if (string.IsNullOrWhiteSpace(targetSchema)) return null;
        if (!_specs.TryGetValue(targetSchema.Trim(), out var spec)) return null;

        if (!string.IsNullOrWhiteSpace(schemaVersion))
        {
            var reqVer = NormalizeVersion(schemaVersion);
            var specVer = NormalizeVersion(spec.SchemaVersion);
            if (!string.Equals(reqVer, specVer, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return spec;
    }

    public bool IsSupported(string targetSchema, string? schemaVersion = null)
    {
        var spec = GetSpec(targetSchema, schemaVersion);
        return spec != null && spec.Enabled;
    }

    public string? ResolvePackDirectory(string targetSchema)
    {
        if (string.IsNullOrWhiteSpace(targetSchema)) return null;
        return _packDirs.TryGetValue(targetSchema.Trim(), out var dir) ? dir : null;
    }

    public IReadOnlyList<SchemaLoadError> GetLoadErrors() => _loadErrors.AsReadOnly();

    public static string NormalizeVersion(string? version)
    {
        var trimmed = (version ?? "").Trim();
        return trimmed == "1" ? "1.0" : trimmed;
    }
}
