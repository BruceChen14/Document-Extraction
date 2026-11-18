using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Interfaces;

public interface IDocumentRepository
{
    Task<Document?> GetByIdAsync(string docId, bool includeDetails = false, CancellationToken cancellationToken = default);
    Task<Document?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default);
    Task<List<Document>> QueryDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default);
    Task<int> CountDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, CancellationToken cancellationToken = default);
    Task AddAsync(Document document, CancellationToken cancellationToken = default);
    Task UpdateAsync(Document document, CancellationToken cancellationToken = default);
    Task AddEventAsync(DocumentEvent docEvent, CancellationToken cancellationToken = default);
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
