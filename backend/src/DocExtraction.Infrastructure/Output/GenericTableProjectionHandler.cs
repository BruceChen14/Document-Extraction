using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// Zero-code parameterized DB table writer driven purely by spec.json.
/// Features:
/// - Strict SQL identifier allowlist validation (prevents SQL injection).
/// - Supports constantColumns ($UTC_NOW, $DOC_ID, $TARGET_SCHEMA, $SCHEMA_VERSION, literals).
/// - Dual-track idempotency: native idempotencyColumn UPSERT or control-plane projection_links table (for legacy tables without doc_id).
/// - Atomic transaction for header + all child tables with parentKeySource = "HEADER_PK" | "DOC_ID".
/// - Supports isolated BusinessDbConnection (falls back to DefaultConnection).
/// </summary>
public sealed class GenericTableProjectionHandler : ITableProjectionHandler
{
    public const string Key = "generic";
    private static readonly Regex SafeIdentifierRegex = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.Compiled);

    private readonly string _businessConnectionString;
    private readonly IProjectionLinkRepository _projectionLinkRepository;

    public string PluginKey => Key;

    public GenericTableProjectionHandler(
        IConfiguration configuration,
        IProjectionLinkRepository projectionLinkRepository)
    {
        var businessConn = configuration.GetConnectionString("BusinessDbConnection");
        var defaultConn = configuration.GetConnectionString("DefaultConnection") ?? "Data Source=./data/doc_engine.db";
        _businessConnectionString = string.IsNullOrWhiteSpace(businessConn) ? defaultConn : businessConn;
        _projectionLinkRepository = projectionLinkRepository;
    }

    public async Task<TableProjectionResult> ProjectAsync(
        TableProjectionContext context,
        CancellationToken cancellationToken = default)
    {
        var header = context.Spec.Header;
        if (string.IsNullOrWhiteSpace(header.TargetTable))
        {
            return TableProjectionResult.Fail(
                "PROJECTION_CONFIG_MISSING",
                $"Schema '{context.TargetSchema}' does not define header.targetTable.");
        }

        try
        {
            var headerTable = ValidateIdentifier(header.TargetTable, "header.targetTable");
            var pkCol = ValidateIdentifier(header.PrimaryKey?.Column ?? "id", "header.primaryKey.column");
            var pkStrategy = (header.PrimaryKey?.Strategy ?? "AUTO_INCREMENT").Trim().ToUpperInvariant();
            string? idempCol = string.IsNullOrWhiteSpace(header.IdempotencyColumn)
                ? null
                : ValidateIdentifier(header.IdempotencyColumn, "header.idempotencyColumn");

            var headerColumns = BuildColumnValueMap(
                header.Fields,
                header.ConstantColumns,
                context.DataElement,
                context);

            if (idempCol != null && !headerColumns.ContainsKey(idempCol))
            {
                headerColumns[idempCol] = context.DocId;
            }

            if (pkStrategy == "DOC_ID")
            {
                headerColumns[pkCol] = context.DocId;
            }
            else if (pkStrategy == "FIELD" && !string.IsNullOrWhiteSpace(header.PrimaryKey?.SourceFieldKey))
            {
                var pkField = header.Fields.FirstOrDefault(f =>
                    string.Equals(f.Key, header.PrimaryKey.SourceFieldKey, StringComparison.OrdinalIgnoreCase));
                if (pkField != null && !string.IsNullOrWhiteSpace(pkField.Column) &&
                    headerColumns.TryGetValue(pkField.Column, out var pkValFromField) && pkValFromField != null)
                {
                    headerColumns[pkCol] = pkValFromField;
                }
            }

            // Look up existing control-plane projection link BEFORE opening business transaction
            object? linkedPk = null;
            if (idempCol == null)
            {
                var existingLink = await _projectionLinkRepository.GetAsync(
                    context.DocId, context.TargetSchema, headerTable, cancellationToken);
                if (existingLink != null)
                {
                    linkedPk = ExtractPkFromLinkJson(existingLink.TargetPkJson);
                }
            }

            object? resolvedHeaderPk;
            int totalChildRows = 0;

            await using var conn = new SqliteConnection(_businessConnectionString);
            await conn.OpenAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

            try
            {
                // 1. Check whether header row already exists (Track A: idempotencyColumn, Track B: projection_links)
                object? existingHeaderPk = null;
                if (idempCol != null)
                {
                    existingHeaderPk = await FindExistingPkByColumnAsync(conn, tx, headerTable, pkCol, idempCol, context.DocId, cancellationToken);
                }
                else if (linkedPk != null)
                {
                    var exists = await RowExistsByPkAsync(conn, tx, headerTable, pkCol, linkedPk, cancellationToken);
                    if (exists)
                    {
                        existingHeaderPk = linkedPk;
                    }
                }
                else if (pkStrategy is "DOC_ID" or "FIELD" && headerColumns.TryGetValue(pkCol, out var explicitPk) && explicitPk != null)
                {
                    var exists = await RowExistsByPkAsync(conn, tx, headerTable, pkCol, explicitPk, cancellationToken);
                    if (exists)
                    {
                        existingHeaderPk = explicitPk;
                    }
                }

                // 2. UPSERT Header row
                if (existingHeaderPk != null)
                {
                    await UpdateHeaderRowAsync(conn, tx, headerTable, pkCol, existingHeaderPk, headerColumns, cancellationToken);
                    resolvedHeaderPk = existingHeaderPk;
                }
                else
                {
                    resolvedHeaderPk = await InsertHeaderRowAsync(conn, tx, headerTable, pkCol, pkStrategy, headerColumns, cancellationToken);
                }

                // 3. Project Child Tables idempotently (DELETE by FK + re-INSERT within same transaction)
                foreach (var group in context.Spec.ChildGroups)
                {
                    if (string.IsNullOrWhiteSpace(group.TargetTable) || string.IsNullOrWhiteSpace(group.ForeignKeyColumn))
                    {
                        continue;
                    }

                    var childTable = ValidateIdentifier(group.TargetTable, $"childGroups[{group.Key}].targetTable");
                    var fkCol = ValidateIdentifier(group.ForeignKeyColumn, $"childGroups[{group.Key}].foreignKeyColumn");
                    string? lineNoCol = string.IsNullOrWhiteSpace(group.LineNoColumn)
                        ? null
                        : ValidateIdentifier(group.LineNoColumn, $"childGroups[{group.Key}].lineNoColumn");

                    var parentKeySource = (group.ParentKeySource ?? "HEADER_PK").Trim().ToUpperInvariant();
                    var parentKeyVal = parentKeySource == "DOC_ID"
                        ? (object)context.DocId
                        : (resolvedHeaderPk ?? throw new InvalidOperationException($"Header primary key was null for '{headerTable}'."));

                    // Delete previous child rows for this parent
                    await using (var delCmd = conn.CreateCommand())
                    {
                        delCmd.Transaction = tx;
                        delCmd.CommandText = $"DELETE FROM \"{childTable}\" WHERE \"{fkCol}\" = @parentKey;";
                        delCmd.Parameters.AddWithValue("@parentKey", parentKeyVal);
                        await delCmd.ExecuteNonQueryAsync(cancellationToken);
                    }

                    if (context.DataElement.TryGetProperty(group.Key, out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
                    {
                        int lineNo = 1;
                        foreach (var rowEl in rowsEl.EnumerateArray())
                        {
                            if (rowEl.ValueKind != JsonValueKind.Object) continue;

                            var childCols = BuildColumnValueMap(group.Fields, group.ConstantColumns, rowEl, context);
                            childCols[fkCol] = parentKeyVal;
                            if (lineNoCol != null)
                            {
                                childCols[lineNoCol] = lineNo;
                            }

                            await InsertRowAsync(conn, tx, childTable, childCols, cancellationToken);
                            totalChildRows++;
                            lineNo++;
                        }
                    }
                }

                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken);
                throw;
            }

            // 4. Record control-plane projection link (outside business transaction so separate DBs stay cleanly decoupled)
            if (resolvedHeaderPk != null)
            {
                var pkJson = JsonSerializer.Serialize(new Dictionary<string, object?> { [pkCol] = resolvedHeaderPk, ["pk"] = resolvedHeaderPk });
                await _projectionLinkRepository.UpsertAsync(
                    context.DocId,
                    context.TargetSchema,
                    headerTable,
                    pkJson,
                    cancellationToken);
            }

            var destination = $"db://{headerTable}/{pkCol}={resolvedHeaderPk} (childRows={totalChildRows})";
            return TableProjectionResult.Ok(destination, resolvedHeaderPk, totalChildRows);
        }
        catch (Exception ex)
        {
            return TableProjectionResult.Fail("DB_PROJECTION_FAILED", ex.Message);
        }
    }

    public static string ValidateIdentifier(string identifier, string contextName)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !SafeIdentifierRegex.IsMatch(identifier.Trim()))
        {
            throw new ArgumentException(
                $"Invalid SQL identifier '{identifier}' in '{contextName}'. Allowed pattern: {SafeIdentifierRegex}.");
        }
        return identifier.Trim();
    }

    private static Dictionary<string, object?> BuildColumnValueMap(
        IReadOnlyList<FieldSpec> fields,
        IReadOnlyDictionary<string, string>? constantColumns,
        JsonElement dataEl,
        TableProjectionContext context)
    {
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (constantColumns != null)
        {
            foreach (var kv in constantColumns)
            {
                var col = ValidateIdentifier(kv.Key, "constantColumns");
                map[col] = ResolveConstantValue(kv.Value, context);
            }
        }

        foreach (var field in fields)
        {
            var dataType = (field.DataType ?? "string").Trim().ToLowerInvariant();
            object? normalizedVal = null;
            object? rawVal = null;

            if (dataType == "master_data:ports")
            {
                if (dataEl.TryGetProperty(field.Key, out var portEl) && portEl.ValueKind == JsonValueKind.Object)
                {
                    normalizedVal = ReadJsonScalar(portEl, "unlocode");
                    rawVal = ReadJsonScalar(portEl, "rawValue");
                }
            }
            else if (dataType == "weight_kg")
            {
                normalizedVal = ReadJsonScalar(dataEl, $"{field.Key}Kg");
                rawVal = ReadJsonScalar(dataEl, $"{field.Key}Raw");
            }
            else if (dataType == "dimension_cm")
            {
                normalizedVal = ReadJsonScalar(dataEl, $"{field.Key}Cm");
                rawVal = ReadJsonScalar(dataEl, $"{field.Key}Raw");
            }
            else if (dataType == "temperature_c")
            {
                normalizedVal = ReadJsonScalar(dataEl, $"{field.Key}C");
                rawVal = ReadJsonScalar(dataEl, $"{field.Key}Raw");
            }
            else if (dataType.StartsWith("master_data:", StringComparison.Ordinal))
            {
                normalizedVal = ReadJsonScalar(dataEl, field.Key);
                rawVal = ReadJsonScalar(dataEl, $"{field.Key}Raw");
            }
            else
            {
                normalizedVal = ReadJsonScalar(dataEl, field.Key);
                rawVal = ReadJsonScalar(dataEl, $"{field.Key}Raw") ?? normalizedVal;
            }

            if (!string.IsNullOrWhiteSpace(field.Column))
            {
                var col = ValidateIdentifier(field.Column, $"field[{field.Key}].column");
                map[col] = normalizedVal;
            }

            if (!string.IsNullOrWhiteSpace(field.RawColumn))
            {
                var rawCol = ValidateIdentifier(field.RawColumn, $"field[{field.Key}].rawColumn");
                map[rawCol] = rawVal;
            }
        }

        return map;
    }

    private static object? ResolveConstantValue(string template, TableProjectionContext context)
    {
        return template.Trim() switch
        {
            "$UTC_NOW" => DateTime.UtcNow.ToString("O"),
            "$DOC_ID" => context.DocId,
            "$TARGET_SCHEMA" => context.TargetSchema,
            "$SCHEMA_VERSION" => context.SchemaVersion,
            _ => template
        };
    }

    private static object? ReadJsonScalar(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propertyName, out var el))
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.GetRawText()
        };
    }

    private static async Task<object?> FindExistingPkByColumnAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string pkCol,
        string lookupCol,
        object lookupValue,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT \"{pkCol}\" FROM \"{table}\" WHERE \"{lookupCol}\" = @val LIMIT 1;";
        cmd.Parameters.AddWithValue("@val", lookupValue);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result == DBNull.Value ? null : result;
    }

    private static async Task<bool> RowExistsByPkAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string pkCol,
        object pkValue,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(1) FROM \"{table}\" WHERE \"{pkCol}\" = @pk;";
        cmd.Parameters.AddWithValue("@pk", pkValue);
        var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));
        return count > 0;
    }

    private static async Task UpdateHeaderRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string pkCol,
        object pkValue,
        Dictionary<string, object?> columns,
        CancellationToken cancellationToken)
    {
        var updatable = columns
            .Where(kv => !string.Equals(kv.Key, pkCol, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (updatable.Count == 0) return;

        var setClauses = new List<string>(updatable.Count);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        for (int i = 0; i < updatable.Count; i++)
        {
            var col = updatable[i].Key;
            var paramName = $"@p{i}";
            setClauses.Add($"\"{col}\" = {paramName}");
            cmd.Parameters.AddWithValue(paramName, updatable[i].Value ?? DBNull.Value);
        }

        cmd.Parameters.AddWithValue("@pkVal", pkValue);
        cmd.CommandText = $"UPDATE \"{table}\" SET {string.Join(", ", setClauses)} WHERE \"{pkCol}\" = @pkVal;";
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> InsertHeaderRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string pkCol,
        string pkStrategy,
        Dictionary<string, object?> columns,
        CancellationToken cancellationToken)
    {
        var insertCols = columns
            .Where(kv => !(pkStrategy == "AUTO_INCREMENT" && string.Equals(kv.Key, pkCol, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        await InsertRowAsync(conn, tx, table, insertCols, cancellationToken);

        if (pkStrategy == "AUTO_INCREMENT")
        {
            await using var pkCmd = conn.CreateCommand();
            pkCmd.Transaction = tx;
            pkCmd.CommandText = "SELECT last_insert_rowid();";
            var idObj = await pkCmd.ExecuteScalarAsync(cancellationToken);
            return idObj == DBNull.Value ? null : Convert.ToInt64(idObj);
        }

        return insertCols.TryGetValue(pkCol, out var explicitPk) ? explicitPk : null;
    }

    private static async Task InsertRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        Dictionary<string, object?> columns,
        CancellationToken cancellationToken)
    {
        var list = columns.ToList();
        var colNames = list.Select(kv => $"\"{kv.Key}\"").ToList();
        var paramNames = list.Select((_, idx) => $"@p{idx}").ToList();

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", colNames)}) VALUES ({string.Join(", ", paramNames)});";
        for (int i = 0; i < list.Count; i++)
        {
            cmd.Parameters.AddWithValue($"@p{i}", list[i].Value ?? DBNull.Value);
        }
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static object? ExtractPkFromLinkJson(string targetPkJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(targetPkJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;

            JsonElement el;
            if (!doc.RootElement.TryGetProperty("pk", out el))
            {
                var firstProp = doc.RootElement.EnumerateObject().FirstOrDefault();
                el = firstProp.Value;
            }

            return el.ValueKind switch
            {
                JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
                JsonValueKind.String => el.GetString(),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }
}
