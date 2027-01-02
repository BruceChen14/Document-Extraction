using System.Text.Json;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Interfaces;

public interface IProjectionLinkRepository
{
    Task<ProjectionLink?> GetAsync(
        string docId,
        string targetSchema,
        string targetTable,
        CancellationToken cancellationToken = default);

    Task<List<ProjectionLink>> GetByDocIdsAsync(
        IEnumerable<string> docIds,
        CancellationToken cancellationToken = default);

    Task UpsertAsync(
        string docId,
        string targetSchema,
        string targetTable,
        string targetPkJson,
        CancellationToken cancellationToken = default);
}

public sealed class TableProjectionContext
{
    public required string DocId { get; init; }
    public required string DispatchKey { get; init; }
    public required string TargetSchema { get; init; }
    public required string SchemaVersion { get; init; }
    public required DocumentSchemaSpec Spec { get; init; }
    public required string PayloadJson { get; init; }
    public required JsonElement DataElement { get; init; }
}

public sealed class TableProjectionResult
{
    public bool Success { get; init; }
    public string? Destination { get; init; }
    public object? HeaderPrimaryKey { get; init; }
    public int ChildRowsWritten { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    public static TableProjectionResult Ok(string destination, object? headerPk, int childRowsWritten) => new()
    {
        Success = true,
        Destination = destination,
        HeaderPrimaryKey = headerPk,
        ChildRowsWritten = childRowsWritten
    };

    public static TableProjectionResult Fail(string errorCode, string errorMessage) => new()
    {
        Success = false,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage
    };
}

/// <summary>
/// Projects normalized Final JSON into schema-specific business DB tables.
/// GenericTableProjectionHandler handles standard 1-header + N-child table schemas via spec.json.
/// Complex schemas can register a custom plugin keyed by spec.ProjectionPlugin.
/// </summary>
public interface ITableProjectionHandler
{
    string PluginKey { get; }
    Task<TableProjectionResult> ProjectAsync(TableProjectionContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// Outbox output router that coordinates File / HTTP / DatabaseTable adapters.
/// Implements IDocumentOutputAdapter for seamless V1 OutboxDispatcherService compatibility.
/// </summary>
public interface IOutputRouter : IDocumentOutputAdapter
{
}
