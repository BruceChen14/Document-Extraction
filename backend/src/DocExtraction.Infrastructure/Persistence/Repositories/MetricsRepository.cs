using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence.Repositories;

public class MetricsRepository : IMetricsRepository
{
    private readonly DocEngineDbContext _context;

    public MetricsRepository(DocEngineDbContext context)
    {
        _context = context;
    }

    public async Task<List<Document>> GetDocumentsForMetricsAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        string? targetSchema = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Documents
            .AsNoTracking()
            .Include(d => d.Events)
            .Include(d => d.ReviewAudits)
            .Include(d => d.OutboxMessages)
            .AsSplitQuery()
            .AsQueryable();

        if (fromUtc.HasValue)
        {
            query = query.Where(d => d.ReceivedAt >= fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            query = query.Where(d => d.ReceivedAt <= toUtc.Value);
        }

        if (!string.IsNullOrWhiteSpace(targetSchema))
        {
            query = query.Where(d => d.TargetSchema == targetSchema);
        }

        return await query
            .OrderByDescending(d => d.ReceivedAt)
            .ToListAsync(cancellationToken);
    }
}
