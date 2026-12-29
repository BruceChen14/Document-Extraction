using DocExtraction.Application.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// Read-only inspector for schema-specific business SQLite tables.
/// Strictly validates all SQL identifiers against GenericTableProjectionHandler.ValidateIdentifier.
/// </summary>
public sealed class SqliteTableMetadataReader : ITableMetadataReader
{
    private readonly string _businessConnectionString;

    public SqliteTableMetadataReader(IConfiguration configuration)
    {
        var businessConn = configuration.GetConnectionString("BusinessDbConnection");
        var defaultConn = configuration.GetConnectionString("DefaultConnection") ?? "Data Source=./data/doc_engine.db";
        _businessConnectionString = string.IsNullOrWhiteSpace(businessConn) ? defaultConn : businessConn;
    }

    public async Task<IReadOnlyList<DatabaseTableColumnInfo>> GetTableColumnsAsync(
        string tableName,
        CancellationToken cancellationToken = default)
    {
        var safeTable = GenericTableProjectionHandler.ValidateIdentifier(tableName, nameof(tableName));
        var columns = new List<DatabaseTableColumnInfo>();

        await using var conn = new SqliteConnection(_businessConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{safeTable}\");";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var cid = reader.GetInt32(0);
            var name = reader.GetString(1);
            var type = reader.IsDBNull(2) ? "TEXT" : reader.GetString(2);
            var notNull = !reader.IsDBNull(3) && reader.GetInt32(3) != 0;
            var pk = !reader.IsDBNull(5) && reader.GetInt32(5) != 0;

            columns.Add(new DatabaseTableColumnInfo
            {
                Ordinal = cid,
                Name = name,
                SqlType = string.IsNullOrWhiteSpace(type) ? "TEXT" : type.ToUpperInvariant(),
                NotNull = notNull,
                IsPrimaryKey = pk
            });
        }

        return columns;
    }

    public async Task<List<Dictionary<string, object?>>> QueryHeaderRowsAsync(
        string tableName,
        string pkColumn,
        object pkValue,
        CancellationToken cancellationToken = default)
    {
        var safeTable = GenericTableProjectionHandler.ValidateIdentifier(tableName, nameof(tableName));
        var safePk = GenericTableProjectionHandler.ValidateIdentifier(pkColumn, nameof(pkColumn));

        return await ExecuteSelectAsync(
            $"SELECT * FROM \"{safeTable}\" WHERE \"{safePk}\" = @val LIMIT 5;",
            pkValue,
            cancellationToken);
    }

    public async Task<List<Dictionary<string, object?>>> QueryChildRowsAsync(
        string tableName,
        string fkColumn,
        object fkValue,
        string? orderByColumn = null,
        CancellationToken cancellationToken = default)
    {
        var safeTable = GenericTableProjectionHandler.ValidateIdentifier(tableName, nameof(tableName));
        var safeFk = GenericTableProjectionHandler.ValidateIdentifier(fkColumn, nameof(fkColumn));

        var orderClause = string.Empty;
        if (!string.IsNullOrWhiteSpace(orderByColumn))
        {
            var safeOrder = GenericTableProjectionHandler.ValidateIdentifier(orderByColumn, nameof(orderByColumn));
            orderClause = $" ORDER BY \"{safeOrder}\" ASC";
        }

        return await ExecuteSelectAsync(
            $"SELECT * FROM \"{safeTable}\" WHERE \"{safeFk}\" = @val{orderClause} LIMIT 500;",
            fkValue,
            cancellationToken);
    }

    private async Task<List<Dictionary<string, object?>>> ExecuteSelectAsync(
        string sql,
        object paramValue,
        CancellationToken cancellationToken)
    {
        var rows = new List<Dictionary<string, object?>>();

        await using var conn = new SqliteConnection(_businessConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@val", paramValue);

        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }
                rows.Add(row);
            }
        }
        catch (SqliteException)
        {
            // Table may not exist yet for newly registered schemas; return empty list safely.
            return rows;
        }

        return rows;
    }
}
