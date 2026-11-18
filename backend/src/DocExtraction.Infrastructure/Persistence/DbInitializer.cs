using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence;

public static class DbInitializer
{
    public static async Task InitializeAsync(DocEngineDbContext context, CancellationToken cancellationToken = default)
    {
        // Ensure database directory exists
        var connectionString = context.Database.GetConnectionString();
        if (!string.IsNullOrWhiteSpace(connectionString) && connectionString.Contains("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            var parts = connectionString.Split("Data Source=", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 0)
            {
                var dbPath = parts[0].Split(';')[0];
                var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
        }

        // Apply schema
        await context.Database.EnsureCreatedAsync(cancellationToken);

        // Configure SQLite PRAGMAs for durability and performance
        await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;", cancellationToken);
        await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);
        await context.Database.ExecuteSqlRawAsync("PRAGMA synchronous = NORMAL;", cancellationToken);
    }
}
