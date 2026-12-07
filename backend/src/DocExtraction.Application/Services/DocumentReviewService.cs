using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Services;

public class DocumentReviewService
{
    private static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly IDocumentRepository _documentRepository;
    private readonly IOutboxRepository _outboxRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDeterministicValidator _validator;
    private readonly OutputOptions _outputOptions;

    public DocumentReviewService(
        IDocumentRepository documentRepository,
        IOutboxRepository outboxRepository,
        IFileStorageService fileStorageService,
        IDeterministicValidator validator,
        OutputOptions? outputOptions = null)
    {
        _documentRepository = documentRepository;
        _outboxRepository = outboxRepository;
        _fileStorageService = fileStorageService;
        _validator = validator;
        _outputOptions = outputOptions ?? new OutputOptions();
    }

    public async Task<List<ReviewQueueItemDto>> GetReviewQueueAsync(
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var docs = await _documentRepository.QueryDocumentsAsync(
            status: DocumentStatus.PENDING_REVIEW,
            page: page,
            pageSize: pageSize,
            cancellationToken: cancellationToken);

        var list = new List<ReviewQueueItemDto>(docs.Count);
        foreach (var d in docs)
        {
            var issues = ParseValidationIssues(d.ValidationErrors);
            list.Add(new ReviewQueueItemDto
            {
                DocId = d.DocId,
                ParentDocId = d.ParentDocId,
                SourceType = d.SourceType.ToString(),
                TargetSchema = d.TargetSchema,
                SchemaVersion = d.SchemaVersion,
                OriginalFilename = d.OriginalFilename,
                Status = d.Status.ToString(),
                ModelName = d.ModelName,
                PromptVersion = d.PromptVersion,
                BlockingErrorCount = issues.Count(i => i.Severity == ValidationSeverity.BLOCKING_ERROR),
                WarningCount = issues.Count(i => i.Severity == ValidationSeverity.WARNING),
                ErrorSummary = issues.Select(i => $"{i.FieldPath}: {i.ErrorCode}").Distinct().Take(5).ToList(),
                ReceivedAt = d.ReceivedAt,
                UpdatedAt = d.UpdatedAt
            });
        }
        return list;
    }

    public async Task<ReviewDetailResponse> GetReviewDetailAsync(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        JsonElement? reprElement = null;
        DocumentRepresentationDto? reprDto = null;
        if (!string.IsNullOrWhiteSpace(doc.DocReprPath) && _fileStorageService.Exists(doc.DocReprPath))
        {
            var reprText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
            reprElement = ParseJsonElement(reprText);
            reprDto = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprText);
        }

        var draftElement = ParseJsonElement(doc.DraftJson);
        var savedReviewDraftText = await _fileStorageService.ReadReviewDraftAsync(doc.DocId, cancellationToken);
        var workingText = !string.IsNullOrWhiteSpace(savedReviewDraftText)
            ? savedReviewDraftText
            : doc.DraftJson;
        var workingElement = ParseJsonElement(workingText);

        var issues = ParseValidationIssues(doc.ValidationErrors);
        JsonElement? normalizedPreview = null;

        // Compute live normalized preview & issues from working copy when representation exists
        if (reprDto != null && !string.IsNullOrWhiteSpace(workingText))
        {
            var liveValidation = _validator.Validate(
                workingText,
                reprDto,
                doc.TargetSchema,
                doc.SchemaVersion,
                allowManualOrigin: true);
            issues = liveValidation.Issues;
            normalizedPreview = ParseJsonElement(liveValidation.NormalizedFinalJson);
        }

        return new ReviewDetailResponse
        {
            DocId = doc.DocId,
            ParentDocId = doc.ParentDocId,
            SourceType = doc.SourceType.ToString(),
            TargetSchema = doc.TargetSchema,
            SchemaVersion = doc.SchemaVersion,
            OriginalFilename = doc.OriginalFilename,
            Status = doc.Status.ToString(),
            ModelName = doc.ModelName,
            PromptVersion = doc.PromptVersion,
            ReceivedAt = doc.ReceivedAt,
            Representation = reprElement,
            DraftExtraction = draftElement,
            WorkingExtraction = workingElement,
            NormalizedPreview = normalizedPreview,
            FinalExtraction = ParseJsonElement(doc.FinalJson),
            ValidationIssues = issues,
            ReviewAudits = doc.ReviewAudits
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => new ReviewAuditDto
                {
                    AuditId = a.AuditId,
                    Reviewer = a.Reviewer,
                    Action = a.Action,
                    FieldPath = a.FieldPath,
                    OldValueJson = a.OldValueJson,
                    NewValueJson = a.NewValueJson,
                    EvidenceJson = a.EvidenceJson,
                    Note = a.Note,
                    CreatedAt = a.CreatedAt
                })
                .ToList(),
            Attachments = doc.Attachments
                .Select(c => new ChildDocumentLinkDto
                {
                    DocId = c.DocId,
                    OriginalFilename = c.OriginalFilename,
                    SourceType = c.SourceType.ToString(),
                    Status = c.Status.ToString()
                })
                .ToList()
        };
    }

    public async Task<SaveReviewDraftResponse> SaveDraftAsync(
        string docId,
        SaveReviewDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (doc.Status != DocumentStatus.PENDING_REVIEW)
        {
            throw new InvalidOperationException($"Document '{docId}' is in status '{doc.Status}'. Only PENDING_REVIEW documents can save review drafts.");
        }

        if (request.WorkingExtraction.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("WorkingExtraction must be a JSON object.");
        }

        var workingJson = JsonSerializer.Serialize(request.WorkingExtraction, new JsonSerializerOptions { WriteIndented = true });

        // Persist working copy without EVER modifying doc.DraftJson (Spec 8.1)
        await _fileStorageService.SaveReviewDraftAsync(doc.DocId, workingJson, cancellationToken);

        var issues = new List<ValidationIssue>();
        JsonElement? normalizedPreview = null;

        if (!string.IsNullOrWhiteSpace(doc.DocReprPath) && _fileStorageService.Exists(doc.DocReprPath))
        {
            var reprText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
            var reprDto = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprText);
            if (reprDto != null)
            {
                var validation = _validator.Validate(
                    workingJson,
                    reprDto,
                    doc.TargetSchema,
                    doc.SchemaVersion,
                    allowManualOrigin: true);
                issues = validation.Issues;
                normalizedPreview = ParseJsonElement(validation.NormalizedFinalJson);
            }
        }

        doc.ReviewAudits.Add(new ReviewAudit
        {
            DocId = doc.DocId,
            Reviewer = NormalizeReviewer(request.Reviewer),
            Action = "SAVE_DRAFT",
            Note = request.Note,
            CreatedAt = DateTime.UtcNow
        });
        doc.UpdatedAt = DateTime.UtcNow;
        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new SaveReviewDraftResponse
        {
            DocId = doc.DocId,
            Status = doc.Status.ToString(),
            BlockingErrorCount = issues.Count(i => i.Severity == ValidationSeverity.BLOCKING_ERROR),
            WarningCount = issues.Count(i => i.Severity == ValidationSeverity.WARNING),
            Issues = issues,
            NormalizedPreview = normalizedPreview,
            SavedAt = DateTime.UtcNow
        };
    }

    public async Task<ApproveReviewResponse> ApproveAsync(
        string docId,
        ApproveReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (doc.Status != DocumentStatus.PENDING_REVIEW)
        {
            throw new InvalidOperationException($"Document '{docId}' is in status '{doc.Status}'. Only PENDING_REVIEW documents can be approved.");
        }

        if (request.FinalExtraction.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("FinalExtraction must be a JSON object.");
        }

        if (string.IsNullOrWhiteSpace(doc.DocReprPath) || !_fileStorageService.Exists(doc.DocReprPath))
        {
            throw new InvalidOperationException($"DocumentRepresentation missing for document '{docId}'.");
        }

        var submittedJson = JsonSerializer.Serialize(request.FinalExtraction, new JsonSerializerOptions { WriteIndented = true });
        var reprText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
        var reprDto = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprText)
            ?? throw new InvalidDataException($"Failed to deserialize DocumentRepresentation for '{docId}'.");

        // MANDATORY BACKEND RE-VALIDATION (Spec 9.5 & Rule 12: NEVER trust frontend JSON blindly)
        var validation = _validator.Validate(
            submittedJson,
            reprDto,
            doc.TargetSchema,
            doc.SchemaVersion,
            allowManualOrigin: true);

        if (!validation.CanHumanApprove(request.AcknowledgedWarnings))
        {
            return new ApproveReviewResponse
            {
                Approved = false,
                DocId = doc.DocId,
                Status = doc.Status.ToString(),
                BlockingErrorCount = validation.BlockingErrorCount,
                WarningCount = validation.WarningCount,
                Issues = validation.Issues
            };
        }

        // Save working draft copy for traceability
        await _fileStorageService.SaveReviewDraftAsync(doc.DocId, submittedJson, cancellationToken);

        // Compute granular field-level audit diffs against original DraftJson (never mutating DraftJson!)
        var reviewer = NormalizeReviewer(request.Reviewer);
        var auditRecords = BuildFieldDiffAudits(doc.DocId, reviewer, doc.DraftJson, submittedJson, request.ReviewNote);
        auditRecords.Add(new ReviewAudit
        {
            DocId = doc.DocId,
            Reviewer = reviewer,
            Action = "APPROVE",
            Note = request.ReviewNote,
            CreatedAt = DateTime.UtcNow
        });

        foreach (var audit in auditRecords)
        {
            doc.ReviewAudits.Add(audit);
        }

        doc.ValidationErrors = JsonSerializer.Serialize(validation.Issues, CamelCaseOptions);
        doc.FinalJson = validation.NormalizedFinalJson;
        doc.VerifiedExtractionJson = submittedJson;

        var approveEvent = doc.TransitionTo(
            DocumentStatus.HUMAN_APPROVED,
            "HUMAN_APPROVED",
            JsonSerializer.Serialize(new
            {
                reviewer,
                validatorVersion = validation.ValidatorVersion,
                modifiedFields = auditRecords.Count(a => a.Action == "FIELD_MODIFIED"),
                acknowledgedWarnings = request.AcknowledgedWarnings ?? new List<string>(),
                reviewNote = request.ReviewNote
            }));
        await _documentRepository.AddEventAsync(approveEvent, cancellationToken);

        // Atomic Outbox creation in the exact same SQLite transaction (Spec 12.1)
        if (_outputOptions.IsEnabled && !string.IsNullOrWhiteSpace(doc.FinalJson))
        {
            var dispatchKey = $"{doc.DocId}:{doc.TargetSchema}:v{doc.SchemaVersion}";
            var outboxMessage = new OutboxMessage
            {
                DocId = doc.DocId,
                DispatchKey = dispatchKey,
                PayloadJson = doc.FinalJson,
                Status = OutboxStatus.PENDING,
                RetryCount = 0,
                NextRetryAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow
            };
            await _outboxRepository.AddAsync(outboxMessage, cancellationToken);

            var dispatchEvent = doc.TransitionTo(
                DocumentStatus.DISPATCH_PENDING,
                "DISPATCH_CREATED",
                JsonSerializer.Serialize(new { dispatchKey, mode = _outputOptions.Mode }));
            await _documentRepository.AddEventAsync(dispatchEvent, cancellationToken);
        }

        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new ApproveReviewResponse
        {
            Approved = true,
            DocId = doc.DocId,
            Status = doc.Status.ToString(),
            BlockingErrorCount = validation.BlockingErrorCount,
            WarningCount = validation.WarningCount,
            Issues = validation.Issues,
            FinalJson = doc.FinalJson,
            AuditRecordsCreated = auditRecords.Count
        };
    }

    public async Task<RejectReviewResponse> RejectAsync(
        string docId,
        RejectReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new ArgumentException("Rejection reason is required.", nameof(request.Reason));
        }

        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (doc.Status != DocumentStatus.PENDING_REVIEW)
        {
            throw new InvalidOperationException($"Document '{docId}' is in status '{doc.Status}'. Only PENDING_REVIEW documents can be rejected.");
        }

        var reviewer = NormalizeReviewer(request.Reviewer);
        doc.ReviewAudits.Add(new ReviewAudit
        {
            DocId = doc.DocId,
            Reviewer = reviewer,
            Action = "REJECT",
            Note = request.Reason.Trim(),
            CreatedAt = DateTime.UtcNow
        });

        var rejectEvent = doc.TransitionTo(
            DocumentStatus.REJECTED,
            "DOCUMENT_REJECTED",
            JsonSerializer.Serialize(new { reviewer, reason = request.Reason.Trim() }));
        await _documentRepository.AddEventAsync(rejectEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new RejectReviewResponse
        {
            DocId = doc.DocId,
            Status = doc.Status.ToString(),
            Reason = request.Reason.Trim()
        };
    }

    private static List<ReviewAudit> BuildFieldDiffAudits(
        string docId,
        string? reviewer,
        string? originalDraftJson,
        string submittedJson,
        string? note)
    {
        var audits = new List<ReviewAudit>();
        if (string.IsNullOrWhiteSpace(originalDraftJson))
        {
            return audits;
        }

        try
        {
            using var oldDoc = JsonDocument.Parse(originalDraftJson);
            using var newDoc = JsonDocument.Parse(submittedJson);

            var scalarFields = new[]
            {
                "bookingNo", "shipper", "consignee", "notifyParty",
                "portOfLoading", "portOfDischarge", "totalGrossWeight"
            };

            foreach (var field in scalarFields)
            {
                var hasOld = oldDoc.RootElement.TryGetProperty(field, out var oldEl);
                var hasNew = newDoc.RootElement.TryGetProperty(field, out var newEl);
                if (!hasOld && !hasNew) continue;

                var oldNorm = hasOld ? JsonSerializer.Serialize(oldEl) : "null";
                var newNorm = hasNew ? JsonSerializer.Serialize(newEl) : "null";

                if (!string.Equals(oldNorm, newNorm, StringComparison.Ordinal))
                {
                    string? evJson = null;
                    if (hasNew && newEl.ValueKind == JsonValueKind.Object && newEl.TryGetProperty("evidence", out var evEl))
                    {
                        evJson = JsonSerializer.Serialize(evEl);
                    }

                    audits.Add(new ReviewAudit
                    {
                        DocId = docId,
                        Reviewer = reviewer,
                        Action = "FIELD_MODIFIED",
                        FieldPath = field,
                        OldValueJson = oldNorm,
                        NewValueJson = newNorm,
                        EvidenceJson = evJson,
                        Note = note,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }

            // Compare containers block as a whole if changed
            var hasOldC = oldDoc.RootElement.TryGetProperty("containers", out var oldC);
            var hasNewC = newDoc.RootElement.TryGetProperty("containers", out var newC);
            if (hasOldC || hasNewC)
            {
                var oldCNorm = hasOldC ? JsonSerializer.Serialize(oldC) : "null";
                var newCNorm = hasNewC ? JsonSerializer.Serialize(newC) : "null";
                if (!string.Equals(oldCNorm, newCNorm, StringComparison.Ordinal))
                {
                    audits.Add(new ReviewAudit
                    {
                        DocId = docId,
                        Reviewer = reviewer,
                        Action = "FIELD_MODIFIED",
                        FieldPath = "containers",
                        OldValueJson = oldCNorm,
                        NewValueJson = newCNorm,
                        Note = note,
                        CreatedAt = DateTime.UtcNow
                    });
                }
            }
        }
        catch
        {
            // If original draft was unparseable JSON, skip field-level diff gracefully
        }

        return audits;
    }

    private static List<ValidationIssue> ParseValidationIssues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<ValidationIssue>();
        try
        {
            return JsonSerializer.Deserialize<List<ValidationIssue>>(json, CamelCaseOptions) ?? new List<ValidationIssue>();
        }
        catch
        {
            return new List<ValidationIssue>();
        }
    }

    private static JsonElement? ParseJsonElement(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeReviewer(string? reviewer)
    {
        return string.IsNullOrWhiteSpace(reviewer) ? "reviewer_local" : reviewer.Trim();
    }
}
