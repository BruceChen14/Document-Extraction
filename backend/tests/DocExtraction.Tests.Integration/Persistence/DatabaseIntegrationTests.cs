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
        var execCount = await _context.TaskExecutions.CountAsync();
        var projectionCount = await _context.ProjectionLinks.CountAsync();

        Assert.Equal(0, docCount);
        Assert.Equal(0, sampleCount);
        Assert.Equal(0, eventCount);
        Assert.Equal(0, auditCount);
        Assert.Equal(0, outboxCount);
        Assert.Equal(0, execCount);
        Assert.Equal(0, projectionCount);
    }

    [Fact]
    public async Task Initialize_ExistingV1DatabaseWithData_ShouldUpgradeIdempotentlyWithoutDataLoss()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"v1_upgrade_test_{Guid.NewGuid():N}.db");
        try
        {
            var connStr = $"Data Source={tempDbPath}";

            // 1. Create a legacy V1 SQLite database WITHOUT V2 columns or V2 tables, and seed 1 V1 document
            await using (var rawConn = new SqliteConnection(connStr))
            {
                await rawConn.OpenAsync();
                await using var cmd = rawConn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE documents (
                        doc_id TEXT NOT NULL PRIMARY KEY,
                        parent_doc_id TEXT NULL,
                        idempotency_key TEXT NOT NULL UNIQUE,
                        source_type TEXT NOT NULL,
                        target_schema TEXT NOT NULL,
                        schema_version TEXT NOT NULL,
                        original_filename TEXT NULL,
                        sha256 TEXT NULL,
                        raw_file_path TEXT NOT NULL,
                        doc_repr_path TEXT NULL,
                        derived_text_path TEXT NULL,
                        draft_json TEXT NULL,
                        final_json TEXT NULL,
                        validation_errors TEXT NULL,
                        processing_error TEXT NULL,
                        error_stage TEXT NULL,
                        status TEXT NOT NULL,
                        model_name TEXT NULL,
                        prompt_version TEXT NULL,
                        received_at TEXT NOT NULL,
                        parsed_at TEXT NULL,
                        extracted_at TEXT NULL,
                        auto_approved_at TEXT NULL,
                        human_approved_at TEXT NULL,
                        dispatched_at TEXT NULL,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );
                    INSERT INTO documents (
                        doc_id, idempotency_key, source_type, target_schema, schema_version,
                        original_filename, raw_file_path, status, model_name, prompt_version,
                        received_at, created_at, updated_at
                    ) VALUES (
                        'DOC-V1-LEGACY-001', 'legacy-key-1', 'PDF_NATIVE', 'SI_V1', '1.0',
                        'legacy.pdf', 'raw/legacy.pdf', 'DISPATCHED', 'llama3.1:latest', 'SI_V1_PROMPT_1',
                        '2026-12-01 00:00:00', '2026-12-01 00:00:00', '2026-12-01 00:00:00'
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. Run DbInitializer twice to verify safe, idempotent in-place V1 -> V2 upgrade
            var options = new DbContextOptionsBuilder<DocEngineDbContext>()
                .UseSqlite(connStr)
                .Options;

            await using (var upgradeContext = new DocEngineDbContext(options))
            {
                await DbInitializer.InitializeAsync(upgradeContext);
                await DbInitializer.InitializeAsync(upgradeContext);

                // Legacy V1 row must still exist with all fields preserved and new columns nullable
                var legacyDoc = await upgradeContext.Documents.SingleAsync(d => d.DocId == "DOC-V1-LEGACY-001");
                Assert.Equal("legacy.pdf", legacyDoc.OriginalFilename);
                Assert.Equal(DocumentStatus.DISPATCHED, legacyDoc.Status);
                Assert.Equal("llama3.1:latest", legacyDoc.ModelName);
                Assert.Null(legacyDoc.ModelProfileId);
                Assert.Null(legacyDoc.InferenceMode);
                Assert.Null(legacyDoc.VerifiedExtractionJson);

                // New V2 tables must be immediately usable
                upgradeContext.TaskExecutions.Add(new TaskExecution
                {
                    ExecutionId = "EXE-UPGRADE-001",
                    TaskId = "shipping.document.extract",
                    DocId = legacyDoc.DocId,
                    TargetSchema = "SI_V1",
                    IsDryRun = true,
                    Status = "SUCCEEDED",
                    DurationMs = 15,
                    CreatedAt = DateTime.UtcNow
                });
                upgradeContext.ProjectionLinks.Add(new ProjectionLink
                {
                    DocId = legacyDoc.DocId,
                    TargetSchema = "SI_V1",
                    TargetTable = "si_headers",
                    TargetPkJson = "{\"id\":42}",
                    ProjectedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                await upgradeContext.SaveChangesAsync();

                Assert.Equal(1, await upgradeContext.TaskExecutions.CountAsync());
                Assert.Equal(1, await upgradeContext.ProjectionLinks.CountAsync());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDbPath))
            {
                try { File.Delete(tempDbPath); } catch { }
            }
        }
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
