using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DocExtraction.Infrastructure.Persistence.Repositories;

public class OutboxRepository : IOutboxRepository
{
    private readonly DocEngineDbContext _context;

    public OutboxRepository(DocEngineDbContext context)
    {
        _context = context;
    }

    public async Task AddAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        await _context.OutboxMessages.AddAsync(message, cancellationToken);
    }

    public async Task<OutboxMessage?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        return await _context.OutboxMessages
            .FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
    }

    public async Task<OutboxMessage?> GetByDispatchKeyAsync(string dispatchKey, CancellationToken cancellationToken = default)
    {
        return await _context.OutboxMessages
            .FirstOrDefaultAsync(m => m.DispatchKey == dispatchKey, cancellationToken);
    }

    public async Task<List<OutboxMessage>> GetDueMessagesAsync(
        DateTime utcNow,
        int maxCount = 20,
        CancellationToken cancellationToken = default)
    {
        return await _context.OutboxMessages
            .Where(m =>
                (m.Status == OutboxStatus.PENDING || m.Status == OutboxStatus.RETRY_WAIT) &&
                m.NextRetryAt <= utcNow)
            .OrderBy(m => m.NextRetryAt)
            .ThenBy(m => m.Id)
            .Take(maxCount)
            .ToListAsync(cancellationToken);
    }

    public async Task<List<OutboxMessage>> QueryAsync(
        string? docId = null,
        OutboxStatus? status = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var query = _context.OutboxMessages.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(docId))
        {
            query = query.Where(m => m.DocId == docId);
        }

        if (status.HasValue)
        {
            query = query.Where(m => m.Status == status.Value);
        }

        return await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountAsync(
        string? docId = null,
        OutboxStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.OutboxMessages.AsQueryable();

        if (!string.IsNullOrWhiteSpace(docId))
        {
            query = query.Where(m => m.DocId == docId);
        }

        if (status.HasValue)
        {
            query = query.Where(m => m.Status == status.Value);
        }

        return await query.CountAsync(cancellationToken);
    }

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return await _context.SaveChangesAsync(cancellationToken);
    }
}
