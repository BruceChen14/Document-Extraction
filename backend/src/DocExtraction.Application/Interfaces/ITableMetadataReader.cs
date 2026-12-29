namespace DocExtraction.Application.Interfaces;

public sealed class DatabaseTableColumnInfo
{
    public string Name { get; init; } = string.Empty;
    public string SqlType { get; init; } = "TEXT";
    public bool NotNull { get; init; }
    public bool IsPrimaryKey { get; init; }
    public int Ordinal { get; init; }
}

public interface ITableMetadataReader
{
    Task<IReadOnlyList<DatabaseTableColumnInfo>> GetTableColumnsAsync(
        string tableName,
        CancellationToken cancellationToken = default);

    Task<List<Dictionary<string, object?>>> QueryHeaderRowsAsync(
        string tableName,
        string pkColumn,
        object pkValue,
        CancellationToken cancellationToken = default);

    Task<List<Dictionary<string, object?>>> QueryChildRowsAsync(
        string tableName,
        string fkColumn,
        object fkValue,
        string? orderByColumn = null,
        CancellationToken cancellationToken = default);
}
