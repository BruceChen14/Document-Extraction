using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Services;

public class DocumentValidationService
{
    private readonly IDocumentRepository _documentRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDeterministicValidator _validator;

    public DocumentValidationService(
        IDocumentRepository documentRepository,
        IFileStorageService fileStorageService,
        IDeterministicValidator validator)
    {
        _documentRepository = documentRepository;
        _fileStorageService = fileStorageService;
        _validator = validator;
    }

    public async Task<ValidateDocumentApiResponse> ValidateDocumentAsync(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (doc.Status != DocumentStatus.EXTRACTED)
        {
            throw new InvalidOperationException($"Document '{docId}' is in status '{doc.Status}'. Only EXTRACTED documents can run validation gate.");
        }

        if (string.IsNullOrWhiteSpace(doc.DocReprPath) || !_fileStorageService.Exists(doc.DocReprPath))
        {
            throw new InvalidOperationException($"DocumentRepresentation file missing for document '{docId}'.");
        }

        if (string.IsNullOrWhiteSpace(doc.DraftJson))
        {
            throw new InvalidOperationException($"DraftJson is empty for document '{docId}'.");
        }

        // Load DocumentRepresentation and run pure C# deterministic validation
        var reprJson = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
        var representation = JsonSerializer.Deserialize<DocumentRepresentationDto>(reprJson)
            ?? throw new InvalidDataException($"Failed to deserialize DocumentRepresentation for '{docId}'.");

        var validation = _validator.Validate(
            doc.DraftJson,
            representation,
            doc.TargetSchema,
            doc.SchemaVersion,
            allowManualOrigin: false);

        var issuesJson = JsonSerializer.Serialize(validation.Issues, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        });
        doc.ValidationErrors = issuesJson;

        var valEvent = new DocumentEvent
        {
            DocId = doc.DocId,
            EventType = "VALIDATION_COMPLETED",
            FromStatus = doc.Status.ToString(),
            ToStatus = doc.Status.ToString(),
            DetailsJson = JsonSerializer.Serialize(new
            {
                validatorVersion = validation.ValidatorVersion,
                isAutoApprovable = validation.IsAutoApprovable,
                blockingErrorCount = validation.BlockingErrorCount,
                warningCount = validation.WarningCount,
                errorCodes = validation.Issues.Select(i => i.ErrorCode).Distinct().ToList()
            }),
            CreatedAt = DateTime.UtcNow
        };
        await _documentRepository.AddEventAsync(valEvent, cancellationToken);

        if (validation.IsAutoApprovable)
        {
            doc.FinalJson = validation.NormalizedFinalJson;
            var approveEvent = doc.TransitionTo(
                DocumentStatus.AUTO_APPROVED,
                "AUTO_APPROVED",
                JsonSerializer.Serialize(new { validatorVersion = validation.ValidatorVersion }));
            await _documentRepository.AddEventAsync(approveEvent, cancellationToken);
        }
        else
        {
            var reviewEvent = doc.TransitionTo(
                DocumentStatus.PENDING_REVIEW,
                "REVIEW_REQUIRED",
                JsonSerializer.Serialize(new
                {
                    validatorVersion = validation.ValidatorVersion,
                    blockingErrorCount = validation.BlockingErrorCount,
                    warningCount = validation.WarningCount
                }));
            await _documentRepository.AddEventAsync(reviewEvent, cancellationToken);
        }

        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new ValidateDocumentApiResponse
        {
            DocId = doc.DocId,
            Status = doc.Status.ToString(),
            ValidatorVersion = validation.ValidatorVersion,
            IsAutoApprovable = validation.IsAutoApprovable,
            BlockingErrorCount = validation.BlockingErrorCount,
            WarningCount = validation.WarningCount,
            Issues = validation.Issues,
            FinalJson = doc.FinalJson
        };
    }
}
