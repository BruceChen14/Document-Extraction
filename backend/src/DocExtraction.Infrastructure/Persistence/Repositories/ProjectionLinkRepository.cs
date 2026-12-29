using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence.Repositories;

public sealed class ProjectionLinkRepository : IProjectionLinkRepository
{
    private readonly DocEngineDbContext _context;

    public ProjectionLinkRepository(DocEngineDbContext context)
    {
        _context = context;
    }

    public async Task<ProjectionLink?> GetAsync(
        string docId,
        string targetSchema,
        string targetTable,
        CancellationToken cancellationToken = default)
    {
        return await _context.ProjectionLinks
            .AsNoTracking()
            .FirstOrDefaultAsync(
                p => p.DocId == docId && p.TargetSchema == targetSchema && p.TargetTable == targetTable,
                cancellationToken);
    }

    public async Task<List<ProjectionLink>> GetByDocIdsAsync(
        IEnumerable<string> docIds,
        CancellationToken cancellationToken = default)
    {
        var ids = docIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            return new List<ProjectionLink>();
        }

        return await _context.ProjectionLinks
            .AsNoTracking()
            .Where(p => ids.Contains(p.DocId))
            .ToListAsync(cancellationToken);
    }

    public async Task UpsertAsync(
        string docId,
        string targetSchema,
        string targetTable,
        string targetPkJson,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var existing = await _context.ProjectionLinks
            .FirstOrDefaultAsync(
                p => p.DocId == docId && p.TargetSchema == targetSchema && p.TargetTable == targetTable,
                cancellationToken);

        if (existing != null)
        {
            existing.TargetPkJson = targetPkJson;
            existing.UpdatedAt = now;
        }
        else
        {
            await _context.ProjectionLinks.AddAsync(new ProjectionLink
            {
                DocId = docId,
                TargetSchema = targetSchema,
                TargetTable = targetTable,
                TargetPkJson = targetPkJson,
                ProjectedAt = now,
                UpdatedAt = now
            }, cancellationToken);
        }

        await _context.SaveChangesAsync(cancellationToken);
    }
}
