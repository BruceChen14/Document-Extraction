using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence.Repositories;

public class CanonicalSampleRepository : ICanonicalSampleRepository
{
    private readonly DocEngineDbContext _context;

    public CanonicalSampleRepository(DocEngineDbContext context)
    {
        _context = context;
    }

    public async Task<List<CanonicalSample>> GetActiveSamplesAsync(
        string targetSchema,
        string schemaVersion,
        string? sourceType,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return new List<CanonicalSample>();
        }

        var active = await _context.CanonicalSamples
            .AsNoTracking()
            .Where(s => s.TargetSchema == targetSchema &&
                        s.SchemaVersion == schemaVersion &&
                        s.IsActive)
            .OrderBy(s => s.DisplayOrder)
            .ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

        // Spec 5.3: matching source_type prioritized first, then source_type == null fallback
        var matchingSource = string.IsNullOrWhiteSpace(sourceType)
            ? new List<CanonicalSample>()
            : active.Where(s => string.Equals(s.SourceType, sourceType, StringComparison.OrdinalIgnoreCase)).ToList();

        var sourceAgnostic = active.Where(s => string.IsNullOrWhiteSpace(s.SourceType)).ToList();

        var selected = new List<CanonicalSample>(limit);
        selected.AddRange(matchingSource.Take(limit));
        if (selected.Count < limit)
        {
            selected.AddRange(sourceAgnostic.Take(limit - selected.Count));
        }

        return selected;
    }

    public async Task<List<CanonicalSample>> ListAsync(
        string? targetSchema = null,
        string? schemaVersion = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.CanonicalSamples.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(targetSchema))
        {
            query = query.Where(s => s.TargetSchema == targetSchema);
        }

        if (!string.IsNullOrWhiteSpace(schemaVersion))
        {
            query = query.Where(s => s.SchemaVersion == schemaVersion);
        }

        return await query
            .OrderBy(s => s.DisplayOrder)
            .ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<CanonicalSample?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _context.CanonicalSamples.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
    }

    public async Task<bool> ExistsByNameAsync(string targetSchema, string schemaVersion, string sampleName, CancellationToken cancellationToken = default)
    {
        return await _context.CanonicalSamples.AnyAsync(
            s => s.TargetSchema == targetSchema && s.SchemaVersion == schemaVersion && s.SampleName == sampleName,
            cancellationToken);
    }

    public async Task AddAsync(CanonicalSample sample, CancellationToken cancellationToken = default)
    {
        await _context.CanonicalSamples.AddAsync(sample, cancellationToken);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await _context.SaveChangesAsync(cancellationToken);
    }
}
