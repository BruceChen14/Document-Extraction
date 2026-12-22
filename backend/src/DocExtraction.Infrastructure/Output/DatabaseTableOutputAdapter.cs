using System.Text.Json;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// Outbox adapter that resolves the document's SchemaSpec and dispatches projection to either
/// a schema-specific ITableProjectionHandler plugin or GenericTableProjectionHandler.
/// </summary>
public sealed class DatabaseTableOutputAdapter : IDocumentOutputAdapter
{
    private readonly ISchemaRegistry _schemaRegistry;
    private readonly Dictionary<string, ITableProjectionHandler> _handlers;

    public string AdapterName => "DATABASE";

    public DatabaseTableOutputAdapter(
        ISchemaRegistry schemaRegistry,
        IEnumerable<ITableProjectionHandler> handlers)
    {
        _schemaRegistry = schemaRegistry;
        _handlers = handlers.ToDictionary(h => h.PluginKey, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<OutputResult> SendAsync(
        string dispatchKey,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var payloadDoc = JsonDocument.Parse(payloadJson);
            var root = payloadDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var dataEl) ||
                dataEl.ValueKind != JsonValueKind.Object)
            {
                return OutputResult.Fail("DB_PROJECTION_INVALID_PAYLOAD", "Final JSON payload is missing 'data' object.");
            }

            var docId = ExtractDocIdFromDispatchKey(dispatchKey);
            var targetSchema = root.TryGetProperty("schema", out var schEl) && schEl.ValueKind == JsonValueKind.String
                ? schEl.GetString() ?? ""
                : ExtractSchemaFromDispatchKey(dispatchKey);
            var schemaVersion = root.TryGetProperty("schemaVersion", out var verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString() ?? "1.0"
                : "1.0";

            var spec = _schemaRegistry.GetSpec(targetSchema, schemaVersion) ?? _schemaRegistry.GetSpec(targetSchema);
            if (spec == null)
            {
                return OutputResult.Fail("DB_PROJECTION_SCHEMA_NOT_FOUND", $"Schema '{targetSchema}' not found in Schema Registry.");
            }

            var pluginKey = string.IsNullOrWhiteSpace(spec.ProjectionPlugin)
                ? GenericTableProjectionHandler.Key
                : spec.ProjectionPlugin.Trim();

            if (!_handlers.TryGetValue(pluginKey, out var handler))
            {
                return OutputResult.Fail(
                    "DB_PROJECTION_PLUGIN_NOT_FOUND",
                    $"Table projection handler plugin '{pluginKey}' is not registered for schema '{targetSchema}'.");
            }

            var ctx = new TableProjectionContext
            {
                DocId = docId,
                DispatchKey = dispatchKey,
                TargetSchema = spec.TargetSchema,
                SchemaVersion = spec.SchemaVersion,
                Spec = spec,
                PayloadJson = payloadJson,
                DataElement = dataEl
            };

            var result = await handler.ProjectAsync(ctx, cancellationToken);
            if (!result.Success)
            {
                return OutputResult.Fail(
                    result.ErrorCode ?? "DB_PROJECTION_FAILED",
                    result.ErrorMessage ?? "Database table projection failed.");
            }

            return OutputResult.Ok(result.Destination ?? $"db://{spec.Header.TargetTable}");
        }
        catch (Exception ex)
        {
            return OutputResult.Fail("DB_PROJECTION_FAILED", ex.Message);
        }
    }

    private static string ExtractDocIdFromDispatchKey(string dispatchKey)
    {
        if (string.IsNullOrWhiteSpace(dispatchKey)) return "";
        var idx = dispatchKey.IndexOf(':');
        return idx > 0 ? dispatchKey[..idx] : dispatchKey;
    }

    private static string ExtractSchemaFromDispatchKey(string dispatchKey)
    {
        if (string.IsNullOrWhiteSpace(dispatchKey)) return "";
        var parts = dispatchKey.Split(':');
        return parts.Length >= 2 ? parts[1] : "";
    }
}
