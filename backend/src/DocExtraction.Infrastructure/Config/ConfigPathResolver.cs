namespace DocExtraction.Infrastructure.Config;

public static class ConfigPathResolver
{
    public static string ResolveConfigRoot(string? configuredPath)
    {
        var pathToUse = string.IsNullOrWhiteSpace(configuredPath) ? "./config" : configuredPath;

        if (Path.IsPathRooted(pathToUse) && Directory.Exists(pathToUse))
        {
            return pathToUse;
        }

        var rel = pathToUse.TrimStart('.', '/', '\\');
        var searchStarts = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
        foreach (var start in searchStarts)
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 10 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, rel);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
        }

        return Path.GetFullPath(pathToUse);
    }
}
