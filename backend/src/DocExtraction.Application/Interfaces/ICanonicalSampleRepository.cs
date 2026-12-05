using DocExtraction.Domain.Entities;

namespace DocExtraction.Application.Interfaces;

public interface ICanonicalSampleRepository
{
    Task<List<CanonicalSample>> GetActiveSamplesAsync(
        string targetSchema,
        string schemaVersion,
        string? sourceType,
        int limit,
        CancellationToken cancellationToken = default);

    Task<List<CanonicalSample>> ListAsync(
        string? targetSchema = null,
        string? schemaVersion = null,
        CancellationToken cancellationToken = default);

    Task<CanonicalSample?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> ExistsByNameAsync(string targetSchema, string schemaVersion, string sampleName, CancellationToken cancellationToken = default);
    Task AddAsync(CanonicalSample sample, CancellationToken cancellationToken = default);
    Task SaveChangesAsync(CancellationToken cancellationToken = default);
}
