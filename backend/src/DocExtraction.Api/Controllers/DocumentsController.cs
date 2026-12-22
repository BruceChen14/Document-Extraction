using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Application.Services;
using DocExtraction.Domain.Enums;
using Microsoft.AspNetCore.Mvc;

namespace DocExtraction.Api.Controllers;

public class DocumentUploadForm
{
    public IFormFile File { get; set; } = null!;
    public string TargetSchema { get; set; } = "SI_V1";
    public string SchemaVersion { get; set; } = "1.0";
}

public sealed class ReclassifyDocumentRequest
{
    public string TargetSchema { get; set; } = string.Empty;
    public string? SchemaVersion { get; set; }
    public string? Reviewer { get; set; }
    public bool AutoExtract { get; set; } = false;
}

public sealed class UpdateTemplateGroupRequest
{
    public string? TemplateGroup { get; set; }
}

[ApiController]
[Route("api/[controller]")]
public class DocumentsController : ControllerBase
{
    private static readonly JsonSerializerOptions CamelCaseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly DocumentIngestionService _ingestionService;
    private readonly DocumentParsingService _parsingService;
    private readonly ITaskRuntime _taskRuntime;
    private readonly DocumentValidationService _validationService;
    private readonly IDocumentRepository _documentRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly ISchemaRegistry _schemaRegistry;
    private readonly ILogger<DocumentsController> _logger;

    public DocumentsController(
        DocumentIngestionService ingestionService,
        DocumentParsingService parsingService,
        ITaskRuntime taskRuntime,
        DocumentValidationService validationService,
        IDocumentRepository documentRepository,
        IFileStorageService fileStorageService,
        ISchemaRegistry schemaRegistry,
        ILogger<DocumentsController> logger)
    {
        _ingestionService = ingestionService;
        _parsingService = parsingService;
        _taskRuntime = taskRuntime;
        _validationService = validationService;
        _documentRepository = documentRepository;
        _fileStorageService = fileStorageService;
        _schemaRegistry = schemaRegistry;
        _logger = logger;
    }

    [HttpPost("upload")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(UploadDocumentResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(UploadDocumentResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Upload(
        [FromForm] DocumentUploadForm form,
        CancellationToken cancellationToken = default)
    {
        var file = form?.File;
        if (file == null || file.Length == 0)
        {
            return BadRequest(new { error = "File is required and cannot be empty." });
        }

        string? idempotencyKey = null;
        if (Request.Headers.TryGetValue("Idempotency-Key", out var headerKey) && !string.IsNullOrWhiteSpace(headerKey))
        {
            idempotencyKey = headerKey.ToString();
        }

        try
        {
            await using var stream = file.OpenReadStream();
            var request = new UploadDocumentRequest
            {
                FileStream = stream,
                FileName = file.FileName,
                TargetSchema = form!.TargetSchema,
                SchemaVersion = form.SchemaVersion,
                IdempotencyKey = idempotencyKey
            };

            var result = await _ingestionService.IngestAsync(request, cancellationToken);
            if (result.IsDuplicate)
            {
                _logger.LogInformation("Duplicate document detected with key {Key}, docId {DocId}", idempotencyKey, result.DocId);
                return Ok(result);
            }

            _logger.LogInformation("Document successfully ingested with docId {DocId}", result.DocId);
            return StatusCode(StatusCodes.Status201Created, result);
        }
        catch (NotSupportedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet]
    public async Task<IActionResult> GetDocuments(
        [FromQuery] DocumentStatus? status,
        [FromQuery] SourceType? sourceType,
        [FromQuery] string? targetSchema,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 100) pageSize = 20;

        var total = await _documentRepository.CountDocumentsAsync(status, sourceType, targetSchema, cancellationToken);
        var docs = await _documentRepository.QueryDocumentsAsync(status, sourceType, targetSchema, page, pageSize, cancellationToken);

        var dtos = docs.Select(d => new DocumentDto
        {
            DocId = d.DocId,
            ParentDocId = d.ParentDocId,
            IdempotencyKey = d.IdempotencyKey,
            SourceType = d.SourceType.ToString(),
            TargetSchema = d.TargetSchema,
            SchemaVersion = d.SchemaVersion,
            OriginalFilename = d.OriginalFilename,
            Sha256 = d.Sha256,
            Status = d.Status.ToString(),
            ProcessingError = d.ProcessingError,
            ErrorStage = d.ErrorStage,
            ReceivedAt = d.ReceivedAt,
            ParsedAt = d.ParsedAt,
            ExtractedAt = d.ExtractedAt,
            AutoApprovedAt = d.AutoApprovedAt,
            HumanApprovedAt = d.HumanApprovedAt,
            DispatchedAt = d.DispatchedAt
        }).ToList();

        return Ok(new
        {
            total,
            page,
            pageSize,
            items = dtos
        });
    }

    [HttpGet("{docId}")]
    public async Task<IActionResult> GetDocumentById(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document with ID '{docId}' not found." });
        }

        return Ok(new
        {
            docId = doc.DocId,
            parentDocId = doc.ParentDocId,
            idempotencyKey = doc.IdempotencyKey,
            sourceType = doc.SourceType.ToString(),
            targetSchema = doc.TargetSchema,
            schemaVersion = doc.SchemaVersion,
            originalFilename = doc.OriginalFilename,
            sha256 = doc.Sha256,
            status = doc.Status.ToString(),
            modelName = doc.ModelName,
            modelProfileId = doc.ModelProfileId,
            inferenceMode = doc.InferenceMode,
            promptVersion = doc.PromptVersion,
            templateGroup = doc.TemplateGroup,
            classificationJson = doc.ClassificationJson,
            draftJson = doc.DraftJson,
            verifiedExtractionJson = doc.VerifiedExtractionJson,
            finalJson = doc.FinalJson,
            validationErrors = doc.ValidationErrors,
            processingError = doc.ProcessingError,
            errorStage = doc.ErrorStage,
            receivedAt = doc.ReceivedAt,
            parsedAt = doc.ParsedAt,
            extractedAt = doc.ExtractedAt,
            autoApprovedAt = doc.AutoApprovedAt,
            humanApprovedAt = doc.HumanApprovedAt,
            dispatchedAt = doc.DispatchedAt,
            events = doc.Events.Select(e => new
            {
                e.EventId,
                e.EventType,
                e.FromStatus,
                e.ToStatus,
                e.DetailsJson,
                e.CreatedAt
            }),
            reviewAudits = doc.ReviewAudits.Select(a => new
            {
                a.AuditId,
                a.Reviewer,
                a.Action,
                a.FieldPath,
                a.OldValueJson,
                a.NewValueJson,
                a.EvidenceJson,
                a.Note,
                a.CreatedAt
            }),
            outboxMessages = doc.OutboxMessages.Select(OutboxDispatcherService.ToDto)
        });
    }

    [HttpGet("{docId}/events")]
    public async Task<IActionResult> GetEvents(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: true, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document with ID '{docId}' not found." });
        }

        var events = doc.Events.OrderBy(e => e.CreatedAt).Select(e => new
        {
            e.EventId,
            e.EventType,
            e.FromStatus,
            e.ToStatus,
            e.DetailsJson,
            e.CreatedAt
        });

        return Ok(events);
    }

    [HttpPost("{docId}/parse")]
    [ProducesResponseType(typeof(ParseDocumentApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ParseDocument(string docId, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _parsingService.ParseDocumentAsync(docId, cancellationToken);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (DocExtraction.Domain.Exceptions.InvalidStateTransitionException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpPatch("{docId}/template-group")]
    public async Task<IActionResult> UpdateTemplateGroup(
        string docId,
        [FromBody] UpdateTemplateGroupRequest request,
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document '{docId}' not found." });
        }

        doc.TemplateGroup = string.IsNullOrWhiteSpace(request?.TemplateGroup)
            ? null
            : request.TemplateGroup.Trim();
        doc.UpdatedAt = DateTime.UtcNow;
        await _documentRepository.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            docId = doc.DocId,
            templateGroup = doc.TemplateGroup
        });
    }

    [HttpPost("{docId}/classify")]
    [ProducesResponseType(typeof(TaskExecutionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ClassifyDocument(
        string docId,
        [FromQuery] bool dryRun = false,
        [FromQuery] bool disableLlmFallback = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var correlationId = HttpContext?.Items["CorrelationId"]?.ToString() ?? HttpContext?.TraceIdentifier;
            var result = await _taskRuntime.DispatchAsync(
                new TaskExecutionContext
                {
                    ExecutionId = string.Empty,
                    TaskId = ShippingDocumentClassifyTaskHandler.TaskIdValue,
                    CorrelationId = correlationId,
                    DocId = docId,
                    DryRun = dryRun,
                    Parameters = new Dictionary<string, object?>
                    {
                        ["disableLlmFallback"] = disableLlmFallback
                    }
                },
                cancellationToken);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("{docId}/reclassify")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReclassifyDocument(
        string docId,
        [FromBody] ReclassifyDocumentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.TargetSchema))
        {
            return BadRequest(new { error = "TargetSchema is required for reclassification." });
        }

        var normalizedSchema = request.TargetSchema.Trim().ToUpperInvariant();
        var spec = _schemaRegistry.GetSpec(normalizedSchema, request.SchemaVersion)
            ?? _schemaRegistry.GetSpec(normalizedSchema);
        if (spec == null || !spec.Enabled)
        {
            return BadRequest(new { error = $"Target schema '{request.TargetSchema}' is not registered or is disabled." });
        }

        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document '{docId}' not found." });
        }

        if (doc.Status != DocumentStatus.PENDING_REVIEW && doc.Status != DocumentStatus.PARSED)
        {
            return Conflict(new
            {
                error = $"Document '{docId}' is in status '{doc.Status}'. Only PENDING_REVIEW or PARSED documents can be reclassified."
            });
        }

        var previousSchema = doc.TargetSchema;
        doc.TargetSchema = spec.TargetSchema;
        doc.SchemaVersion = spec.SchemaVersion;
        doc.ValidationErrors = null;
        doc.ProcessingError = null;
        doc.ErrorStage = null;
        doc.DraftJson = null;

        var details = JsonSerializer.Serialize(new
        {
            previousSchema,
            newSchema = spec.TargetSchema,
            schemaVersion = spec.SchemaVersion,
            reviewer = string.IsNullOrWhiteSpace(request.Reviewer) ? "reviewer_local" : request.Reviewer.Trim()
        });

        if (doc.Status == DocumentStatus.PENDING_REVIEW)
        {
            var transitionEv = doc.TransitionTo(DocumentStatus.PARSED, "DOCUMENT_RECLASSIFIED", details);
            await _documentRepository.AddEventAsync(transitionEv, cancellationToken);
        }
        else
        {
            await _documentRepository.AddEventAsync(new Domain.Entities.DocumentEvent
            {
                DocId = doc.DocId,
                EventType = "DOCUMENT_RECLASSIFIED",
                FromStatus = doc.Status.ToString(),
                ToStatus = doc.Status.ToString(),
                DetailsJson = details,
                CreatedAt = DateTime.UtcNow
            }, cancellationToken);
        }

        await _documentRepository.SaveChangesAsync(cancellationToken);

        ExtractDocumentApiResponse? extraction = null;
        if (request.AutoExtract && !string.IsNullOrWhiteSpace(doc.DocReprPath))
        {
            extraction = await DispatchExtractTaskAsync(docId, null, null, null, cancellationToken);
        }

        return Ok(new
        {
            docId = doc.DocId,
            previousSchema,
            targetSchema = doc.TargetSchema,
            schemaVersion = doc.SchemaVersion,
            status = extraction?.Status ?? doc.Status.ToString(),
            extraction
        });
    }

    [HttpPost("{docId}/extract")]
    [ProducesResponseType(typeof(ExtractDocumentApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ExtractDocument(
        string docId,
        [FromQuery] string? model = null,
        [FromQuery] bool? useFewShot = null,
        [FromQuery] string? modelProfile = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await DispatchExtractTaskAsync(docId, model, useFewShot, modelProfile, cancellationToken);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (DocExtraction.Domain.Exceptions.InvalidStateTransitionException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("{docId}/validate")]
    [ProducesResponseType(typeof(ValidateDocumentApiResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ValidateDocument(string docId, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _validationService.ValidateDocumentAsync(docId, cancellationToken);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpGet("{docId}/derived-text")]
    public async Task<IActionResult> GetDerivedText(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document with ID '{docId}' not found." });
        }

        if (string.IsNullOrWhiteSpace(doc.DerivedTextPath) || !_fileStorageService.Exists(doc.DerivedTextPath))
        {
            return NotFound(new { error = $"DerivedText has not been generated for '{docId}'." });
        }

        var text = await _fileStorageService.ReadAllTextAsync(doc.DerivedTextPath, cancellationToken);
        return Content(text, "text/plain; charset=utf-8");
    }

    [HttpPost("{docId}/retry")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RetryDocument(string docId, CancellationToken cancellationToken = default)
    {
        try
        {
            var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
            if (doc == null)
            {
                return NotFound(new { error = $"Document '{docId}' not found." });
            }

            if (doc.Status == DocumentStatus.PROCESSING_FAILED &&
                string.Equals(doc.ErrorStage, "EXTRACTION", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(doc.DocReprPath))
            {
                var retryResult = await DispatchExtractTaskAsync(docId, null, null, doc.ModelProfileId, cancellationToken);
                return Ok(retryResult);
            }

            var result = await _parsingService.RetryFailedDocumentAsync(docId, cancellationToken);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (NotSupportedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{docId}/representation")]
    public async Task<IActionResult> GetRepresentation(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document with ID '{docId}' not found." });
        }

        if (string.IsNullOrWhiteSpace(doc.DocReprPath) || !_fileStorageService.Exists(doc.DocReprPath))
        {
            return NotFound(new { error = $"DocumentRepresentation has not been generated for '{docId}'." });
        }

        var stream = _fileStorageService.OpenRead(doc.DocReprPath);
        return File(stream, "application/json; charset=utf-8");
    }

    [HttpGet("{docId}/source")]
    public async Task<IActionResult> GetSourceFile(string docId, CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            return NotFound(new { error = $"Document with ID '{docId}' not found." });
        }

        if (!_fileStorageService.Exists(doc.RawFilePath))
        {
            return NotFound(new { error = "Raw document file does not exist on storage." });
        }

        var stream = _fileStorageService.OpenRead(doc.RawFilePath);
        var contentType = GetContentType(doc.OriginalFilename ?? "file.bin");
        return File(stream, contentType, doc.OriginalFilename ?? "download.bin");
    }

    private async Task<ExtractDocumentApiResponse> DispatchExtractTaskAsync(
        string docId,
        string? modelOverride,
        bool? useFewShot,
        string? modelProfile,
        CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(modelOverride))
        {
            parameters["modelOverride"] = modelOverride;
        }
        if (useFewShot.HasValue)
        {
            parameters["useFewShot"] = useFewShot.Value;
        }

        var correlationId = HttpContext?.Items["CorrelationId"]?.ToString() ?? HttpContext?.TraceIdentifier;
        var executionResult = await _taskRuntime.DispatchAsync(
            new TaskExecutionContext
            {
                ExecutionId = string.Empty,
                TaskId = ShippingDocumentExtractTaskHandler.TaskIdValue,
                CorrelationId = correlationId,
                DocId = docId,
                ModelProfileOverride = modelProfile,
                DryRun = false,
                Parameters = parameters
            },
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(executionResult.OutputJson))
        {
            var deserialized = JsonSerializer.Deserialize<ExtractDocumentApiResponse>(
                executionResult.OutputJson,
                CamelCaseJsonOptions);
            if (deserialized != null)
            {
                return deserialized;
            }
        }

        return new ExtractDocumentApiResponse
        {
            DocId = docId,
            Status = executionResult.Success ? "EXTRACTED" : "PROCESSING_FAILED",
            ModelName = executionResult.ResolvedModelName,
            ModelProfileId = executionResult.ModelProfileId,
            InferenceMode = executionResult.InferenceMode,
            DurationMs = executionResult.DurationMs,
            ErrorCode = executionResult.ErrorCode,
            ErrorMessage = executionResult.ErrorMessage
        };
    }

    private static string GetContentType(string filename)
    {
        var ext = Path.GetExtension(filename).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => "application/pdf",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".eml" => "message/rfc822",
            ".msg" => "application/vnd.ms-outlook",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".json" => "application/json",
            _ => "application/octet-stream"
        };
    }
}
