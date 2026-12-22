using System.Text;
using System.Text.RegularExpressions;

namespace DocExtraction.Application.SchemaSpec;

public sealed class DdlDraftGenerationRequest
{
    public string TargetSchema { get; set; } = string.Empty;
    public string SchemaVersion { get; set; } = "1.0";
    public string? DisplayName { get; set; }
    public string DdlSql { get; set; } = string.Empty;
    public string? HeaderTableName { get; set; }
}

public sealed class DdlDraftGenerationResult
{
    public required DocumentSchemaSpec DraftSpec { get; init; }
    public required string ExtractionJsonSchema { get; init; }
    public required string SampleOutputPreview { get; init; }
    public List<string> ParsedTables { get; init; } = new();
    public List<string> FilteredSystemColumns { get; init; } = new();
    public List<string> Notes { get; init; } = new();
}

public sealed class SpecValidationReport
{
    public bool IsValid => Errors.Count == 0;
    public List<string> Errors { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
}

/// <summary>
/// Step 1 -> Step 2 Onboarding Engine:
/// Converts existing business CREATE TABLE DDL (single table or header + child tables)
/// into a draft DocumentSchemaSpec (spec.json), auto-derived JSON Schema, and output JSON preview.
/// Also validates human-finalized spec.json against identifier safety and optional target DDL.
/// </summary>
public static class SchemaDraftGenerator
{
    private static readonly Regex SafeIdentifierRegex = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.Compiled);

    private static readonly HashSet<string> SystemColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "created_at", "updated_at", "create_time", "update_time", "created_date", "updated_date",
        "create_user", "created_by", "mod_user", "modify_user", "updated_by",
        "row_version", "version_no", "is_deleted", "deleted_at", "data_source", "source_system"
    };

    private static readonly HashSet<string> LineNoColumnCandidates = new(StringComparer.OrdinalIgnoreCase)
    {
        "line_no", "seq_no", "item_no", "row_no", "line_num", "seq"
    };

    private static readonly HashSet<string> AllowedDataTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "string", "number", "date", "enum", "weight_kg", "dimension_cm", "temperature_c"
    };

    public static DdlDraftGenerationResult GenerateDraftFromDdl(DdlDraftGenerationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TargetSchema))
        {
            throw new ArgumentException("TargetSchema is required.", nameof(request));
        }

        var tables = DdlSchemaParser.Parse(request.DdlSql);
        var normalizedSchema = request.TargetSchema.Trim().ToUpperInvariant();
        var schemaVersion = string.IsNullOrWhiteSpace(request.SchemaVersion) ? "1.0" : request.SchemaVersion.Trim();

        // Identify header table: explicit override > table referenced by FKs > first table
        ParsedDdlTable headerTable;
        if (!string.IsNullOrWhiteSpace(request.HeaderTableName))
        {
            headerTable = tables.FirstOrDefault(t =>
                string.Equals(t.TableName, request.HeaderTableName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"HeaderTableName '{request.HeaderTableName}' not found in DDL.");
        }
        else
        {
            var referencedTableNames = tables
                .SelectMany(t => t.ForeignKeys.Select(fk => fk.ReferencedTable))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            headerTable = tables.FirstOrDefault(t => referencedTableNames.Contains(t.TableName))
                ?? tables[0];
        }

        var childTables = tables.Where(t => !ReferenceEquals(t, headerTable)).ToList();
        var filteredSystemCols = new List<string>();
        var notes = new List<string>();

        // Build HeaderSpec
        var headerPk = ResolvePrimaryKey(headerTable);
        string? idempotencyCol = headerTable.Columns
            .FirstOrDefault(c => string.Equals(c.Name, "doc_id", StringComparison.OrdinalIgnoreCase))
            ?.Name;

        var constantColumns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headerFields = BuildFieldsFromColumns(
            headerTable,
            excludedColumnNames: BuildHeaderExcludedCols(headerTable, headerPk, idempotencyCol),
            constantColumns: constantColumns,
            filteredSystemCols: filteredSystemCols);

        if (idempotencyCol == null)
        {
            notes.Add($"Header table '{headerTable.TableName}' has no 'doc_id' column; runtime will automatically use control-plane 'projection_links' for idempotent updates.");
        }

        // Build ChildGroups
        var childGroups = new List<ChildGroupSpec>();
        foreach (var childTbl in childTables)
        {
            var fk = childTbl.ForeignKeys.FirstOrDefault(f =>
                string.Equals(f.ReferencedTable, headerTable.TableName, StringComparison.OrdinalIgnoreCase));

            var fkCol = fk?.ColumnName
                ?? childTbl.Columns.FirstOrDefault(c =>
                    c.Name.EndsWith("_id", StringComparison.OrdinalIgnoreCase) && !c.IsPrimaryKey)?.Name;

            var lineNoCol = childTbl.Columns.FirstOrDefault(c => LineNoColumnCandidates.Contains(c.Name))?.Name;
            var childPkCol = childTbl.Columns.FirstOrDefault(c => c.IsPrimaryKey && c.IsAutoIncrement)?.Name
                ?? childTbl.Columns.FirstOrDefault(c => c.IsPrimaryKey && string.Equals(c.Name, "id", StringComparison.OrdinalIgnoreCase))?.Name;

            var childExcluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(childPkCol)) childExcluded.Add(childPkCol);
            if (!string.IsNullOrWhiteSpace(fkCol)) childExcluded.Add(fkCol);
            if (!string.IsNullOrWhiteSpace(lineNoCol)) childExcluded.Add(lineNoCol);

            var childConstants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var childFields = BuildFieldsFromColumns(childTbl, childExcluded, childConstants, filteredSystemCols);

            var groupKey = ToCamelCase(childTbl.TableName);
            var parentKeySource = string.Equals(fkCol, "doc_id", StringComparison.OrdinalIgnoreCase)
                ? "DOC_ID"
                : "HEADER_PK";

            childGroups.Add(new ChildGroupSpec
            {
                Key = groupKey,
                Label = ToDisplayLabel(childTbl.TableName),
                TargetTable = childTbl.TableName,
                ForeignKeyColumn = fkCol,
                ParentKeySource = parentKeySource,
                LineNoColumn = lineNoCol,
                ConstantColumns = childConstants,
                Required = true,
                Fields = childFields,
                RowRules = new List<DeclarativeRuleSpec>()
            });
        }

        var spec = new DocumentSchemaSpec
        {
            TargetSchema = normalizedSchema,
            SchemaVersion = schemaVersion,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName)
                ? ToDisplayLabel(normalizedSchema)
                : request.DisplayName.Trim(),
            Description = $"Draft extraction schema generated from DDL ({string.Join(", ", tables.Select(t => t.TableName))}). Review field keys, descriptions, and rules before enabling.",
            Maturity = "DRAFT",
            Enabled = true,
            ValidatorVersion = "2.0",
            Header = new HeaderSpec
            {
                TargetTable = headerTable.TableName,
                PrimaryKey = headerPk,
                IdempotencyColumn = idempotencyCol,
                ConstantColumns = constantColumns,
                Fields = headerFields,
                HeaderRules = new List<DeclarativeRuleSpec>()
            },
            ChildGroups = childGroups
        };

        return new DdlDraftGenerationResult
        {
            DraftSpec = spec,
            ExtractionJsonSchema = ExtractionJsonSchemaGenerator.Generate(spec),
            SampleOutputPreview = ExtractionJsonSchemaGenerator.GenerateSampleOutputPreview(spec),
            ParsedTables = tables.Select(t => t.TableName).ToList(),
            FilteredSystemColumns = filteredSystemCols,
            Notes = notes
        };
    }

    public static SpecValidationReport ValidateSpec(DocumentSchemaSpec spec, string? ddlSql = null)
    {
        var report = new SpecValidationReport();

        if (string.IsNullOrWhiteSpace(spec.TargetSchema))
        {
            report.Errors.Add("targetSchema is required.");
        }
        if (string.IsNullOrWhiteSpace(spec.SchemaVersion))
        {
            report.Errors.Add("schemaVersion is required.");
        }

        Dictionary<string, HashSet<string>>? ddlTableCols = null;
        if (!string.IsNullOrWhiteSpace(ddlSql))
        {
            try
            {
                var parsed = DdlSchemaParser.Parse(ddlSql);
                ddlTableCols = parsed.ToDictionary(
                    t => t.TableName,
                    t => t.Columns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                report.Errors.Add($"Failed to parse comparison DDL: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(spec.Header.TargetTable))
        {
            ValidateSqlId(spec.Header.TargetTable, "header.targetTable", report.Errors);
            if (ddlTableCols != null && !ddlTableCols.ContainsKey(spec.Header.TargetTable))
            {
                report.Errors.Add($"header.targetTable '{spec.Header.TargetTable}' does not exist in provided DDL.");
            }
        }

        var rootKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ValidateFields(spec.Header.Fields, "header", spec.Header.TargetTable, ddlTableCols, rootKeys, report);

        foreach (var group in spec.ChildGroups)
        {
            if (string.IsNullOrWhiteSpace(group.Key))
            {
                report.Errors.Add("Child group is missing 'key'.");
                continue;
            }
            if (!rootKeys.Add(group.Key))
            {
                report.Errors.Add($"Duplicate root key '{group.Key}'.");
            }
            if (!string.IsNullOrWhiteSpace(group.TargetTable))
            {
                ValidateSqlId(group.TargetTable, $"childGroups[{group.Key}].targetTable", report.Errors);
                if (ddlTableCols != null && !ddlTableCols.ContainsKey(group.TargetTable))
                {
                    report.Errors.Add($"Child table '{group.TargetTable}' does not exist in provided DDL.");
                }
            }
            if (!string.IsNullOrWhiteSpace(group.ForeignKeyColumn))
            {
                ValidateSqlId(group.ForeignKeyColumn, $"childGroups[{group.Key}].foreignKeyColumn", report.Errors);
                if (ddlTableCols != null && !string.IsNullOrWhiteSpace(group.TargetTable) &&
                    ddlTableCols.TryGetValue(group.TargetTable, out var cCols) &&
                    !cCols.Contains(group.ForeignKeyColumn))
                {
                    report.Errors.Add($"Foreign key column '{group.ForeignKeyColumn}' does not exist in table '{group.TargetTable}'.");
                }
            }

            var subKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ValidateFields(group.Fields, $"childGroups[{group.Key}]", group.TargetTable, ddlTableCols, subKeys, report);
        }

        if (spec.Header.Fields.Count == 0 && spec.ChildGroups.Count == 0)
        {
            report.Warnings.Add("Schema defines no header fields and no child groups.");
        }

        return report;
    }

    private static void ValidateFields(
        IReadOnlyList<FieldSpec> fields,
        string scope,
        string? targetTable,
        Dictionary<string, HashSet<string>>? ddlTableCols,
        HashSet<string> seenKeys,
        SpecValidationReport report)
    {
        foreach (var f in fields)
        {
            if (string.IsNullOrWhiteSpace(f.Key))
            {
                report.Errors.Add($"{scope}: field is missing 'key'.");
                continue;
            }

            if (!seenKeys.Add(f.Key))
            {
                report.Errors.Add($"{scope}: duplicate field key '{f.Key}'.");
            }

            var dt = (f.DataType ?? "string").Trim().ToLowerInvariant();
            if (!AllowedDataTypes.Contains(dt) && !dt.StartsWith("master_data:", StringComparison.Ordinal))
            {
                report.Errors.Add($"{scope}.{f.Key}: unsupported dataType '{f.DataType}'.");
            }

            if (dt == "enum" && (f.AllowedValues == null || f.AllowedValues.Count == 0))
            {
                report.Errors.Add($"{scope}.{f.Key}: enum field must define non-empty allowedValues.");
            }

            if (!string.IsNullOrWhiteSpace(f.Regex))
            {
                try { _ = new Regex(f.Regex); }
                catch (ArgumentException ex)
                {
                    report.Errors.Add($"{scope}.{f.Key}: invalid regex '{f.Regex}': {ex.Message}");
                }
            }

            if (!string.IsNullOrWhiteSpace(f.Column))
            {
                ValidateSqlId(f.Column, $"{scope}.{f.Key}.column", report.Errors);
                if (ddlTableCols != null && !string.IsNullOrWhiteSpace(targetTable) &&
                    ddlTableCols.TryGetValue(targetTable, out var cols) &&
                    !cols.Contains(f.Column))
                {
                    report.Errors.Add($"{scope}.{f.Key}: column '{f.Column}' does not exist in table '{targetTable}'.");
                }
            }

            if (!string.IsNullOrWhiteSpace(f.RawColumn))
            {
                ValidateSqlId(f.RawColumn, $"{scope}.{f.Key}.rawColumn", report.Errors);
                if (ddlTableCols != null && !string.IsNullOrWhiteSpace(targetTable) &&
                    ddlTableCols.TryGetValue(targetTable, out var cols) &&
                    !cols.Contains(f.RawColumn))
                {
                    report.Errors.Add($"{scope}.{f.Key}: rawColumn '{f.RawColumn}' does not exist in table '{targetTable}'.");
                }
            }
        }
    }

    private static void ValidateSqlId(string value, string context, List<string> errors)
    {
        if (!SafeIdentifierRegex.IsMatch(value.Trim()))
        {
            errors.Add($"Invalid SQL identifier '{value}' at {context}.");
        }
    }

    private static PrimaryKeySpec ResolvePrimaryKey(ParsedDdlTable table)
    {
        var pkCol = table.Columns.FirstOrDefault(c => c.IsPrimaryKey);
        if (pkCol == null)
        {
            return new PrimaryKeySpec { Column = "id", Strategy = "AUTO_INCREMENT" };
        }

        if (pkCol.IsAutoIncrement || (string.Equals(pkCol.Name, "id", StringComparison.OrdinalIgnoreCase) && pkCol.SqlType.Contains("INT")))
        {
            return new PrimaryKeySpec { Column = pkCol.Name, Strategy = "AUTO_INCREMENT" };
        }

        if (string.Equals(pkCol.Name, "doc_id", StringComparison.OrdinalIgnoreCase))
        {
            return new PrimaryKeySpec { Column = pkCol.Name, Strategy = "DOC_ID" };
        }

        return new PrimaryKeySpec
        {
            Column = pkCol.Name,
            Strategy = "FIELD",
            SourceFieldKey = ToCamelCase(pkCol.Name)
        };
    }

    private static HashSet<string> BuildHeaderExcludedCols(ParsedDdlTable table, PrimaryKeySpec pk, string? idempotencyCol)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (pk.Strategy is "AUTO_INCREMENT" or "DOC_ID")
        {
            excluded.Add(pk.Column);
        }
        if (!string.IsNullOrWhiteSpace(idempotencyCol))
        {
            excluded.Add(idempotencyCol);
        }
        return excluded;
    }

    private static List<FieldSpec> BuildFieldsFromColumns(
        ParsedDdlTable table,
        HashSet<string> excludedColumnNames,
        Dictionary<string, string> constantColumns,
        List<string> filteredSystemCols)
    {
        var rawColLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in table.Columns)
        {
            if (col.Name.EndsWith("_raw", StringComparison.OrdinalIgnoreCase))
            {
                var stem = col.Name[..^4];
                rawColLookup[stem] = col.Name;
            }
        }

        var consumedRawCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new List<FieldSpec>();

        foreach (var col in table.Columns)
        {
            if (excludedColumnNames.Contains(col.Name))
            {
                continue;
            }

            if (SystemColumnNames.Contains(col.Name))
            {
                filteredSystemCols.Add($"{table.TableName}.{col.Name}");
                if (col.Name.Contains("created", StringComparison.OrdinalIgnoreCase) &&
                    (col.Name.Contains("at", StringComparison.OrdinalIgnoreCase) || col.Name.Contains("time", StringComparison.OrdinalIgnoreCase) || col.Name.Contains("date", StringComparison.OrdinalIgnoreCase)))
                {
                    constantColumns[col.Name] = "$UTC_NOW";
                }
                else if (col.Name.Contains("data_source", StringComparison.OrdinalIgnoreCase) || col.Name.Contains("source_system", StringComparison.OrdinalIgnoreCase))
                {
                    constantColumns[col.Name] = "DOC_EXTRACT";
                }
                else if (col.Name.Contains("create_user", StringComparison.OrdinalIgnoreCase) || col.Name.Contains("created_by", StringComparison.OrdinalIgnoreCase))
                {
                    constantColumns[col.Name] = "SYSTEM_AI";
                }
                continue;
            }

            // Defer *_raw columns if a matching normalized column exists
            if (col.Name.EndsWith("_raw", StringComparison.OrdinalIgnoreCase))
            {
                var stem = col.Name[..^4];
                var hasNormalizedPartner = table.Columns.Any(other =>
                    !ReferenceEquals(other, col) &&
                    (string.Equals(other.Name, stem, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(other.Name, $"{stem}_kg", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(other.Name, $"{stem}_cm", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(other.Name, $"{stem}_c", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(other.Name, $"{stem}_unlocode", StringComparison.OrdinalIgnoreCase)));
                if (hasNormalizedPartner)
                {
                    consumedRawCols.Add(col.Name);
                    continue;
                }
            }

            var dataType = InferDataType(col.Name, col.SqlType);
            var cleanStem = StripUnitSuffix(col.Name);
            var key = ToCamelCase(cleanStem);

            string? pairedRawCol = null;
            if (rawColLookup.TryGetValue(cleanStem, out var rc))
            {
                pairedRawCol = rc;
                consumedRawCols.Add(rc);
            }
            else if (rawColLookup.TryGetValue(col.Name, out var rcExact))
            {
                pairedRawCol = rcExact;
                consumedRawCols.Add(rcExact);
            }

            fields.Add(new FieldSpec
            {
                Key = key,
                Label = ToDisplayLabel(cleanStem),
                Description = $"Extracted from source document and mapped to {table.TableName}.{col.Name}.",
                DataType = dataType,
                Required = col.IsNotNull,
                Column = col.Name,
                RawColumn = pairedRawCol
            });
        }

        return fields;
    }

    private static string InferDataType(string columnName, string sqlType)
    {
        var lower = columnName.ToLowerInvariant();
        var upperSql = sqlType.ToUpperInvariant();

        if (lower.EndsWith("_kg") || lower.Contains("weight") || lower.EndsWith("_wt"))
            return "weight_kg";
        if (lower.EndsWith("_cm") || lower.Contains("length") || lower.Contains("width") || lower.Contains("height") || lower.Contains("over_height") || lower.Contains("over_width") || lower.Contains("over_length"))
            return "dimension_cm";
        if (lower.Contains("flash_point") || lower.Contains("temp") || lower.EndsWith("_c"))
            return "temperature_c";
        if (lower.Contains("unlocode") || lower.Contains("port_of_") || lower is "pol" or "pod" or "pol_code" or "pod_code")
            return "master_data:ports";
        if (lower.Contains("iso_type") || lower.Contains("container_type"))
            return "master_data:container_types";
        if (upperSql.StartsWith("DATE") || lower.EndsWith("_date") || lower.EndsWith("_dt"))
            return "date";
        if (upperSql.StartsWith("INT") || upperSql.StartsWith("BIGINT") || upperSql.StartsWith("SMALLINT") ||
            upperSql.StartsWith("DECIMAL") || upperSql.StartsWith("NUMERIC") || upperSql.StartsWith("REAL") ||
            upperSql.StartsWith("FLOAT") || upperSql.StartsWith("DOUBLE"))
            return "number";

        return "string";
    }

    private static string StripUnitSuffix(string colName)
    {
        foreach (var suffix in new[] { "_kg", "_cm", "_unlocode", "_c" })
        {
            if (colName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && colName.Length > suffix.Length + 1)
            {
                return colName[..^suffix.Length];
            }
        }
        return colName;
    }

    private static string ToCamelCase(string input)
    {
        var tokens = Regex.Split(input.Trim(), @"[^A-Za-z0-9]+")
            .Where(t => !string.IsNullOrEmpty(t))
            .ToList();
        if (tokens.Count == 0) return "field";

        var sb = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i].ToLowerInvariant();
            if (i == 0)
            {
                sb.Append(token);
            }
            else
            {
                sb.Append(char.ToUpperInvariant(token[0]));
                if (token.Length > 1) sb.Append(token[1..]);
            }
        }
        return sb.ToString();
    }

    private static string ToDisplayLabel(string input)
    {
        var tokens = Regex.Split(input.Trim(), @"[^A-Za-z0-9]+")
            .Where(t => !string.IsNullOrEmpty(t))
            .Select(t => char.ToUpperInvariant(t[0]) + (t.Length > 1 ? t[1..].ToLowerInvariant() : ""));
        return string.Join(" ", tokens);
    }
}
