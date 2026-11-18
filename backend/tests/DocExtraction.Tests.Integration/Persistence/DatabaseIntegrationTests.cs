using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Infrastructure.Persistence;
using DocExtraction.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DocExtraction.Tests.Integration.Persistence;

public class DatabaseIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DocEngineDbContext _context;
    private readonly DocumentRepository _repository;

    public DatabaseIntegrationTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<DocEngineDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new DocEngineDbContext(options);
        _context.Database.EnsureCreated();

        _repository = new DocumentRepository(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Initialize_ShouldCreateAllTablesSuccessfully()
    {
        await DbInitializer.InitializeAsync(_context);

        // Verify tables exist by performing a count query
        var docCount = await _context.Documents.CountAsync();
        var sampleCount = await _context.CanonicalSamples.CountAsync();
        var eventCount = await _context.DocumentEvents.CountAsync();
        var auditCount = await _context.ReviewAudits.CountAsync();
        var outboxCount = await _context.OutboxMessages.CountAsync();

        Assert.Equal(0, docCount);
        Assert.Equal(0, sampleCount);
        Assert.Equal(0, eventCount);
        Assert.Equal(0, auditCount);
        Assert.Equal(0, outboxCount);
    }

    [Fact]
    public async Task AddDocument_AndQueryByIdempotencyKey_ShouldWork()
    {
        var doc = new Document
        {
            DocId = "DOC-20261118-001",
            IdempotencyKey = "upload:abcdef123456",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            OriginalFilename = "test.pdf",
            Sha256 = "abcdef123456",
            RawFilePath = "raw/test.pdf"
        };

        var docEvent = new DocumentEvent
        {
            DocId = doc.DocId,
            EventType = "DOCUMENT_RECEIVED",
            ToStatus = DocumentStatus.RECEIVED.ToString(),
            CreatedAt = DateTime.UtcNow
        };
        doc.Events.Add(docEvent);

        await _repository.AddAsync(doc);
        await _repository.SaveChangesAsync();

        var retrieved = await _repository.GetByIdempotencyKeyAsync("upload:abcdef123456");
        Assert.NotNull(retrieved);
        Assert.Equal("DOC-20261118-001", retrieved.DocId);
        Assert.Equal(DocumentStatus.RECEIVED, retrieved.Status);

        var retrievedWithDetails = await _repository.GetByIdAsync("DOC-20261118-001", includeDetails: true);
        Assert.NotNull(retrievedWithDetails);
        Assert.Single(retrievedWithDetails.Events);
    }

    [Fact]
    public async Task DuplicateIdempotencyKey_ShouldThrowDatabaseException()
    {
        var doc1 = new Document
        {
            DocId = "DOC-TEST-1",
            IdempotencyKey = "unique-key-1",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/1.pdf"
        };

        var doc2 = new Document
        {
            DocId = "DOC-TEST-2",
            IdempotencyKey = "unique-key-1", // duplicate!
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/2.pdf"
        };

        await _repository.AddAsync(doc1);
        await _repository.SaveChangesAsync();

        await _repository.AddAsync(doc2);
        await Assert.ThrowsAsync<DbUpdateException>(() => _repository.SaveChangesAsync());
    }
}
