using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// Routes Outbox messages to DatabaseTableOutputAdapter and/or File/HTTP adapters
/// according to OutputOptions.Mode and OutputOptions.EnableDatabaseProjection.
/// </summary>
public sealed class CompositeOutputRouter : IOutputRouter
{
    private readonly OutputOptions _options;
    private readonly DatabaseTableOutputAdapter _dbAdapter;
    private readonly IDocumentOutputAdapter? _externalAdapter;

    public string AdapterName
    {
        get
        {
            var names = new List<string>();
            if (ShouldRunDatabase()) names.Add(_dbAdapter.AdapterName);
            if (ShouldRunExternal() && _externalAdapter != null) names.Add(_externalAdapter.AdapterName);
            return names.Count > 0 ? string.Join("+", names) : "NONE";
        }
    }

    public CompositeOutputRouter(
        OutputOptions options,
        DatabaseTableOutputAdapter dbAdapter,
        IDocumentOutputAdapter? externalAdapter = null)
    {
        _options = options;
        _dbAdapter = dbAdapter;
        _externalAdapter = externalAdapter;
    }

    public async Task<OutputResult> SendAsync(
        string dispatchKey,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        var destinations = new List<string>();
        int? lastHttpStatus = null;

        if (ShouldRunDatabase())
        {
            var dbRes = await _dbAdapter.SendAsync(dispatchKey, payloadJson, cancellationToken);
            if (!dbRes.Success)
            {
                return dbRes;
            }
            if (!string.IsNullOrWhiteSpace(dbRes.Destination))
            {
                destinations.Add(dbRes.Destination);
            }
        }

        if (ShouldRunExternal() && _externalAdapter != null)
        {
            var extRes = await _externalAdapter.SendAsync(dispatchKey, payloadJson, cancellationToken);
            if (!extRes.Success)
            {
                return extRes;
            }
            if (!string.IsNullOrWhiteSpace(extRes.Destination))
            {
                destinations.Add(extRes.Destination);
            }
            lastHttpStatus = extRes.HttpStatusCode;
        }

        // Preserve exact destination string when only a single adapter ran (e.g. V1 FileOutputAdapter path checks)
        var combinedDest = destinations.Count == 1
            ? destinations[0]
            : string.Join(" | ", destinations);

        return OutputResult.Ok(combinedDest, lastHttpStatus);
    }

    private bool ShouldRunDatabase()
    {
        var mode = (_options.Mode ?? "").Trim().ToUpperInvariant();
        return _options.EnableDatabaseProjection || mode.Contains("DATABASE", StringComparison.Ordinal);
    }

    private bool ShouldRunExternal()
    {
        var mode = (_options.Mode ?? "").Trim().ToUpperInvariant();
        return mode is "FILE" or "HTTP" or "FILE_AND_DATABASE" or "HTTP_AND_DATABASE";
    }
}
