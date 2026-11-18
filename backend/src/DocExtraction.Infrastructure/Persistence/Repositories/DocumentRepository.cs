using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence.Repositories;

public class DocumentRepository : IDocumentRepository
{
    private readonly DocEngineDbContext _context;

    public DocumentRepository(DocEngineDbContext context)
    {
        _context = context;
    }

    public async Task<Document?> GetByIdAsync(string docId, bool includeDetails = false, CancellationToken cancellationToken = default)
    {
        var query = _context.Documents.AsQueryable();

        if (includeDetails)
        {
            query = query
                .Include(d => d.Events.OrderBy(e => e.CreatedAt))
                .Include(d => d.ReviewAudits.OrderBy(a => a.CreatedAt))
                .Include(d => d.OutboxMessages.OrderBy(o => o.CreatedAt))
                .Include(d => d.Attachments);
        }

        return await query.FirstOrDefaultAsync(d => d.DocId == docId, cancellationToken);
    }

    public async Task<Document?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        return await _context.Documents
            .FirstOrDefaultAsync(d => d.IdempotencyKey == idempotencyKey, cancellationToken);
    }

    public async Task<List<Document>> QueryDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var query = _context.Documents.AsNoTracking().AsQueryable();

        if (status.HasValue)
        {
            query = query.Where(d => d.Status == status.Value);
        }

        if (sourceType.HasValue)
        {
            query = query.Where(d => d.SourceType == sourceType.Value);
        }

        if (!string.IsNullOrWhiteSpace(targetSchema))
        {
            query = query.Where(d => d.TargetSchema == targetSchema);
        }

        return await query
            .OrderByDescending(d => d.ReceivedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, CancellationToken cancellationToken = default)
    {
        var query = _context.Documents.AsQueryable();

        if (status.HasValue)
        {
            query = query.Where(d => d.Status == status.Value);
        }

        if (sourceType.HasValue)
        {
            query = query.Where(d => d.SourceType == sourceType.Value);
        }

        if (!string.IsNullOrWhiteSpace(targetSchema))
        {
            query = query.Where(d => d.TargetSchema == targetSchema);
        }

        return await query.CountAsync(cancellationToken);
    }

    public async Task AddAsync(Document document, CancellationToken cancellationToken = default)
    {
        await _context.Documents.AddAsync(document, cancellationToken);
    }

    public Task UpdateAsync(Document document, CancellationToken cancellationToken = default)
    {
        _context.Documents.Update(document);
        return Task.CompletedTask;
    }

    public async Task AddEventAsync(DocumentEvent docEvent, CancellationToken cancellationToken = default)
    {
        await _context.DocumentEvents.AddAsync(docEvent, cancellationToken);
    }

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return await _context.SaveChangesAsync(cancellationToken);
    }
}
