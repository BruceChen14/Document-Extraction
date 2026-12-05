using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using Xunit;

namespace DocExtraction.Tests.Unit.Metrics;

public class MetricsServiceTests
{
    private sealed class StubMasterDataService : IMasterDataService
    {
        public MasterDataLookupResult LookupPort(string rawPort)
        {
            var upper = rawPort.Trim().ToUpperInvariant();
            if (upper.Contains("KAOHSIUNG")) return new MasterDataLookupResult { Found = true, NormalizedCode = "TWKHH", CanonicalName = "KAOHSIUNG" };
            if (upper.Contains("LOS ANGELES")) return new MasterDataLookupResult { Found = true, NormalizedCode = "USLAX", CanonicalName = "LOS ANGELES" };
            return new MasterDataLookupResult { Found = false };
        }

        public MasterDataLookupResult LookupContainerType(string rawType)
        {
            var upper = rawType.Trim().ToUpperInvariant();
            if (upper is "40HQ" or "45G1") return new MasterDataLookupResult { Found = true, NormalizedCode = "45G1", CanonicalName = "40' High Cube" };
            if (upper is "20GP" or "22G1") return new MasterDataLookupResult { Found = true, NormalizedCode = "22G1", CanonicalName = "20' General Purpose" };
            return new MasterDataLookupResult { Found = false };
        }
    }

    private sealed class StubMetricsRepository : IMetricsRepository
    {
        public List<Document> Documents { get; } = new();

        public Task<List<Document>> GetDocumentsForMetricsAsync(
            DateTime? fromUtc = null,
            DateTime? toUtc = null,
            string? targetSchema = null,
            CancellationToken cancellationToken = default)
        {
            var q = Documents.AsEnumerable();
            if (fromUtc.HasValue) q = q.Where(d => d.ReceivedAt >= fromUtc.Value);
            if (toUtc.HasValue) q = q.Where(d => d.ReceivedAt <= toUtc.Value);
            if (!string.IsNullOrWhiteSpace(targetSchema)) q = q.Where(d => d.TargetSchema == targetSchema);
            return Task.FromResult(q.ToList());
        }
    }

    private sealed class StubDocumentRepository : IDocumentRepository
    {
        public Dictionary<string, Document> Docs { get; } = new();
        public Task<Document?> GetByIdAsync(string docId, bool includeDetails = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Docs.TryGetValue(docId, out var d) ? d : null);
        public Task<Document?> GetByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default) => Task.FromResult<Document?>(null);
        public Task<List<Document>> QueryDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, int page = 1, int pageSize = 20, CancellationToken cancellationToken = default) => Task.FromResult(new List<Document>());
        public Task<int> CountDocumentsAsync(DocumentStatus? status = null, SourceType? sourceType = null, string? targetSchema = null, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task AddAsync(Document document, CancellationToken cancellationToken = default) { Docs[document.DocId] = document; return Task.CompletedTask; }
        public Task UpdateAsync(Document document, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddEventAsync(DocumentEvent docEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
    }

    [Fact]
    public void CompareDraftAndFinal_IgnoresFormattingAndKeyOrder_ReturnsExactMatch()
    {
        // Different key order, whitespace, casing, and unit syntax ("18,500 KGS" vs 18500.0 kg)
        var draft = """
        {
          "containers": {
            "status": "PRESENT",
            "items": [
              {
                "grossWeight": { "rawValue": "18,500 KGS", "status": "PRESENT", "evidence": [] },
                "isoType": { "rawValue": "40HQ", "status": "PRESENT", "evidence": [] },
                "containerNo": { "rawValue": "tghu 123456-7", "status": "PRESENT", "evidence": [] }
              }
            ],
            "evidence": []
          },
          "portOfDischarge": { "rawValue": "  Los   Angeles ", "status": "PRESENT", "evidence": [] },
          "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [] },
          "notifyParty": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
          "consignee": { "rawValue": "XYZ COMPANY LTD", "status": "PRESENT", "evidence": [] },
          "shipper": { "rawValue": "ABC  TRADING CO., LTD", "status": "PRESENT", "evidence": [] },
          "bookingNo": { "rawValue": "YMLU12345678", "status": "PRESENT", "evidence": [] },
          "totalGrossWeight": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] }
        }
        """;

        var final = """
        {
          "schema": "SI_V1",
          "schemaVersion": "1.0",
          "data": {
            "bookingNo": "YMLU12345678",
            "shipper": "ABC TRADING CO., LTD",
            "consignee": "XYZ COMPANY LTD",
            "notifyParty": null,
            "portOfLoading": { "rawValue": "KAOHSIUNG", "unlocode": "TWKHH" },
            "portOfDischarge": { "rawValue": "LOS ANGELES", "unlocode": "USLAX" },
            "totalGrossWeightRaw": null,
            "totalGrossWeightKg": null,
            "containers": [
              {
                "containerNo": "TGHU1234567",
                "isoTypeRaw": "40HQ",
                "isoType": "45G1",
                "grossWeightRaw": "18500 KGS",
                "grossWeightKg": 18500.0
              }
            ]
          }
        }
        """;

        var cmp = MetricsComparisonHelper.CompareDraftAndFinal(draft, final, new StubMasterDataService());
        Assert.True(cmp.IsComparable);
        Assert.True(cmp.IsExactMatch);
        Assert.All(cmp.FieldMatches.Values, Assert.True);
    }

    [Fact]
    public void CompareDraftAndFinal_WhenHumanCorrectedContainer_FlagsContainersMismatchOnly()
    {
        var draft = """
        {
          "bookingNo": { "rawValue": "YMLU88776655", "status": "PRESENT", "evidence": [] },
          "shipper": { "rawValue": "FORMOSA EXPORT CORP.", "status": "PRESENT", "evidence": [] },
          "consignee": { "rawValue": "PACIFIC IMPORT INC.", "status": "PRESENT", "evidence": [] },
          "notifyParty": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
          "portOfLoading": { "rawValue": "KAOHSIUNG", "status": "PRESENT", "evidence": [] },
          "portOfDischarge": { "rawValue": "LOS ANGELES", "status": "PRESENT", "evidence": [] },
          "totalGrossWeight": { "rawValue": null, "status": "NOT_FOUND", "evidence": [] },
          "containers": {
            "status": "PRESENT",
            "items": [
              {
                "containerNo": { "rawValue": "MSCU7654321", "status": "PRESENT", "evidence": [] },
                "isoType": { "rawValue": "20GP", "status": "PRESENT", "evidence": [] },
                "grossWeight": { "rawValue": "12400 KGS", "status": "PRESENT", "evidence": [] }
              }
            ],
            "evidence": []
          }
        }
        """;

        var final = """
        {
          "schema": "SI_V1",
          "schemaVersion": "1.0",
          "data": {
            "bookingNo": "YMLU88776655",
            "shipper": "FORMOSA EXPORT CORP.",
            "consignee": "PACIFIC IMPORT INC.",
            "notifyParty": null,
            "portOfLoading": { "rawValue": "KAOHSIUNG", "unlocode": "TWKHH" },
            "portOfDischarge": { "rawValue": "LOS ANGELES", "unlocode": "USLAX" },
            "containers": [
              {
                "containerNo": "MSCU7654329",
                "isoTypeRaw": "20GP",
                "isoType": "22G1",
                "grossWeightRaw": "12400 KGS",
                "grossWeightKg": 12400.0
              }
            ]
          }
        }
        """;

        var cmp = MetricsComparisonHelper.CompareDraftAndFinal(draft, final, new StubMasterDataService());
        Assert.True(cmp.IsComparable);
        Assert.False(cmp.IsExactMatch);
        Assert.True(cmp.FieldMatches["bookingNo"]);
        Assert.True(cmp.FieldMatches["shipper"]);
        Assert.False(cmp.FieldMatches["containers"]);
    }

    [Fact]
    public void ComputeWilsonConfidenceInterval_SmallSample_HasWideInterval()
    {
        // 5 / 5 = 100% point estimate, but 95% Wilson CI lower bound MUST be far below 99.5%
        var (lower, upper) = MetricsComparisonHelper.ComputeWilsonConfidenceInterval(5, 5);
        Assert.True(lower < 0.60, $"Expected wide lower bound for n=5, got {lower}");
        Assert.Equal(1.0, upper);

        // 199 / 200 = 99.5%, tighter CI
        var (lo2, hi2) = MetricsComparisonHelper.ComputeWilsonConfidenceInterval(199, 200);
        Assert.InRange(lo2, 0.97, 0.995);
        Assert.InRange(hi2, 0.995, 1.0);
    }

    [Fact]
    public async Task GetOverview_CountsAutoApprovalByHistoricalTimestampEvenAfterDispatched()
    {
        var metricsRepo = new StubMetricsRepository();
        var docRepo = new StubDocumentRepository();

        // Doc 1: AUTO_APPROVED -> DISPATCH_PENDING -> DISPATCHED
        var d1 = new Document
        {
            DocId = "DOC-AUTO-1",
            IdempotencyKey = "k1",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/1.pdf",
            DraftJson = "{}"
        };
        d1.TransitionTo(DocumentStatus.PARSING);
        d1.TransitionTo(DocumentStatus.PARSED);
        d1.TransitionTo(DocumentStatus.EXTRACTING);
        d1.TransitionTo(DocumentStatus.EXTRACTED);
        d1.TransitionTo(DocumentStatus.AUTO_APPROVED);
        d1.TransitionTo(DocumentStatus.DISPATCH_PENDING);
        d1.TransitionTo(DocumentStatus.DISPATCHED);
        d1.OutboxMessages.Add(new OutboxMessage
        {
            Id = 1, DocId = d1.DocId, DispatchKey = "k1", PayloadJson = "{}", Status = OutboxStatus.SENT, SentAt = DateTime.UtcNow
        });

        // Doc 2: PENDING_REVIEW -> HUMAN_APPROVED -> DISPATCH_PENDING
        var d2 = new Document
        {
            DocId = "DOC-HUMAN-1",
            IdempotencyKey = "k2",
            SourceType = SourceType.PDF_SCANNED,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/2.pdf",
            DraftJson = "{}"
        };
        d2.TransitionTo(DocumentStatus.PARSING);
        d2.TransitionTo(DocumentStatus.PARSED);
        d2.TransitionTo(DocumentStatus.EXTRACTING);
        d2.TransitionTo(DocumentStatus.EXTRACTED);
        d2.TransitionTo(DocumentStatus.PENDING_REVIEW);
        d2.TransitionTo(DocumentStatus.HUMAN_APPROVED);
        d2.TransitionTo(DocumentStatus.DISPATCH_PENDING);

        metricsRepo.Documents.Add(d1);
        metricsRepo.Documents.Add(d2);

        var svc = new MetricsService(metricsRepo, docRepo, new StubMasterDataService());
        var overview = await svc.GetOverviewAsync();

        Assert.Equal(2, overview.IngestionCount);
        Assert.Equal(1, overview.AutoApprovedCount); // Counted via AutoApprovedAt even though status is DISPATCHED!
        Assert.Equal(1, overview.HumanReviewCount);
        Assert.Equal(2, overview.DecidedDocumentCount);
        Assert.Equal(0.5, overview.AutoApprovalCoverage);
        Assert.Equal(0.5, overview.HumanReviewRate);
        Assert.Equal(1.0, overview.DispatchSuccessRate);
    }

    [Fact]
    public async Task GetQuality_SmallAuditSample_MarksInsufficientSampleStatus()
    {
        var metricsRepo = new StubMetricsRepository();
        var docRepo = new StubDocumentRepository();

        var d1 = new Document
        {
            DocId = "DOC-AUTO-AUDIT",
            IdempotencyKey = "ka1",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/a.pdf",
            AutoApprovedAt = DateTime.UtcNow
        };
        d1.ReviewAudits.Add(new ReviewAudit
        {
            AuditId = 1,
            DocId = d1.DocId,
            Reviewer = "qa",
            Action = MetricsService.AuditPassAction,
            CreatedAt = DateTime.UtcNow
        });
        metricsRepo.Documents.Add(d1);

        var svc = new MetricsService(metricsRepo, docRepo, new StubMasterDataService());
        var quality = await svc.GetQualityAsync();

        Assert.Equal(1, quality.AutoApprovalSampleAuditedCount);
        Assert.Equal(1.0, quality.AutoApprovalPrecision);
        Assert.Equal("INSUFFICIENT_SAMPLE", quality.PrecisionSampleStatus);
        Assert.NotNull(quality.PrecisionWilsonLower95);
        Assert.True(quality.PrecisionWilsonLower95 < 0.995);
        Assert.Contains("樣本不足", quality.PrecisionNote);
    }
}
