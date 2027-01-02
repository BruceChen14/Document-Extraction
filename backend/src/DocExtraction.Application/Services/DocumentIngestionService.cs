using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;

namespace DocExtraction.Application.Services;

public class DocumentIngestionService
{
    private readonly IDocumentRepository _documentRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly ISchemaRegistry? _schemaRegistry;

    public DocumentIngestionService(
        IDocumentRepository documentRepository,
        IFileStorageService fileStorageService,
        ISchemaRegistry? schemaRegistry = null)
    {
        _documentRepository = documentRepository;
        _fileStorageService = fileStorageService;
        _schemaRegistry = schemaRegistry;
    }

    public async Task<UploadDocumentResponse> IngestAsync(UploadDocumentRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.TargetSchema))
        {
            throw new ArgumentException("Target schema must be specified.", nameof(request.TargetSchema));
        }

        // Dynamic Schema Registry validation (supports TargetSchema = "AUTO" for V2-3 auto-classification)
        var normalizedSchema = request.TargetSchema.Trim().ToUpperInvariant();
        var rawVer = string.IsNullOrWhiteSpace(request.SchemaVersion) ? "1.0" : request.SchemaVersion.Trim();
        var schemaVersion = rawVer == "1" ? "1.0" : rawVer;

        if (normalizedSchema == "AUTO")
        {
            schemaVersion = "1.0";
        }
        else if (_schemaRegistry != null)
        {
            var spec = _schemaRegistry.GetSpec(normalizedSchema);
            if (spec == null || !spec.Enabled)
            {
                var supported = string.Join(", ", _schemaRegistry.ListSchemas().Select(s => s.TargetSchema));
                throw new NotSupportedException(
                    $"Target schema '{request.TargetSchema}' is not supported or is disabled. Supported schemas: {supported}, AUTO.");
            }

            if (!_schemaRegistry.IsSupported(normalizedSchema, schemaVersion))
            {
                throw new NotSupportedException(
                    $"Schema version '{request.SchemaVersion}' is not supported for '{normalizedSchema}'. Supported version: {spec.SchemaVersion}.");
            }

            schemaVersion = spec.SchemaVersion;
        }
        else
        {
            if (normalizedSchema != "SI_V1")
            {
                throw new NotSupportedException($"Target schema '{request.TargetSchema}' is not supported. Supported schemas: SI_V1, AUTO.");
            }
            if (schemaVersion != "1.0")
            {
                throw new NotSupportedException($"Schema version '{request.SchemaVersion}' is not supported for '{normalizedSchema}'. Supported versions: 1.0.");
            }
        }

        // 1. Save file to storage and calculate SHA-256
        var (relativePath, _, sha256) = await _fileStorageService.SaveRawFileAsync(request.FileStream, request.FileName, cancellationToken);

        // 2. Resolve Idempotency Key
        var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? $"upload:{sha256}"
            : request.IdempotencyKey.Trim();

        // 3. Check for existing document with this idempotency key
        var existingDoc = await _documentRepository.GetByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
        if (existingDoc != null)
        {
            return new UploadDocumentResponse
            {
                DocId = existingDoc.DocId,
                Status = existingDoc.Status,
                IsDuplicate = true,
                Sha256 = existingDoc.Sha256
            };
        }

        // 4. Resolve Source Type
        var sourceType = request.SourceType ?? DetectSourceType(request.FileName);

        // 5. Generate Doc ID
        var docId = $"DOC-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

        // 6. Build Document entity
        var document = new Document
        {
            DocId = docId,
            ParentDocId = request.ParentDocId,
            IdempotencyKey = idempotencyKey,
            SourceType = sourceType,
            TargetSchema = normalizedSchema,
            SchemaVersion = schemaVersion,
            OriginalFilename = request.FileName,
            Sha256 = sha256,
            RawFilePath = relativePath,
            ReceivedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var initialEvent = new DocumentEvent
        {
            DocId = docId,
            EventType = "DOCUMENT_RECEIVED",
            FromStatus = null,
            ToStatus = DocumentStatus.RECEIVED.ToString(),
            DetailsJson = JsonSerializer.Serialize(new
            {
                originalFilename = request.FileName,
                sha256,
                idempotencyKey,
                sourceType = sourceType.ToString(),
                targetSchema = normalizedSchema
            }),
            CreatedAt = DateTime.UtcNow
        };
        document.Events.Add(initialEvent);

        await _documentRepository.AddAsync(document, cancellationToken);
        await _documentRepository.SaveChangesAsync(cancellationToken);

        return new UploadDocumentResponse
        {
            DocId = docId,
            Status = document.Status,
            IsDuplicate = false,
            Sha256 = sha256
        };
    }

    private static SourceType DetectSourceType(string filename)
    {
        var ext = Path.GetExtension(filename).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => SourceType.PDF_NATIVE,
            ".eml" or ".msg" => SourceType.EMAIL,
            ".docx" => SourceType.DOCX,
            ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" => SourceType.IMAGE,
            _ => throw new NotSupportedException($"Unsupported file type '{ext}'. Supported extensions: .pdf, .docx, .eml, .msg, .png, .jpg, .jpeg.")
        };
    }
}
