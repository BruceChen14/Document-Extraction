using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Interfaces;

public interface IMetricsRepository
{
    Task<List<Document>> GetDocumentsForMetricsAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        string? targetSchema = null,
        CancellationToken cancellationToken = default);
}
