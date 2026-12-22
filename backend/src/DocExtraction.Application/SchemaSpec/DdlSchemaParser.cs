using System.Text.RegularExpressions;

namespace DocExtraction.Application.SchemaSpec;

public sealed class ParsedDdlColumn
{
    public string Name { get; set; } = string.Empty;
    public string SqlType { get; set; } = "TEXT";
    public bool IsNotNull { get; set; }
    public bool IsPrimaryKey { get; set; }
    public bool IsAutoIncrement { get; set; }
    public string? ReferencesTable { get; set; }
    public string? ReferencesColumn { get; set; }
}

public sealed class ParsedDdlForeignKey
{
    public string ColumnName { get; set; } = string.Empty;
    public string ReferencedTable { get; set; } = string.Empty;
    public string ReferencedColumn { get; set; } = string.Empty;
}

public sealed class ParsedDdlTable
{
    public string TableName { get; set; } = string.Empty;
    public List<ParsedDdlColumn> Columns { get; set; } = new();
    public List<string> PrimaryKeyColumns { get; set; } = new();
    public List<ParsedDdlForeignKey> ForeignKeys { get; set; } = new();
}

/// <summary>
/// Parses one or more CREATE TABLE DDL statements (SQLite / SQL Server / PostgreSQL / MySQL)
/// into structured table, column, primary key, and foreign key metadata.
/// </summary>
public static class DdlSchemaParser
{
    private static readonly Regex BlockCommentRegex = new(@"/\*[\s\S]*?\*/", RegexOptions.Compiled);
    private static readonly Regex LineCommentRegex = new(@"--[^\r\n]*", RegexOptions.Compiled);
    private static readonly Regex CreateTableHeaderRegex = new(
        @"CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?<table>(?:[\[\""`]?[A-Za-z_][A-Za-z0-9_]*[\]\""`]?\.)?[\[\""`]?[A-Za-z_][A-Za-z0-9_]*[\]\""`]?)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TablePrimaryKeyRegex = new(
        @"^(?:CONSTRAINT\s+\S+\s+)?PRIMARY\s+KEY\s*\((?<cols>[^)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TableForeignKeyRegex = new(
        @"^(?:CONSTRAINT\s+\S+\s+)?FOREIGN\s+KEY\s*\((?<col>[^)]+)\)\s+REFERENCES\s+(?<refTbl>[^\s(]+)\s*\((?<refCol>[^)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InlineReferencesRegex = new(
        @"REFERENCES\s+(?<refTbl>[^\s(]+)\s*(?:\((?<refCol>[^)]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<ParsedDdlTable> Parse(string ddlSql)
    {
        if (string.IsNullOrWhiteSpace(ddlSql))
        {
            throw new ArgumentException("DDL SQL text is required.", nameof(ddlSql));
        }

        var cleaned = BlockCommentRegex.Replace(ddlSql, " ");
        cleaned = LineCommentRegex.Replace(cleaned, " ");

        var tables = new List<ParsedDdlTable>();
        var matches = CreateTableHeaderRegex.Matches(cleaned);

        foreach (Match match in matches)
        {
            var rawTableName = match.Groups["table"].Value;
            var openParenIndex = match.Index + match.Length - 1;
            var closeParenIndex = FindMatchingParen(cleaned, openParenIndex);
            if (closeParenIndex < 0)
            {
                throw new FormatException($"Unbalanced parentheses in CREATE TABLE '{rawTableName}'.");
            }

            var body = cleaned.Substring(openParenIndex + 1, closeParenIndex - openParenIndex - 1);
            var table = new ParsedDdlTable
            {
                TableName = StripQuotesAndSchema(rawTableName)
            };

            foreach (var rawPart in SplitTopLevelCommas(body))
            {
                var clause = rawPart.Trim();
                if (string.IsNullOrWhiteSpace(clause)) continue;

                // Table-level PRIMARY KEY
                var pkMatch = TablePrimaryKeyRegex.Match(clause);
                if (pkMatch.Success)
                {
                    foreach (var c in pkMatch.Groups["cols"].Value.Split(','))
                    {
                        var colName = StripQuotesAndSchema(c.Trim().Split(' ')[0]);
                        if (!string.IsNullOrWhiteSpace(colName) && !table.PrimaryKeyColumns.Contains(colName, StringComparer.OrdinalIgnoreCase))
                        {
                            table.PrimaryKeyColumns.Add(colName);
                        }
                    }
                    continue;
                }

                // Table-level FOREIGN KEY
                var fkMatch = TableForeignKeyRegex.Match(clause);
                if (fkMatch.Success)
                {
                    var fkCol = StripQuotesAndSchema(fkMatch.Groups["col"].Value.Split(',')[0].Trim());
                    var refTbl = StripQuotesAndSchema(fkMatch.Groups["refTbl"].Value.Trim());
                    var refCol = StripQuotesAndSchema(fkMatch.Groups["refCol"].Value.Split(',')[0].Trim());
                    table.ForeignKeys.Add(new ParsedDdlForeignKey
                    {
                        ColumnName = fkCol,
                        ReferencedTable = refTbl,
                        ReferencedColumn = refCol
                    });
                    continue;
                }

                // Skip non-column table constraints (UNIQUE, CHECK, INDEX, KEY, CONSTRAINT ...)
                if (Regex.IsMatch(clause, @"^(CONSTRAINT|UNIQUE|CHECK|INDEX|KEY)\b", RegexOptions.IgnoreCase))
                {
                    continue;
                }

                var column = ParseColumnDefinition(clause);
                if (column != null)
                {
                    table.Columns.Add(column);
                    if (column.IsPrimaryKey && !table.PrimaryKeyColumns.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        table.PrimaryKeyColumns.Add(column.Name);
                    }
                    if (!string.IsNullOrWhiteSpace(column.ReferencesTable))
                    {
                        table.ForeignKeys.Add(new ParsedDdlForeignKey
                        {
                            ColumnName = column.Name,
                            ReferencedTable = column.ReferencesTable,
                            ReferencedColumn = column.ReferencesColumn ?? "id"
                        });
                    }
                }
            }

            // Sync table-level PK & FK back onto columns
            foreach (var col in table.Columns)
            {
                if (table.PrimaryKeyColumns.Contains(col.Name, StringComparer.OrdinalIgnoreCase))
                {
                    col.IsPrimaryKey = true;
                }
                var fk = table.ForeignKeys.FirstOrDefault(f => string.Equals(f.ColumnName, col.Name, StringComparison.OrdinalIgnoreCase));
                if (fk != null)
                {
                    col.ReferencesTable = fk.ReferencedTable;
                    col.ReferencesColumn = fk.ReferencedColumn;
                }
            }

            tables.Add(table);
        }

        if (tables.Count == 0)
        {
            throw new FormatException("No valid CREATE TABLE statement was found in the provided DDL.");
        }

        return tables;
    }

    private static ParsedDdlColumn? ParseColumnDefinition(string clause)
    {
        var match = Regex.Match(
            clause,
            @"^(?<name>[\[\""`]?[A-Za-z_][A-Za-z0-9_]*[\]\""`]?)\s+(?<type>[A-Za-z][A-Za-z0-9_]*(?:\s*\([^)]*\))?(?:\s+PRECISION)?)(?<rest>.*)$",
            RegexOptions.IgnoreCase);

        if (!match.Success) return null;

        var name = StripQuotesAndSchema(match.Groups["name"].Value);
        var sqlType = match.Groups["type"].Value.Trim().ToUpperInvariant();
        var rest = match.Groups["rest"].Value;

        var isPk = Regex.IsMatch(rest, @"\bPRIMARY\s+KEY\b", RegexOptions.IgnoreCase);
        var isNotNull = isPk || Regex.IsMatch(rest, @"\bNOT\s+NULL\b", RegexOptions.IgnoreCase);
        var isAutoInc = Regex.IsMatch(rest, @"\b(AUTOINCREMENT|AUTO_INCREMENT|IDENTITY\s*\([^)]*\)|IDENTITY|GENERATED\s+ALWAYS\s+AS\s+IDENTITY)\b", RegexOptions.IgnoreCase)
            || sqlType is "SERIAL" or "BIGSERIAL" or "SMALLSERIAL";

        string? refTbl = null;
        string? refCol = null;
        var refMatch = InlineReferencesRegex.Match(rest);
        if (refMatch.Success)
        {
            refTbl = StripQuotesAndSchema(refMatch.Groups["refTbl"].Value);
            refCol = refMatch.Groups["refCol"].Success ? StripQuotesAndSchema(refMatch.Groups["refCol"].Value) : "id";
        }

        return new ParsedDdlColumn
        {
            Name = name,
            SqlType = sqlType,
            IsNotNull = isNotNull,
            IsPrimaryKey = isPk,
            IsAutoIncrement = isAutoInc,
            ReferencesTable = refTbl,
            ReferencesColumn = refCol
        };
    }

    private static int FindMatchingParen(string text, int openIndex)
    {
        int depth = 0;
        bool inSingleQuote = false;
        for (int i = openIndex; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\'')
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }
            if (inSingleQuote) continue;

            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> SplitTopLevelCommas(string body)
    {
        var parts = new List<string>();
        int depth = 0;
        bool inSingleQuote = false;
        int start = 0;

        for (int i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\'')
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }
            if (inSingleQuote) continue;

            if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0)
            {
                parts.Add(body.Substring(start, i - start));
                start = i + 1;
            }
        }

        if (start < body.Length)
        {
            parts.Add(body[start..]);
        }

        return parts;
    }

    private static string StripQuotesAndSchema(string raw)
    {
        var trimmed = raw.Trim();
        var dotIdx = trimmed.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < trimmed.Length - 1)
        {
            trimmed = trimmed[(dotIdx + 1)..];
        }
        return trimmed.Trim('[', ']', '"', '`', ' ');
    }
}
