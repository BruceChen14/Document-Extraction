using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Interfaces;

public interface IOutboxRepository
{
    Task AddAsync(OutboxMessage message, CancellationToken cancellationToken = default);
    Task<OutboxMessage?> GetByIdAsync(long id, CancellationToken cancellationToken = default);
    Task<OutboxMessage?> GetByDispatchKeyAsync(string dispatchKey, CancellationToken cancellationToken = default);
    Task<List<OutboxMessage>> GetDueMessagesAsync(DateTime utcNow, int maxCount = 20, CancellationToken cancellationToken = default);
    Task<List<OutboxMessage>> QueryAsync(string? docId = null, OutboxStatus? status = null, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default);
    Task<int> CountAsync(string? docId = null, OutboxStatus? status = null, CancellationToken cancellationToken = default);
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
