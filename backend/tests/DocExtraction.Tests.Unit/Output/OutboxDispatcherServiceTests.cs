using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using Xunit;

namespace DocExtraction.Tests.Unit.Output;

public class OutboxDispatcherServiceTests
{
    private sealed class InMemoryOutboxRepository : IOutboxRepository
    {
        public List<OutboxMessage> Items { get; } = new();
        public int SaveCount { get; private set; }

        public Task AddAsync(OutboxMessage message, CancellationToken cancellationToken = default)
        {
            if (message.Id == 0) message.Id = Items.Count + 1;
            Items.Add(message);
            return Task.CompletedTask;
        }

        public Task<OutboxMessage?> GetByIdAsync(long id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(m => m.Id == id));

        public Task<OutboxMessage?> GetByDispatchKeyAsync(string dispatchKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(m => m.DispatchKey == dispatchKey));

        public Task<List<OutboxMessage>> GetDueMessagesAsync(DateTime utcNow, int maxCount = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items
                .Where(m => (m.Status == OutboxStatus.PENDING || m.Status == OutboxStatus.RETRY_WAIT) && m.NextRetryAt <= utcNow)
                .OrderBy(m => m.NextRetryAt)
                .ThenBy(m => m.Id)
                .Take(maxCount)
                .ToList());

        public Task<List<OutboxMessage>> QueryAsync(string? docId = null, OutboxStatus? status = null, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items
                .Where(m => (docId == null || m.DocId == docId) && (!status.HasValue || m.Status == status.Value))
                .ToList());

        public Task<int> CountAsync(string? docId = null, OutboxStatus? status = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Count(m => (docId == null || m.DocId == docId) && (!status.HasValue || m.Status == status.Value)));

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            SaveCount++;
            return Task.FromResult(1);
        }
    }

    private sealed class InMemoryDocumentRepository : IDocumentRepository
    {
        public Dictionary<string, Document> Docs { get; } = new();
        public List<DocumentEvent> Events { get; } = new();

        public Task<Document?> GetByIdAsync(string docId, bool includeDetails = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Docs.TryGetValue(docId, out var d) ? d : null);

        public Task<Document?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Docs.Values.FirstOrDefault(d => d.IdempotencyKey == idempotencyKey));

        public Task<List<Document>> QueryDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult(Docs.Values.ToList());

        public Task<int> CountDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Docs.Count);

        public Task AddAsync(Document document, CancellationToken cancellationToken = default)
        {
            Docs[document.DocId] = document;
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Document document, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AddEventAsync(DocumentEvent docEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(docEvent);
            return Task.CompletedTask;
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
    }

    private sealed class FakeOutputAdapter : IDocumentOutputAdapter
    {
        public string AdapterName => "FAKE";
        public Func<string, string, OutputResult> Handler { get; set; } = (k, _) => OutputResult.Ok($"/exports/{k}.json");

        public Task<OutputResult> SendAsync(string dispatchKey, string payloadJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(Handler(dispatchKey, payloadJson));
    }

    private static Document CreateDispatchPendingDocument(string docId)
    {
        var doc = new Document
        {
            DocId = docId,
            IdempotencyKey = $"key-{docId}",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/test.pdf",
            FinalJson = """{"schema":"SI_V1","data":{"bookingNo":"YMLU12345678"}}"""
        };
        doc.TransitionTo(DocumentStatus.PARSING);
        doc.TransitionTo(DocumentStatus.PARSED);
        doc.TransitionTo(DocumentStatus.EXTRACTING);
        doc.TransitionTo(DocumentStatus.EXTRACTED);
        doc.TransitionTo(DocumentStatus.AUTO_APPROVED);
        doc.TransitionTo(DocumentStatus.DISPATCH_PENDING);
        return doc;
    }

    [Fact]
    public async Task ProcessDueMessages_OnSuccess_MarksSentAndTransitionsToDispatched()
    {
        var clock = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var outboxRepo = new InMemoryOutboxRepository();
        var docRepo = new InMemoryDocumentRepository();
        var adapter = new FakeOutputAdapter();

        var doc = CreateDispatchPendingDocument("DOC-001");
        await docRepo.AddAsync(doc);
        await outboxRepo.AddAsync(new OutboxMessage
        {
            Id = 1,
            DocId = doc.DocId,
            DispatchKey = "DOC-001:SI_V1:v1.0",
            PayloadJson = doc.FinalJson!,
            Status = OutboxStatus.PENDING,
            NextRetryAt = clock.AddSeconds(-1)
        });

        var svc = new OutboxDispatcherService(outboxRepo, docRepo, adapter, new OutputOptions(), () => clock);
        var batch = await svc.ProcessDueMessagesAsync();

        Assert.Equal(1, batch.ProcessedCount);
        Assert.Equal(1, batch.SentCount);
        Assert.Equal(OutboxStatus.SENT, outboxRepo.Items[0].Status);
        Assert.Equal(clock, outboxRepo.Items[0].SentAt);
        Assert.Null(outboxRepo.Items[0].LastError);
        Assert.Equal(DocumentStatus.DISPATCHED, doc.Status);
        Assert.NotNull(doc.DispatchedAt);
        Assert.NotNull(doc.AutoApprovedAt);
        Assert.Contains(docRepo.Events, e => e.EventType == "DISPATCH_SUCCEEDED" && e.ToStatus == "DISPATCHED");
    }

    [Fact]
    public async Task ProcessDueMessages_OnFailures_UsesBackoffThenTransitionsToDeadLetter()
    {
        var clock = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var outboxRepo = new InMemoryOutboxRepository();
        var docRepo = new InMemoryDocumentRepository();
        var adapter = new FakeOutputAdapter
        {
            Handler = (_, _) => OutputResult.Fail("OUTPUT_FAILED", "ERP timeout 504", 504)
        };

        var doc = CreateDispatchPendingDocument("DOC-002");
        await docRepo.AddAsync(doc);
        var msg = new OutboxMessage
        {
            Id = 1,
            DocId = doc.DocId,
            DispatchKey = "DOC-002:SI_V1:v1.0",
            PayloadJson = doc.FinalJson!,
            Status = OutboxStatus.PENDING,
            NextRetryAt = clock
        };
        await outboxRepo.AddAsync(msg);

        var options = new OutputOptions
        {
            RetryLimit = 3,
            BackoffSeconds = new[] { 10, 30, 120 }
        };
        var svc = new OutboxDispatcherService(outboxRepo, docRepo, adapter, options, () => clock);

        // Attempt 1 -> RETRY_WAIT (+10s)
        var b1 = await svc.ProcessDueMessagesAsync();
        Assert.Equal(1, b1.RetryScheduledCount);
        Assert.Equal(OutboxStatus.RETRY_WAIT, msg.Status);
        Assert.Equal(1, msg.RetryCount);
        Assert.Equal(clock.AddSeconds(10), msg.NextRetryAt);
        Assert.Equal(DocumentStatus.DISPATCH_PENDING, doc.Status);

        // Not due yet at +5s -> skipped
        clock = clock.AddSeconds(5);
        var skipped = await svc.ProcessDueMessagesAsync();
        Assert.Equal(0, skipped.ProcessedCount);

        // Attempt 2 at +10s -> RETRY_WAIT (+30s)
        clock = clock.AddSeconds(5);
        var b2 = await svc.ProcessDueMessagesAsync();
        Assert.Equal(1, b2.RetryScheduledCount);
        Assert.Equal(OutboxStatus.RETRY_WAIT, msg.Status);
        Assert.Equal(2, msg.RetryCount);
        Assert.Equal(clock.AddSeconds(30), msg.NextRetryAt);

        // Attempt 3 at +30s -> DEAD_LETTER
        clock = clock.AddSeconds(30);
        var b3 = await svc.ProcessDueMessagesAsync();
        Assert.Equal(1, b3.DeadLetterCount);
        Assert.Equal(OutboxStatus.DEAD_LETTER, msg.Status);
        Assert.Equal(3, msg.RetryCount);
        Assert.Contains("ERP timeout 504", msg.LastError);
        Assert.Equal("OUTPUT", doc.ErrorStage);
        Assert.Contains(docRepo.Events, e => e.EventType == "DISPATCH_DEAD_LETTER");
    }

    [Fact]
    public async Task ProcessDueMessages_WhenAdapterThrows_HandlesExceptionAndSchedulesRetry()
    {
        var clock = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var outboxRepo = new InMemoryOutboxRepository();
        var docRepo = new InMemoryDocumentRepository();
        var adapter = new FakeOutputAdapter
        {
            Handler = (_, _) => throw new IOException("Disk full")
        };

        var doc = CreateDispatchPendingDocument("DOC-003");
        await docRepo.AddAsync(doc);
        await outboxRepo.AddAsync(new OutboxMessage
        {
            Id = 1,
            DocId = doc.DocId,
            DispatchKey = "DOC-003:SI_V1:v1.0",
            PayloadJson = doc.FinalJson!,
            Status = OutboxStatus.PENDING,
            NextRetryAt = clock
        });

        var svc = new OutboxDispatcherService(outboxRepo, docRepo, adapter, new OutputOptions { RetryLimit = 5 }, () => clock);
        var batch = await svc.ProcessDueMessagesAsync();

        Assert.Equal(1, batch.RetryScheduledCount);
        Assert.Equal(OutboxStatus.RETRY_WAIT, outboxRepo.Items[0].Status);
        Assert.Contains("Disk full", outboxRepo.Items[0].LastError);
    }

    [Fact]
    public async Task RetryMessageAsync_OnDeadLetter_ResetsAndAllowsSubsequentDispatch()
    {
        var clock = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var outboxRepo = new InMemoryOutboxRepository();
        var docRepo = new InMemoryDocumentRepository();
        var shouldFail = true;
        var adapter = new FakeOutputAdapter
        {
            Handler = (k, _) => shouldFail
                ? OutputResult.Fail("OUTPUT_FAILED", "Downstream down")
                : OutputResult.Ok($"/exports/{k}.json")
        };

        var doc = CreateDispatchPendingDocument("DOC-004");
        await docRepo.AddAsync(doc);
        var msg = new OutboxMessage
        {
            Id = 1,
            DocId = doc.DocId,
            DispatchKey = "DOC-004:SI_V1:v1.0",
            PayloadJson = doc.FinalJson!,
            Status = OutboxStatus.PENDING,
            NextRetryAt = clock
        };
        await outboxRepo.AddAsync(msg);

        var svc = new OutboxDispatcherService(outboxRepo, docRepo, adapter, new OutputOptions { RetryLimit = 1 }, () => clock);

        // Fails immediately into DEAD_LETTER (RetryLimit=1)
        var b1 = await svc.ProcessDueMessagesAsync();
        Assert.Equal(1, b1.DeadLetterCount);
        Assert.Equal(OutboxStatus.DEAD_LETTER, msg.Status);

        // Operator retries after downstream recovers
        shouldFail = false;
        var retried = await svc.RetryMessageAsync(msg.Id);
        Assert.Equal("PENDING", retried.Status);
        Assert.Equal(0, retried.RetryCount);
        Assert.Null(doc.ProcessingError);

        var b2 = await svc.ProcessDueMessagesAsync();
        Assert.Equal(1, b2.SentCount);
        Assert.Equal(OutboxStatus.SENT, msg.Status);
        Assert.Equal(DocumentStatus.DISPATCHED, doc.Status);
    }
}
