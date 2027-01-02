using System.Data;
using DocExtraction.Application.SchemaSpec;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence;

public static class DbInitializer
{
    private static readonly (string ColumnName, string ColumnDefinition)[] DocumentV2Columns =
    {
        ("model_profile_id", "TEXT NULL"),
        ("inference_mode", "TEXT NULL"),
        ("verified_extraction_json", "TEXT NULL"),
        ("template_group", "TEXT NULL"),
        ("classification_json", "TEXT NULL")
    };

    public static async Task InitializeAsync(
        DocEngineDbContext context,
        CancellationToken cancellationToken = default,
        ISchemaRegistry? schemaRegistry = null)
    {
        // Ensure database directory exists (skip for in-memory SQLite)
        var connectionString = context.Database.GetConnectionString();
        if (!string.IsNullOrWhiteSpace(connectionString) &&
            connectionString.Contains("Data Source=", StringComparison.OrdinalIgnoreCase) &&
            !connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = connectionString.Split("Data Source=", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 0)
            {
                var dbPath = parts[0].Split(';')[0];
                if (!string.IsNullOrWhiteSpace(dbPath) && !string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                }
            }
        }

        // Create schema for brand-new databases
        await context.Database.EnsureCreatedAsync(cancellationToken);

        // Idempotently upgrade pre-existing V1 SQLite databases in place without losing data
        await ApplyIdempotentSchemaUpgradesAsync(context, schemaRegistry, cancellationToken);

        // Configure SQLite PRAGMAs for durability and performance
        await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;", cancellationToken);
        await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);
        await context.Database.ExecuteSqlRawAsync("PRAGMA synchronous = NORMAL;", cancellationToken);
    }

    private static async Task ApplyIdempotentSchemaUpgradesAsync(
        DocEngineDbContext context,
        ISchemaRegistry? schemaRegistry,
        CancellationToken cancellationToken)
    {
        var conn = context.Database.GetDbConnection();
        var wasOpen = conn.State == ConnectionState.Open;
        if (!wasOpen)
        {
            await conn.OpenAsync(cancellationToken);
        }

        try
        {
            // 1. Add missing V2 columns to existing `documents` table
            var existingDocumentColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(documents);";
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var colName = reader.GetString(1);
                    existingDocumentColumns.Add(colName);
                }
            }

            if (existingDocumentColumns.Count > 0)
            {
                foreach (var (columnName, columnDef) in DocumentV2Columns)
                {
                    if (!existingDocumentColumns.Contains(columnName))
                    {
                        await using var alterCmd = conn.CreateCommand();
                        alterCmd.CommandText = $"ALTER TABLE documents ADD COLUMN {columnName} {columnDef};";
                        await alterCmd.ExecuteNonQueryAsync(cancellationToken);
                    }
                }
            }

            // 2. Ensure `task_executions` table & indexes exist
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS task_executions (
                    execution_id TEXT NOT NULL CONSTRAINT PK_task_executions PRIMARY KEY,
                    task_id TEXT NOT NULL,
                    doc_id TEXT NULL,
                    target_schema TEXT NULL,
                    model_profile_id TEXT NULL,
                    model_name TEXT NULL,
                    inference_mode TEXT NULL,
                    is_dry_run INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    prompt_tokens INTEGER NULL,
                    completion_tokens INTEGER NULL,
                    error_code TEXT NULL,
                    created_at TEXT NOT NULL
                );
                """, cancellationToken);

            await ExecuteNonQueryAsync(
                conn,
                "CREATE INDEX IF NOT EXISTS idx_task_executions_doc ON task_executions (doc_id, created_at);",
                cancellationToken);

            await ExecuteNonQueryAsync(
                conn,
                "CREATE INDEX IF NOT EXISTS idx_task_executions_task ON task_executions (task_id, created_at);",
                cancellationToken);

            // 3. Ensure `projection_links` table & unique index exist
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS projection_links (
                    id INTEGER NOT NULL CONSTRAINT PK_projection_links PRIMARY KEY AUTOINCREMENT,
                    doc_id TEXT NOT NULL,
                    target_schema TEXT NOT NULL,
                    target_table TEXT NOT NULL,
                    target_pk_json TEXT NOT NULL,
                    projected_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """, cancellationToken);

            await ExecuteNonQueryAsync(
                conn,
                "CREATE UNIQUE INDEX IF NOT EXISTS ux_projection_links_doc_table ON projection_links (doc_id, target_schema, target_table);",
                cancellationToken);

            // 4. Ensure V2 business projection tables for SI_V1 exist (without doc_id column to verify projection_links idempotency)
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS si_headers (
                    id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    booking_no TEXT NULL,
                    shipper_name TEXT NULL,
                    consignee_name TEXT NULL,
                    notify_party TEXT NULL,
                    pol_unlocode TEXT NULL,
                    pol_raw TEXT NULL,
                    pod_unlocode TEXT NULL,
                    pod_raw TEXT NULL,
                    total_gross_weight_kg REAL NULL,
                    total_gross_weight_raw TEXT NULL,
                    data_source TEXT NULL,
                    created_at TEXT NULL
                );
                """, cancellationToken);

            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS si_containers (
                    id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                    si_header_id INTEGER NOT NULL,
                    line_no INTEGER NOT NULL,
                    container_no TEXT NULL,
                    iso_type TEXT NULL,
                    iso_type_raw TEXT NULL,
                    gross_weight_kg REAL NULL,
                    gross_weight_raw TEXT NULL
                );
                """, cancellationToken);

            await ExecuteNonQueryAsync(
                conn,
                "CREATE INDEX IF NOT EXISTS idx_si_containers_header ON si_containers (si_header_id);",
                cancellationToken);

            // 5. Generic DDL bootstrap: apply source.ddl.sql for any enabled schema pack in local SQLite dev/test DB
            if (schemaRegistry != null)
            {
                foreach (var spec in schemaRegistry.ListSchemas(includeDisabled: false))
                {
                    var packDir = schemaRegistry.ResolvePackDirectory(spec.TargetSchema);
                    if (string.IsNullOrWhiteSpace(packDir)) continue;
                    var ddlPath = Path.Combine(packDir, "source.ddl.sql");
                    if (!File.Exists(ddlPath)) continue;

                    var ddlSql = await File.ReadAllTextAsync(ddlPath, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(ddlSql))
                    {
                        await ExecuteNonQueryAsync(conn, ddlSql, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            if (!wasOpen && conn.State == ConnectionState.Open)
            {
                await conn.CloseAsync();
            }
        }
    }

    private static async Task ExecuteNonQueryAsync(
        System.Data.Common.DbConnection conn,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
