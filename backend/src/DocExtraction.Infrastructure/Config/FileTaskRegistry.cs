using System.Text.Json;
using DocExtraction.Application.DomainCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocExtraction.Infrastructure.Config;

public sealed class FileTaskRegistry : ITaskRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly Dictionary<string, TaskDefinition> _tasks = new(StringComparer.OrdinalIgnoreCase);

    public FileTaskRegistry(IConfiguration configuration, ILogger<FileTaskRegistry>? logger = null)
        : this(ConfigPathResolver.ResolveConfigRoot(configuration["Config:RootPath"]), logger)
    {
    }

    public FileTaskRegistry(string configRoot, ILogger<FileTaskRegistry>? logger = null)
    {
        var tasksDir = Path.Combine(configRoot, "tasks");
        if (!Directory.Exists(tasksDir))
        {
            logger?.LogWarning("Tasks config directory not found at '{TasksDir}'. Task Registry will start empty.", tasksDir);
            return;
        }

        foreach (var file in Directory.EnumerateFiles(tasksDir, "*.task.json", SearchOption.TopDirectoryOnly).OrderBy(f => f))
        {
            try
            {
                var json = File.ReadAllText(file);
                var def = JsonSerializer.Deserialize<TaskDefinition>(json, JsonOptions);
                if (def == null || string.IsNullOrWhiteSpace(def.TaskId))
                {
                    logger?.LogWarning("Skipping invalid task definition file '{File}' (missing taskId).", file);
                    continue;
                }

                // Ensure case-insensitive dictionary for SchemaModelOverrides
                def.SchemaModelOverrides = new Dictionary<string, string>(
                    def.SchemaModelOverrides ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);

                _tasks[def.TaskId.Trim()] = def;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to load task definition file '{File}'.", file);
            }
        }
    }

    public TaskDefinition? GetTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return null;
        return _tasks.TryGetValue(taskId.Trim(), out var def) ? def : null;
    }

    public IReadOnlyList<TaskDefinition> ListTasks()
    {
        return _tasks.Values.OrderBy(t => t.TaskId, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
