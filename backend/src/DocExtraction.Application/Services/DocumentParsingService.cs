using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Services;

public class DocumentParsingService
{
    private readonly IDocumentRepository _documentRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly IDocumentParserClient _parserClient;
    private readonly DocumentIngestionService _ingestionService;
    private readonly ISchemaRegistry? _schemaRegistry;

    public DocumentParsingService(
        IDocumentRepository documentRepository,
        IFileStorageService fileStorageService,
        IDocumentParserClient parserClient,
        DocumentIngestionService ingestionService,
        ISchemaRegistry? schemaRegistry = null)
    {
        _documentRepository = documentRepository;
        _fileStorageService = fileStorageService;
        _parserClient = parserClient;
        _ingestionService = ingestionService;
        _schemaRegistry = schemaRegistry;
    }

    public async Task<ParseDocumentApiResponse> ParseDocumentAsync(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (!_fileStorageService.Exists(doc.RawFilePath))
        {
            throw new FileNotFoundException($"Raw source file for document '{docId}' does not exist.");
        }

        // 1. Short transaction: RECEIVED (or PROCESSING_FAILED) -> PARSING
        doc.ProcessingError = null;
        doc.ErrorStage = null;
        var startEvent = doc.TransitionTo(DocumentStatus.PARSING, "PARSING_STARTED");
        await _documentRepository.AddEventAsync(startEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        // 2. Prepare paths & invoke Python Parser CLI OUTSIDE any DB transaction
        var reprRelativePath = _fileStorageService.PrepareRepresentationPath(doc.DocId);
        var reprFullPath = _fileStorageService.GetFullPath(reprRelativePath);
        var rawFullPath = _fileStorageService.GetFullPath(doc.RawFilePath);
        var attachmentsDir = _fileStorageService.PrepareAttachmentsDirectory(doc.DocId);

        var parseReq = new ParseDocumentRequest
        {
            DocId = doc.DocId,
            RawFileFullPath = rawFullPath,
            OutputJsonFullPath = reprFullPath,
            AttachmentsDirFullPath = attachmentsDir,
            TargetSchema = doc.TargetSchema,
            SchemaVersion = doc.SchemaVersion,
            SourceTypeHint = doc.SourceType.ToString()
        };

        ParseDocumentResult result;
        try
        {
            result = await _parserClient.ParseAsync(parseReq, cancellationToken);
        }
        catch (Exception ex)
        {
            result = new ParseDocumentResult
            {
                Success = false,
                ErrorCode = "PARSER_ERROR",
                ErrorMessage = ex.Message
            };
        }

        // 3. Re-load document and commit outcome in short transaction
        doc = (await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken))!;

        if (!result.Success)
        {
            doc.ErrorStage = "PARSING";
            doc.ProcessingError = $"{result.ErrorCode}: {result.ErrorMessage}";
            var failDetails = JsonSerializer.Serialize(new
            {
                errorCode = result.ErrorCode,
                errorMessage = result.ErrorMessage
            });
            var failEvent = doc.TransitionTo(DocumentStatus.PROCESSING_FAILED, "PARSING_FAILED", failDetails);
            await _documentRepository.AddEventAsync(failEvent, cancellationToken);
            await _documentRepository.SaveChangesAsync(cancellationToken);

            return new ParseDocumentApiResponse
            {
                DocId = doc.DocId,
                Status = doc.Status.ToString(),
                SourceType = doc.SourceType.ToString(),
                ErrorCode = result.ErrorCode,
                ErrorMessage = result.ErrorMessage
            };
        }

        // Update effective source type if parser detected scanned PDF
        if (!string.IsNullOrWhiteSpace(result.EffectiveSourceType) &&
            Enum.TryParse<SourceType>(result.EffectiveSourceType, ignoreCase: true, out var parsedSourceType))
        {
            doc.SourceType = parsedSourceType;
        }

        doc.DocReprPath = reprRelativePath;

        var schemaSpec = _schemaRegistry?.GetSpec(doc.TargetSchema, doc.SchemaVersion);
        var shouldIngestAttachments = schemaSpec?.IngestEmailAttachments ?? true;

        var createdAttachmentDocIds = new List<string>();
        if (shouldIngestAttachments)
        {
            foreach (var att in result.Attachments)
            {
                if (!att.IsSupported || string.IsNullOrWhiteSpace(att.SavedPath) || !File.Exists(att.SavedPath))
                {
                    continue;
                }

                await using var attStream = File.OpenRead(att.SavedPath);
                var childResp = await _ingestionService.IngestAsync(new UploadDocumentRequest
                {
                    FileStream = attStream,
                    FileName = att.Filename,
                    TargetSchema = doc.TargetSchema,
                    SchemaVersion = doc.SchemaVersion,
                    IdempotencyKey = att.SuggestedIdempotencyKey,
                    ParentDocId = doc.DocId,
                    SourceType = SourceType.EMAIL_ATTACHMENT
                }, cancellationToken);

                createdAttachmentDocIds.Add(childResp.DocId);
            }
        }

        var successDetails = JsonSerializer.Serialize(new
        {
            representationPath = reprRelativePath,
            sourceType = doc.SourceType.ToString(),
            pageCount = result.PageCount,
            attachmentCount = result.Attachments.Count,
            createdAttachmentDocIds,
            warnings = result.Warnings
        });

        var successEvent = doc.TransitionTo(DocumentStatus.PARSED, "PARSING_SUCCEEDED", successDetails);
        await _documentRepository.AddEventAsync(successEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new ParseDocumentApiResponse
        {
            DocId = doc.DocId,
            Status = doc.Status.ToString(),
            SourceType = doc.SourceType.ToString(),
            RepresentationPath = reprRelativePath,
            PageCount = result.PageCount,
            CreatedAttachmentDocIds = createdAttachmentDocIds,
            Warnings = result.Warnings
        };
    }

    public async Task<ParseDocumentApiResponse> RetryFailedDocumentAsync(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        if (doc.Status != DocumentStatus.PROCESSING_FAILED)
        {
            throw new InvalidOperationException($"Document '{docId}' is in status '{doc.Status}' and cannot be retried.");
        }

        var retryEvent = new Domain.Entities.DocumentEvent
        {
            DocId = doc.DocId,
            EventType = "DOCUMENT_RETRIED",
            FromStatus = doc.Status.ToString(),
            ToStatus = doc.Status.ToString(),
            DetailsJson = JsonSerializer.Serialize(new { previousErrorStage = doc.ErrorStage }),
            CreatedAt = DateTime.UtcNow
        };
        await _documentRepository.AddEventAsync(retryEvent, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        if (string.Equals(doc.ErrorStage, "PARSING", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(doc.DocReprPath))
        {
            return await ParseDocumentAsync(docId, cancellationToken);
        }

        throw new NotSupportedException($"Retry for error stage '{doc.ErrorStage}' will be enabled in subsequent phases.");
    }
}
