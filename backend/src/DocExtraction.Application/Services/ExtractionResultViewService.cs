using System.Text.Json;
using DocExtraction.Application.DomainCore;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.SchemaSpec;
using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Services;

/// <summary>
/// Builds table-column-driven views of model extraction results (Draft, Verified/Final, Projected DB rows,
/// and live Dry-Run model trials) directly from each schema's spec.json + SQLite DDL definitions.
/// </summary>
public sealed class ExtractionResultViewService
{
    private static readonly JsonSerializerOptions CaseInsensitiveOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IDocumentRepository _documentRepository;
    private readonly ISchemaRegistry _schemaRegistry;
    private readonly IProjectionLinkRepository _projectionLinkRepository;
    private readonly ITaskExecutionRepository _taskExecutionRepository;
    private readonly IFileStorageService _fileStorageService;
    private readonly ITableMetadataReader _tableMetadataReader;
    private readonly IModelExtractionRunStore _modelRunStore;
    private readonly ITaskRuntime _taskRuntime;

    public ExtractionResultViewService(
        IDocumentRepository documentRepository,
        ISchemaRegistry schemaRegistry,
        IProjectionLinkRepository projectionLinkRepository,
        ITaskExecutionRepository taskExecutionRepository,
        IFileStorageService fileStorageService,
        ITableMetadataReader tableMetadataReader,
        IModelExtractionRunStore modelRunStore,
        ITaskRuntime taskRuntime)
    {
        _documentRepository = documentRepository;
        _schemaRegistry = schemaRegistry;
        _projectionLinkRepository = projectionLinkRepository;
        _taskExecutionRepository = taskExecutionRepository;
        _fileStorageService = fileStorageService;
        _tableMetadataReader = tableMetadataReader;
        _modelRunStore = modelRunStore;
        _taskRuntime = taskRuntime;
    }

    public async Task<ExtractionResultListResponse> ListResultsAsync(
        string? targetSchema = null,
        DocumentStatus? status = null,
        string? modelProfileId = null,
        string? search = null,
        bool onlyWithResults = false,
        bool onlyMultiModel = false,
        int page = 1,
        int pageSize = 30,
        CancellationToken cancellationToken = default,
        string? templateGroup = null,
        string? ingestionSource = null,
        string? requiredModels = null,
        string? goodsMode = null,
        string? sourceTag = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 200) pageSize = 30;

        // Fetch bounded pool (platform runs locally with hundreds to low thousands of docs)
        var allDocs = await _documentRepository.QueryDocumentsAsync(
            status: status,
            sourceType: null,
            targetSchema: string.IsNullOrWhiteSpace(targetSchema) ? null : targetSchema.Trim(),
            page: 1,
            pageSize: 1000,
            cancellationToken: cancellationToken);

        var docIds = allDocs.Select(d => d.DocId).ToList();
        var links = await _projectionLinkRepository.GetByDocIdsAsync(docIds, cancellationToken);
        var linkByDoc = links
            .GroupBy(l => l.DocId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.UpdatedAt).First(), StringComparer.Ordinal);

        var allModelRuns = await _modelRunStore.GetSummariesByDocIdsAsync(docIds, cancellationToken);
        var runsByDoc = allModelRuns
            .GroupBy(r => r.DocId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // Collect available facet options from the schema-scoped pool for clean UI dropdowns
        var availableTemplates = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var availableProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var availableSourceTags = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in allDocs)
        {
            if (!string.IsNullOrWhiteSpace(d.TemplateGroup)) availableTemplates.Add(d.TemplateGroup.Trim());
            if (!string.IsNullOrWhiteSpace(d.ModelProfileId)) availableProfiles.Add(d.ModelProfileId.Trim());
        }
        foreach (var mr in allModelRuns)
        {
            if (!string.IsNullOrWhiteSpace(mr.ModelProfileId)) availableProfiles.Add(mr.ModelProfileId.Trim());
            if (!string.IsNullOrWhiteSpace(mr.SourceTag)) availableSourceTags.Add(mr.SourceTag.Trim());
        }

        var filtered = new List<ExtractionResultSummaryDto>();
        var searchNorm = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var profileNorm = string.IsNullOrWhiteSpace(modelProfileId) ? null : modelProfileId.Trim();
        var templateNorm = string.IsNullOrWhiteSpace(templateGroup) ? null : templateGroup.Trim();
        var sourceNorm = string.IsNullOrWhiteSpace(ingestionSource) ? null : ingestionSource.Trim().ToUpperInvariant();
        var goodsModeNorm = string.IsNullOrWhiteSpace(goodsMode) ? null : goodsMode.Trim().ToUpperInvariant();
        var sourceTagNorm = string.IsNullOrWhiteSpace(sourceTag) ? null : sourceTag.Trim();
        var requiredModelList = string.IsNullOrWhiteSpace(requiredModels)
            ? Array.Empty<string>()
            : requiredModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var doc in allDocs)
        {
            var hasDraft = !string.IsNullOrWhiteSpace(doc.DraftJson);
            var hasFinal = !string.IsNullOrWhiteSpace(doc.FinalJson) || !string.IsNullOrWhiteSpace(doc.VerifiedExtractionJson);
            linkByDoc.TryGetValue(doc.DocId, out var link);
            var hasProjected = link != null;
            runsByDoc.TryGetValue(doc.DocId, out var docRuns);
            docRuns ??= new List<ModelExtractionRunRecord>();
            var docIngestionSource = (!string.IsNullOrWhiteSpace(doc.ModelProfileId) || !string.IsNullOrWhiteSpace(doc.ModelName))
                ? "LLM_PRIMARY"
                : "GT_IMPORT";

            if (onlyWithResults && !hasDraft && !hasFinal && !hasProjected && docRuns.Count == 0)
            {
                continue;
            }

            if (onlyMultiModel && docRuns.Count == 0)
            {
                continue;
            }

            if (templateNorm != null && !string.Equals(doc.TemplateGroup, templateNorm, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (sourceNorm != null)
            {
                if (sourceNorm == "LLM_PRIMARY" && docIngestionSource != "LLM_PRIMARY") continue;
                if (sourceNorm == "GT_IMPORT" && docIngestionSource != "GT_IMPORT") continue;
                if (sourceNorm == "HAS_PK_RUNS" && docRuns.Count == 0) continue;
            }

            if (sourceTagNorm != null && !docRuns.Any(r => string.Equals(r.SourceTag, sourceTagNorm, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (profileNorm != null)
            {
                var matchesProfile =
                    string.Equals(doc.ModelProfileId, profileNorm, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(doc.ModelName, profileNorm, StringComparison.OrdinalIgnoreCase) ||
                    docRuns.Any(r =>
                        string.Equals(r.ModelProfileId, profileNorm, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(r.ModelName, profileNorm, StringComparison.OrdinalIgnoreCase));
                if (!matchesProfile)
                {
                    continue;
                }
            }

            if (requiredModelList.Length > 0)
            {
                var allReqPresent = requiredModelList.All(req =>
                    string.Equals(doc.ModelProfileId, req, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(doc.ModelName, req, StringComparison.OrdinalIgnoreCase) ||
                    docRuns.Any(r =>
                        string.Equals(r.ModelProfileId, req, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(r.ModelName, req, StringComparison.OrdinalIgnoreCase)));
                if (!allReqPresent)
                {
                    continue;
                }
            }

            var spec = _schemaRegistry.GetSpec(doc.TargetSchema, doc.SchemaVersion)
                ?? _schemaRegistry.GetSpec(doc.TargetSchema);

            var issues = ParseValidationIssues(doc.ValidationErrors);
            var (headerPreview, childCounts) = BuildSummaryPreview(doc, spec);

            if (goodsModeNorm != null)
            {
                childCounts.TryGetValue("goods", out var gCount);
                if (goodsModeNorm == "SINGLE" && gCount != 1) continue;
                if (goodsModeNorm == "MULTI" && gCount < 2) continue;
            }

            if (searchNorm != null)
            {
                var matchesSearch =
                    ContainsIgnoreCase(doc.DocId, searchNorm) ||
                    ContainsIgnoreCase(doc.OriginalFilename, searchNorm) ||
                    ContainsIgnoreCase(doc.TargetSchema, searchNorm) ||
                    ContainsIgnoreCase(doc.ModelName, searchNorm) ||
                    ContainsIgnoreCase(doc.ModelProfileId, searchNorm) ||
                    ContainsIgnoreCase(doc.TemplateGroup, searchNorm) ||
                    docRuns.Any(r => ContainsIgnoreCase(r.ModelProfileId, searchNorm) || ContainsIgnoreCase(r.ModelName, searchNorm)) ||
                    headerPreview.Values.Any(v => ContainsIgnoreCase(v, searchNorm));

                if (!matchesSearch)
                {
                    continue;
                }
            }

            filtered.Add(new ExtractionResultSummaryDto
            {
                DocId = doc.DocId,
                OriginalFilename = doc.OriginalFilename,
                SourceType = doc.SourceType.ToString(),
                TargetSchema = doc.TargetSchema,
                SchemaVersion = doc.SchemaVersion,
                Status = doc.Status.ToString(),
                IngestionSource = docIngestionSource,
                ModelName = doc.ModelName,
                ModelProfileId = doc.ModelProfileId,
                InferenceMode = doc.InferenceMode,
                PromptVersion = doc.PromptVersion,
                TemplateGroup = doc.TemplateGroup,
                ReceivedAt = doc.ReceivedAt,
                ExtractedAt = doc.ExtractedAt,
                DispatchedAt = doc.DispatchedAt,
                HasDraft = hasDraft,
                HasFinal = hasFinal,
                HasProjectedTables = hasProjected,
                ProjectedHeaderTable = link?.TargetTable ?? spec?.Header.TargetTable,
                ProjectedHeaderPk = ExtractPkDisplayValue(link?.TargetPkJson),
                BlockingErrorCount = issues.Count(i => i.Severity == ValidationSeverity.BLOCKING_ERROR),
                WarningCount = issues.Count(i => i.Severity == ValidationSeverity.WARNING),
                HeaderPreview = headerPreview,
                ChildCounts = childCounts,
                ModelRuns = docRuns.Select(r => new ModelRunSummaryDto
                {
                    ModelProfileId = r.ModelProfileId,
                    ModelName = r.ModelName,
                    InferenceMode = r.InferenceMode,
                    DurationMs = r.DurationMs,
                    PromptTokens = r.PromptTokens,
                    CompletionTokens = r.CompletionTokens,
                    LeafNormF1 = r.LeafNormF1,
                    BlockingErrorCount = r.BlockingErrorCount,
                    WarningCount = r.WarningCount,
                    Success = r.Success,
                    ErrorCode = r.ErrorCode,
                    SourceTag = r.SourceTag,
                    CreatedAt = r.CreatedAt
                }).ToList()
            });
        }

        // Prioritize documents with saved multi-model runs first when onlyMultiModel or requiredModels is requested
        if (onlyMultiModel || requiredModelList.Length > 0)
        {
            filtered = filtered
                .OrderByDescending(x => x.ModelRuns.Count)
                .ThenByDescending(x => x.ReceivedAt)
                .ToList();
        }

        var total = filtered.Count;
        var pageItems = filtered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        return new ExtractionResultListResponse
        {
            Total = total,
            Page = page,
            PageSize = pageSize,
            AvailableTemplateGroups = availableTemplates.ToList(),
            AvailableModelProfiles = availableProfiles.OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            AvailableSourceTags = availableSourceTags.ToList(),
            Items = pageItems
        };
    }

    public async Task<TableDrivenExtractionResultResponse> GetResultDetailAsync(
        string docId,
        bool includeRepresentation = true,
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        var spec = _schemaRegistry.GetSpec(doc.TargetSchema, doc.SchemaVersion)
            ?? _schemaRegistry.GetSpec(doc.TargetSchema);

        var issues = ParseValidationIssues(doc.ValidationErrors);

        // Load DDL column info and projected SQLite rows when spec exists
        var ddlColumnsByTable = new Dictionary<string, IReadOnlyList<DatabaseTableColumnInfo>>(StringComparer.OrdinalIgnoreCase);
        var projectedRowsByTable = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.OrdinalIgnoreCase);
        string? projectedHeaderPkDisplay = null;

        if (spec != null)
        {
            await LoadDdlAndProjectedRowsAsync(
                doc,
                spec,
                ddlColumnsByTable,
                projectedRowsByTable,
                pk => projectedHeaderPkDisplay = pk,
                cancellationToken);
        }

        var tables = spec != null
            ? BuildTableSections(
                spec,
                doc.DraftJson,
                doc.VerifiedExtractionJson,
                doc.FinalJson,
                issues,
                ddlColumnsByTable,
                projectedRowsByTable,
                doc.DocId,
                projectedHeaderPkDisplay)
            : new List<TableResultSectionDto>();

        var savedRuns = await _modelRunStore.GetByDocIdAsync(doc.DocId, cancellationToken);
        var modelRunDtos = new List<ModelRunTableResultDto>(savedRuns.Count);
        foreach (var run in savedRuns)
        {
            var runIssues = ParseValidationIssues(run.ValidationIssuesJson);
            var runTables = spec != null && !string.IsNullOrWhiteSpace(run.DraftJson)
                ? BuildTableSections(
                    spec,
                    draftJson: run.DraftJson,
                    verifiedExtractionJson: doc.VerifiedExtractionJson,
                    finalJson: doc.FinalJson,
                    issues: runIssues,
                    ddlColumnsByTable: ddlColumnsByTable,
                    projectedRowsByTable: new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.OrdinalIgnoreCase),
                    docId: doc.DocId,
                    projectedHeaderPk: projectedHeaderPkDisplay)
                : new List<TableResultSectionDto>();

            modelRunDtos.Add(new ModelRunTableResultDto
            {
                ModelProfileId = run.ModelProfileId,
                ModelName = run.ModelName,
                InferenceMode = run.InferenceMode,
                DurationMs = run.DurationMs,
                PromptTokens = run.PromptTokens,
                CompletionTokens = run.CompletionTokens,
                LeafNormF1 = run.LeafNormF1,
                BlockingErrorCount = run.BlockingErrorCount,
                WarningCount = run.WarningCount,
                Success = run.Success,
                ErrorCode = run.ErrorCode,
                SourceTag = run.SourceTag,
                CreatedAt = run.CreatedAt,
                Tables = runTables
            });
        }

        var executions = await _taskExecutionRepository.QueryAsync(
            docId: doc.DocId,
            taskId: null,
            isDryRun: null,
            limit: 20,
            cancellationToken: cancellationToken);

        JsonElement? reprElement = null;
        if (includeRepresentation && !string.IsNullOrWhiteSpace(doc.DocReprPath) && _fileStorageService.Exists(doc.DocReprPath))
        {
            var reprText = await _fileStorageService.ReadAllTextAsync(doc.DocReprPath, cancellationToken);
            reprElement = ParseJsonElement(reprText);
        }

        return new TableDrivenExtractionResultResponse
        {
            DocId = doc.DocId,
            OriginalFilename = doc.OriginalFilename,
            SourceType = doc.SourceType.ToString(),
            TargetSchema = doc.TargetSchema,
            SchemaVersion = doc.SchemaVersion,
            SchemaDisplayName = spec?.DisplayName ?? doc.TargetSchema,
            SchemaDescription = spec?.Description,
            Status = doc.Status.ToString(),
            ModelName = doc.ModelName,
            ModelProfileId = doc.ModelProfileId,
            InferenceMode = doc.InferenceMode,
            PromptVersion = doc.PromptVersion,
            TemplateGroup = doc.TemplateGroup,
            ReceivedAt = doc.ReceivedAt,
            ExtractedAt = doc.ExtractedAt,
            DispatchedAt = doc.DispatchedAt,
            HasDraft = !string.IsNullOrWhiteSpace(doc.DraftJson),
            HasFinal = !string.IsNullOrWhiteSpace(doc.FinalJson) || !string.IsNullOrWhiteSpace(doc.VerifiedExtractionJson),
            HasProjectedTables = projectedRowsByTable.Values.Any(r => r.Count > 0),
            HeaderTargetTable = spec?.Header.TargetTable,
            ProjectedHeaderPk = projectedHeaderPkDisplay,
            ValidationIssues = issues,
            Tables = tables,
            ModelRuns = modelRunDtos,
            TaskExecutions = executions.Select(e => new TaskExecutionBriefDto
            {
                ExecutionId = e.ExecutionId,
                TaskId = e.TaskId,
                ModelProfileId = e.ModelProfileId,
                ModelName = e.ModelName,
                InferenceMode = e.InferenceMode,
                IsDryRun = e.IsDryRun,
                Status = e.Status,
                DurationMs = e.DurationMs,
                PromptTokens = e.PromptTokens,
                CompletionTokens = e.CompletionTokens,
                ErrorCode = e.ErrorCode,
                CreatedAt = e.CreatedAt
            }).ToList(),
            Representation = reprElement
        };
    }

    public async Task<DryRunTableExtractionResponse> ExecuteDryRunTableViewAsync(
        string docId,
        string? modelProfileOverride,
        string? correlationId,
        CancellationToken cancellationToken = default)
    {
        var doc = await _documentRepository.GetByIdAsync(docId, includeDetails: false, cancellationToken);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document '{docId}' not found.");
        }

        var execResult = await _taskRuntime.DispatchAsync(
            new TaskExecutionContext
            {
                ExecutionId = string.Empty,
                TaskId = ShippingDocumentExtractTaskHandler.TaskIdValue,
                CorrelationId = correlationId,
                DocId = doc.DocId,
                TargetSchema = doc.TargetSchema,
                SchemaVersion = doc.SchemaVersion,
                ModelProfileOverride = string.IsNullOrWhiteSpace(modelProfileOverride) ? null : modelProfileOverride.Trim(),
                DryRun = true
            },
            cancellationToken);

        string? draftJson = null;
        string? normalizedFinalJson = null;
        var issues = new List<ValidationIssue>();

        if (!string.IsNullOrWhiteSpace(execResult.OutputJson))
        {
            try
            {
                using var payloadDoc = JsonDocument.Parse(execResult.OutputJson);
                var root = payloadDoc.RootElement;
                if (root.TryGetProperty("draftJson", out var dj) && dj.ValueKind == JsonValueKind.String)
                {
                    draftJson = dj.GetString();
                }
                if (root.TryGetProperty("validation", out var valEl) && valEl.ValueKind == JsonValueKind.Object)
                {
                    if (valEl.TryGetProperty("normalizedFinalJson", out var nfj) && nfj.ValueKind == JsonValueKind.String)
                    {
                        normalizedFinalJson = nfj.GetString();
                    }
                    if (valEl.TryGetProperty("issues", out var issEl) && issEl.ValueKind == JsonValueKind.Array)
                    {
                        issues = JsonSerializer.Deserialize<List<ValidationIssue>>(issEl.GetRawText(), CaseInsensitiveOptions)
                            ?? new List<ValidationIssue>();
                    }
                }
            }
            catch
            {
                // Ignore malformed payload parsing errors
            }
        }

        var spec = _schemaRegistry.GetSpec(doc.TargetSchema, doc.SchemaVersion)
            ?? _schemaRegistry.GetSpec(doc.TargetSchema);

        var tables = new List<TableResultSectionDto>();
        if (spec != null)
        {
            var ddlColumnsByTable = new Dictionary<string, IReadOnlyList<DatabaseTableColumnInfo>>(StringComparer.OrdinalIgnoreCase);
            await LoadDdlColumnsOnlyAsync(spec, ddlColumnsByTable, cancellationToken);

            // Compare live dry-run draft against stored verified/final (if any) so user can inspect differences
            tables = BuildTableSections(
                spec,
                draftJson: draftJson,
                verifiedExtractionJson: doc.VerifiedExtractionJson,
                finalJson: normalizedFinalJson ?? doc.FinalJson,
                issues: issues,
                ddlColumnsByTable: ddlColumnsByTable,
                projectedRowsByTable: new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.OrdinalIgnoreCase),
                docId: doc.DocId,
                projectedHeaderPk: null);
        }

        var blockingCount = issues.Count(i => i.Severity == ValidationSeverity.BLOCKING_ERROR);
        var warningCount = issues.Count(i => i.Severity == ValidationSeverity.WARNING);

        // Persist every live dry-run so it stays available for side-by-side comparison
        if (!string.IsNullOrWhiteSpace(execResult.ModelProfileId))
        {
            await _modelRunStore.UpsertAsync(new ModelExtractionRunRecord
            {
                DocId = doc.DocId,
                TargetSchema = doc.TargetSchema,
                ModelProfileId = execResult.ModelProfileId!,
                ModelName = execResult.ResolvedModelName,
                InferenceMode = execResult.InferenceMode,
                DraftJson = draftJson,
                ValidationIssuesJson = issues.Count > 0 ? JsonSerializer.Serialize(issues) : null,
                DurationMs = execResult.DurationMs,
                PromptTokens = execResult.PromptTokens,
                CompletionTokens = execResult.CompletionTokens,
                BlockingErrorCount = blockingCount,
                WarningCount = warningCount,
                Success = execResult.Success,
                ErrorCode = execResult.ErrorCode,
                SourceTag = "live_dry_run",
                CreatedAt = DateTime.UtcNow
            }, cancellationToken);
        }

        return new DryRunTableExtractionResponse
        {
            DocId = doc.DocId,
            TargetSchema = doc.TargetSchema,
            SchemaVersion = doc.SchemaVersion,
            Success = execResult.Success,
            ModelProfileId = execResult.ModelProfileId,
            ModelName = execResult.ResolvedModelName,
            InferenceMode = execResult.InferenceMode,
            DurationMs = execResult.DurationMs,
            PromptTokens = execResult.PromptTokens,
            CompletionTokens = execResult.CompletionTokens,
            BlockingErrorCount = blockingCount,
            WarningCount = warningCount,
            ErrorCode = execResult.ErrorCode,
            ErrorMessage = execResult.ErrorMessage,
            ValidationIssues = issues,
            Tables = tables
        };
    }

    public static List<TableResultSectionDto> BuildTableSections(
        DocumentSchemaSpec spec,
        string? draftJson,
        string? verifiedExtractionJson,
        string? finalJson,
        IReadOnlyList<ValidationIssue> issues,
        IReadOnlyDictionary<string, IReadOnlyList<DatabaseTableColumnInfo>> ddlColumnsByTable,
        IReadOnlyDictionary<string, List<Dictionary<string, object?>>> projectedRowsByTable,
        string docId,
        string? projectedHeaderPk)
    {
        var sections = new List<TableResultSectionDto>();

        using var draftDoc = TryParseJson(draftJson);
        using var verifiedDoc = TryParseJson(verifiedExtractionJson);
        using var finalDoc = TryParseJson(finalJson);

        JsonElement? draftRoot = draftDoc?.RootElement;
        JsonElement? verifiedRoot = verifiedDoc?.RootElement;
        JsonElement? finalDataRoot = TryGetFinalDataElement(finalDoc?.RootElement);

        // 1. Header Table Section
        var headerTableName = string.IsNullOrWhiteSpace(spec.Header.TargetTable)
            ? $"{spec.TargetSchema}_HEADER"
            : spec.Header.TargetTable!;

        ddlColumnsByTable.TryGetValue(headerTableName, out var headerDdlCols);
        projectedRowsByTable.TryGetValue(headerTableName, out var headerProjectedRows);

        var headerColumns = BuildHeaderColumnDefs(spec.Header, headerDdlCols);
        var headerModelRows = draftRoot.HasValue
            ? new List<TableRowDto>
            {
                BuildHeaderRow(
                    headerColumns,
                    spec,
                    draftRoot.Value,
                    finalDataRoot,
                    issues,
                    compareAgainstDraftRoot: null,
                    docId: docId,
                    headerPk: projectedHeaderPk)
            }
            : new List<TableRowDto>();

        var headerFinalRows = new List<TableRowDto>();
        if (verifiedRoot.HasValue)
        {
            headerFinalRows.Add(BuildHeaderRow(
                headerColumns,
                spec,
                verifiedRoot.Value,
                finalDataRoot,
                issues,
                compareAgainstDraftRoot: draftRoot,
                docId: docId,
                headerPk: projectedHeaderPk));
        }
        else if (finalDataRoot.HasValue)
        {
            headerFinalRows.Add(BuildHeaderRowFromNormalizedData(
                headerColumns,
                spec,
                finalDataRoot.Value,
                draftRoot,
                issues,
                docId,
                projectedHeaderPk));
        }

        sections.Add(new TableResultSectionDto
        {
            TableName = headerTableName,
            Role = "HEADER",
            GroupKey = "header",
            DisplayLabel = $"{spec.DisplayName} — Header ({headerTableName})",
            PrimaryKeyColumn = spec.Header.PrimaryKey?.Column,
            Required = true,
            Columns = headerColumns,
            ModelRows = headerModelRows,
            FinalRows = headerFinalRows,
            ProjectedDbRows = headerProjectedRows ?? new List<Dictionary<string, object?>>()
        });

        // 2. Child Table Sections
        foreach (var group in spec.ChildGroups)
        {
            var childTableName = string.IsNullOrWhiteSpace(group.TargetTable)
                ? $"{spec.TargetSchema}_{group.Key.ToUpperInvariant()}"
                : group.TargetTable!;

            ddlColumnsByTable.TryGetValue(childTableName, out var childDdlCols);
            projectedRowsByTable.TryGetValue(childTableName, out var childProjectedRows);

            var childColumns = BuildChildColumnDefs(group, childDdlCols);

            var draftItems = ExtractChildDraftItems(draftRoot, group.Key);
            var verifiedItems = ExtractChildDraftItems(verifiedRoot, group.Key);
            var normalizedItems = ExtractChildNormalizedItems(finalDataRoot, group.Key);

            var modelRows = new List<TableRowDto>();
            for (int i = 0; i < draftItems.Count; i++)
            {
                var normItem = i < normalizedItems.Count ? normalizedItems[i] : (JsonElement?)null;
                modelRows.Add(BuildChildRow(
                    rowIndex: i + 1,
                    columns: childColumns,
                    spec: spec,
                    group: group,
                    itemEl: draftItems[i],
                    normalizedItemEl: normItem,
                    issues: issues,
                    compareAgainstDraftItem: null,
                    docId: docId,
                    headerPk: projectedHeaderPk));
            }

            var finalRows = new List<TableRowDto>();
            if (verifiedItems.Count > 0)
            {
                for (int i = 0; i < verifiedItems.Count; i++)
                {
                    var normItem = i < normalizedItems.Count ? normalizedItems[i] : (JsonElement?)null;
                    var draftCompare = i < draftItems.Count ? draftItems[i] : (JsonElement?)null;
                    finalRows.Add(BuildChildRow(
                        rowIndex: i + 1,
                        columns: childColumns,
                        spec: spec,
                        group: group,
                        itemEl: verifiedItems[i],
                        normalizedItemEl: normItem,
                        issues: issues,
                        compareAgainstDraftItem: draftCompare,
                        docId: docId,
                        headerPk: projectedHeaderPk));
                }
            }
            else if (normalizedItems.Count > 0)
            {
                for (int i = 0; i < normalizedItems.Count; i++)
                {
                    var draftCompare = i < draftItems.Count ? draftItems[i] : (JsonElement?)null;
                    finalRows.Add(BuildChildRowFromNormalizedData(
                        rowIndex: i + 1,
                        columns: childColumns,
                        spec: spec,
                        group: group,
                        normalizedItemEl: normalizedItems[i],
                        compareAgainstDraftItem: draftCompare,
                        issues: issues,
                        docId: docId,
                        headerPk: projectedHeaderPk));
                }
            }

            sections.Add(new TableResultSectionDto
            {
                TableName = childTableName,
                Role = "CHILD",
                GroupKey = group.Key,
                DisplayLabel = group.Label,
                ForeignKeyColumn = group.ForeignKeyColumn,
                LineNoColumn = group.LineNoColumn,
                Required = group.Required,
                Columns = childColumns,
                ModelRows = modelRows,
                FinalRows = finalRows,
                ProjectedDbRows = childProjectedRows ?? new List<Dictionary<string, object?>>()
            });
        }

        return sections;
    }

    private async Task LoadDdlColumnsOnlyAsync(
        DocumentSchemaSpec spec,
        Dictionary<string, IReadOnlyList<DatabaseTableColumnInfo>> ddlColumnsByTable,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(spec.Header.TargetTable))
        {
            try
            {
                ddlColumnsByTable[spec.Header.TargetTable!] =
                    await _tableMetadataReader.GetTableColumnsAsync(spec.Header.TargetTable!, cancellationToken);
            }
            catch
            {
                // Ignore if table doesn't exist yet
            }
        }

        foreach (var group in spec.ChildGroups)
        {
            if (string.IsNullOrWhiteSpace(group.TargetTable)) continue;
            try
            {
                ddlColumnsByTable[group.TargetTable!] =
                    await _tableMetadataReader.GetTableColumnsAsync(group.TargetTable!, cancellationToken);
            }
            catch
            {
                // Ignore if table doesn't exist yet
            }
        }
    }

    private async Task LoadDdlAndProjectedRowsAsync(
        Document doc,
        DocumentSchemaSpec spec,
        Dictionary<string, IReadOnlyList<DatabaseTableColumnInfo>> ddlColumnsByTable,
        Dictionary<string, List<Dictionary<string, object?>>> projectedRowsByTable,
        Action<string?> setProjectedPkDisplay,
        CancellationToken cancellationToken)
    {
        await LoadDdlColumnsOnlyAsync(spec, ddlColumnsByTable, cancellationToken);

        var headerTable = spec.Header.TargetTable;
        if (string.IsNullOrWhiteSpace(headerTable)) return;

        var pkCol = spec.Header.PrimaryKey?.Column ?? "id";
        object? resolvedPk = null;

        var link = await _projectionLinkRepository.GetAsync(doc.DocId, spec.TargetSchema, headerTable, cancellationToken);
        if (link != null)
        {
            resolvedPk = ExtractPkObject(link.TargetPkJson);
        }

        List<Dictionary<string, object?>> headerRows = new();
        if (resolvedPk != null)
        {
            headerRows = await _tableMetadataReader.QueryHeaderRowsAsync(headerTable, pkCol, resolvedPk, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(spec.Header.IdempotencyColumn))
        {
            headerRows = await _tableMetadataReader.QueryHeaderRowsAsync(headerTable, spec.Header.IdempotencyColumn!, doc.DocId, cancellationToken);
            if (headerRows.Count > 0 && headerRows[0].TryGetValue(pkCol, out var foundPk))
            {
                resolvedPk = foundPk;
            }
        }

        if (resolvedPk != null)
        {
            setProjectedPkDisplay(resolvedPk.ToString());
        }

        if (headerRows.Count > 0)
        {
            projectedRowsByTable[headerTable] = headerRows;
        }

        foreach (var group in spec.ChildGroups)
        {
            if (string.IsNullOrWhiteSpace(group.TargetTable) || string.IsNullOrWhiteSpace(group.ForeignKeyColumn))
            {
                continue;
            }

            var parentKeySource = (group.ParentKeySource ?? "HEADER_PK").Trim().ToUpperInvariant();
            object? parentKeyVal = parentKeySource == "DOC_ID" ? doc.DocId : resolvedPk;
            if (parentKeyVal == null) continue;

            var childRows = await _tableMetadataReader.QueryChildRowsAsync(
                group.TargetTable!,
                group.ForeignKeyColumn!,
                parentKeyVal,
                group.LineNoColumn,
                cancellationToken);

            projectedRowsByTable[group.TargetTable!] = childRows;
        }
    }

    private static List<TableColumnDefDto> BuildHeaderColumnDefs(
        HeaderSpec header,
        IReadOnlyList<DatabaseTableColumnInfo>? ddlCols)
    {
        var pkCol = header.PrimaryKey?.Column;
        var fieldByCol = new Dictionary<string, (FieldSpec Field, bool IsRaw)>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in header.Fields)
        {
            if (!string.IsNullOrWhiteSpace(f.Column))
            {
                fieldByCol[f.Column!] = (f, false);
            }
            if (!string.IsNullOrWhiteSpace(f.RawColumn))
            {
                fieldByCol[f.RawColumn!] = (f, true);
            }
        }

        return MergeDdlAndSpecColumns(
            ddlCols,
            header.Fields,
            header.ConstantColumns,
            fieldByCol,
            pkColumn: pkCol,
            fkColumn: null,
            lineNoColumn: null);
    }

    private static List<TableColumnDefDto> BuildChildColumnDefs(
        ChildGroupSpec group,
        IReadOnlyList<DatabaseTableColumnInfo>? ddlCols)
    {
        var fieldByCol = new Dictionary<string, (FieldSpec Field, bool IsRaw)>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in group.Fields)
        {
            if (!string.IsNullOrWhiteSpace(f.Column))
            {
                fieldByCol[f.Column!] = (f, false);
            }
            if (!string.IsNullOrWhiteSpace(f.RawColumn))
            {
                fieldByCol[f.RawColumn!] = (f, true);
            }
        }

        return MergeDdlAndSpecColumns(
            ddlCols,
            group.Fields,
            group.ConstantColumns,
            fieldByCol,
            pkColumn: null,
            fkColumn: group.ForeignKeyColumn,
            lineNoColumn: group.LineNoColumn);
    }

    private static List<TableColumnDefDto> MergeDdlAndSpecColumns(
        IReadOnlyList<DatabaseTableColumnInfo>? ddlCols,
        IReadOnlyList<FieldSpec> specFields,
        IReadOnlyDictionary<string, string>? constantColumns,
        Dictionary<string, (FieldSpec Field, bool IsRaw)> fieldByCol,
        string? pkColumn,
        string? fkColumn,
        string? lineNoColumn)
    {
        var result = new List<TableColumnDefDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddColumn(string colName, string sqlType, bool notNull, bool ddlPk)
        {
            if (!seen.Add(colName)) return;

            var isPk = ddlPk || (!string.IsNullOrWhiteSpace(pkColumn) && string.Equals(colName, pkColumn, StringComparison.OrdinalIgnoreCase));
            var isFk = !string.IsNullOrWhiteSpace(fkColumn) && string.Equals(colName, fkColumn, StringComparison.OrdinalIgnoreCase);
            var isSeq = !string.IsNullOrWhiteSpace(lineNoColumn) && string.Equals(colName, lineNoColumn, StringComparison.OrdinalIgnoreCase);
            string? constTemplate = null;
            var isConst = constantColumns != null && constantColumns.TryGetValue(colName, out constTemplate);

            if (fieldByCol.TryGetValue(colName, out var mapped))
            {
                result.Add(new TableColumnDefDto
                {
                    ColumnName = colName,
                    SqlType = sqlType,
                    Nullable = !notNull && !mapped.Field.Required,
                    FieldKey = mapped.Field.Key,
                    Label = mapped.IsRaw ? $"{mapped.Field.Label} (Raw)" : mapped.Field.Label,
                    Description = mapped.Field.Description,
                    DataType = mapped.IsRaw ? "string" : mapped.Field.DataType,
                    Required = mapped.Field.Required && !mapped.IsRaw,
                    IsPrimaryKey = isPk,
                    IsForeignKey = isFk,
                    IsSequence = isSeq,
                    IsConstant = isConst,
                    IsMapped = true,
                    IsRawColumn = mapped.IsRaw,
                    RequiresInternalMapping = !mapped.IsRaw && mapped.Field.RequiresInternalMapping,
                    InternalMappingNote = mapped.IsRaw ? null : mapped.Field.InternalMappingNote,
                    ConstantTemplate = constTemplate,
                    AllowedValues = mapped.IsRaw ? null : mapped.Field.AllowedValues
                });
            }
            else
            {
                result.Add(new TableColumnDefDto
                {
                    ColumnName = colName,
                    SqlType = sqlType,
                    Nullable = !notNull,
                    FieldKey = null,
                    Label = isPk ? "Primary Key"
                          : isFk ? "Header FK"
                          : isSeq ? "Line Seq"
                          : isConst ? "System Constant"
                          : colName,
                    Description = isConst ? $"Constant template: {constTemplate}" : null,
                    DataType = sqlType.Contains("INT", StringComparison.OrdinalIgnoreCase) || sqlType.Contains("REAL", StringComparison.OrdinalIgnoreCase)
                        ? "number"
                        : "string",
                    Required = isPk || isFk || isSeq,
                    IsPrimaryKey = isPk,
                    IsForeignKey = isFk,
                    IsSequence = isSeq,
                    IsConstant = isConst,
                    IsMapped = isPk || isFk || isSeq || isConst,
                    IsRawColumn = false,
                    ConstantTemplate = constTemplate
                });
            }
        }

        // First: honor exact DDL column ordering when SQLite table exists
        if (ddlCols != null && ddlCols.Count > 0)
        {
            foreach (var c in ddlCols.OrderBy(x => x.Ordinal))
            {
                AddColumn(c.Name, c.SqlType, c.NotNull, c.IsPrimaryKey);
            }
        }
        else
        {
            // Fallback when table has not been created yet: build order from spec.json
            if (!string.IsNullOrWhiteSpace(pkColumn))
            {
                AddColumn(pkColumn!, "INTEGER", true, true);
            }
            if (!string.IsNullOrWhiteSpace(fkColumn))
            {
                AddColumn(fkColumn!, "INTEGER", true, false);
            }
            if (!string.IsNullOrWhiteSpace(lineNoColumn))
            {
                AddColumn(lineNoColumn!, "INTEGER", true, false);
            }
        }

        // Ensure every spec field column is included even if DDL was missing a column
        foreach (var f in specFields)
        {
            var colName = string.IsNullOrWhiteSpace(f.Column) ? f.Key : f.Column!;
            var inferredSqlType = InferSqlType(f.DataType);
            AddColumn(colName, inferredSqlType, f.Required, false);

            if (!string.IsNullOrWhiteSpace(f.RawColumn))
            {
                AddColumn(f.RawColumn!, "TEXT", false, false);
            }
        }

        if (constantColumns != null)
        {
            foreach (var kv in constantColumns)
            {
                AddColumn(kv.Key, "TEXT", false, false);
            }
        }

        return result;
    }

    private static TableRowDto BuildHeaderRow(
        IReadOnlyList<TableColumnDefDto> columns,
        DocumentSchemaSpec spec,
        JsonElement sourceRoot,
        JsonElement? normalizedDataRoot,
        IReadOnlyList<ValidationIssue> issues,
        JsonElement? compareAgainstDraftRoot,
        string docId,
        string? headerPk)
    {
        var row = new TableRowDto { RowIndex = 1 };
        foreach (var col in columns)
        {
            row.Cells[col.ColumnName] = BuildCell(
                col,
                fieldPath: col.FieldKey,
                sourceContainer: sourceRoot,
                normalizedContainer: normalizedDataRoot,
                compareAgainstContainer: compareAgainstDraftRoot,
                issues: issues,
                spec: spec,
                docId: docId,
                headerPk: headerPk,
                rowIndex: 1);
        }
        return row;
    }

    private static TableRowDto BuildHeaderRowFromNormalizedData(
        IReadOnlyList<TableColumnDefDto> columns,
        DocumentSchemaSpec spec,
        JsonElement normalizedDataRoot,
        JsonElement? compareAgainstDraftRoot,
        IReadOnlyList<ValidationIssue> issues,
        string docId,
        string? headerPk)
    {
        var row = new TableRowDto { RowIndex = 1 };
        foreach (var col in columns)
        {
            row.Cells[col.ColumnName] = BuildCellFromNormalizedOnly(
                col,
                fieldPath: col.FieldKey,
                normalizedContainer: normalizedDataRoot,
                compareAgainstContainer: compareAgainstDraftRoot,
                issues: issues,
                spec: spec,
                docId: docId,
                headerPk: headerPk,
                rowIndex: 1);
        }
        return row;
    }

    private static TableRowDto BuildChildRow(
        int rowIndex,
        IReadOnlyList<TableColumnDefDto> columns,
        DocumentSchemaSpec spec,
        ChildGroupSpec group,
        JsonElement itemEl,
        JsonElement? normalizedItemEl,
        IReadOnlyList<ValidationIssue> issues,
        JsonElement? compareAgainstDraftItem,
        string docId,
        string? headerPk)
    {
        var row = new TableRowDto { RowIndex = rowIndex };
        foreach (var col in columns)
        {
            var fieldPath = col.FieldKey != null
                ? $"{group.Key}.items[{rowIndex - 1}].{col.FieldKey}"
                : null;

            row.Cells[col.ColumnName] = BuildCell(
                col,
                fieldPath: fieldPath,
                sourceContainer: itemEl,
                normalizedContainer: normalizedItemEl,
                compareAgainstContainer: compareAgainstDraftItem,
                issues: issues,
                spec: spec,
                docId: docId,
                headerPk: headerPk,
                rowIndex: rowIndex);
        }
        return row;
    }

    private static TableRowDto BuildChildRowFromNormalizedData(
        int rowIndex,
        IReadOnlyList<TableColumnDefDto> columns,
        DocumentSchemaSpec spec,
        ChildGroupSpec group,
        JsonElement normalizedItemEl,
        JsonElement? compareAgainstDraftItem,
        IReadOnlyList<ValidationIssue> issues,
        string docId,
        string? headerPk)
    {
        var row = new TableRowDto { RowIndex = rowIndex };
        foreach (var col in columns)
        {
            var fieldPath = col.FieldKey != null
                ? $"{group.Key}.items[{rowIndex - 1}].{col.FieldKey}"
                : null;

            row.Cells[col.ColumnName] = BuildCellFromNormalizedOnly(
                col,
                fieldPath: fieldPath,
                normalizedContainer: normalizedItemEl,
                compareAgainstContainer: compareAgainstDraftItem,
                issues: issues,
                spec: spec,
                docId: docId,
                headerPk: headerPk,
                rowIndex: rowIndex);
        }
        return row;
    }

    private static TableCellDto BuildCell(
        TableColumnDefDto col,
        string? fieldPath,
        JsonElement sourceContainer,
        JsonElement? normalizedContainer,
        JsonElement? compareAgainstContainer,
        IReadOnlyList<ValidationIssue> issues,
        DocumentSchemaSpec spec,
        string docId,
        string? headerPk,
        int rowIndex)
    {
        if (col.FieldKey == null)
        {
            return BuildSystemOrUnmappedCell(col, spec, docId, headerPk, rowIndex);
        }

        var (rawVal, status, origin, evidence) = ReadExtractionField(sourceContainer, col.FieldKey);
        var normalizedVal = normalizedContainer.HasValue
            ? ReadNormalizedColumnValue(normalizedContainer.Value, col)
            : null;

        bool changedFromModel = false;
        string? modelValue = null;
        if (compareAgainstContainer.HasValue)
        {
            var (draftVal, _, _, _) = ReadExtractionField(compareAgainstContainer.Value, col.FieldKey);
            modelValue = draftVal;
            changedFromModel = !string.Equals(
                (draftVal ?? string.Empty).Trim(),
                (rawVal ?? string.Empty).Trim(),
                StringComparison.Ordinal);
        }

        var matchingIssues = fieldPath == null
            ? new List<ValidationIssue>()
            : issues.Where(i =>
                string.Equals(i.FieldPath, fieldPath, StringComparison.OrdinalIgnoreCase) ||
                i.FieldPath.StartsWith(fieldPath + ".", StringComparison.OrdinalIgnoreCase))
                .ToList();

        return new TableCellDto
        {
            ColumnName = col.ColumnName,
            FieldKey = col.FieldKey,
            FieldPath = fieldPath,
            Value = col.IsRawColumn ? rawVal : (rawVal ?? normalizedVal),
            NormalizedValue = col.IsRawColumn ? null : normalizedVal,
            Status = status,
            Origin = origin,
            ChangedFromModel = changedFromModel,
            ModelValue = changedFromModel ? modelValue : null,
            Evidence = evidence,
            Issues = matchingIssues
        };
    }

    private static TableCellDto BuildCellFromNormalizedOnly(
        TableColumnDefDto col,
        string? fieldPath,
        JsonElement normalizedContainer,
        JsonElement? compareAgainstContainer,
        IReadOnlyList<ValidationIssue> issues,
        DocumentSchemaSpec spec,
        string docId,
        string? headerPk,
        int rowIndex)
    {
        if (col.FieldKey == null)
        {
            return BuildSystemOrUnmappedCell(col, spec, docId, headerPk, rowIndex);
        }

        var val = ReadNormalizedColumnValue(normalizedContainer, col);
        bool changedFromModel = false;
        string? modelValue = null;
        if (compareAgainstContainer.HasValue)
        {
            var (draftVal, _, _, _) = ReadExtractionField(compareAgainstContainer.Value, col.FieldKey);
            modelValue = draftVal;
            changedFromModel = !string.Equals(
                (draftVal ?? string.Empty).Trim(),
                (val ?? string.Empty).Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        var matchingIssues = fieldPath == null
            ? new List<ValidationIssue>()
            : issues.Where(i =>
                string.Equals(i.FieldPath, fieldPath, StringComparison.OrdinalIgnoreCase) ||
                i.FieldPath.StartsWith(fieldPath + ".", StringComparison.OrdinalIgnoreCase))
                .ToList();

        return new TableCellDto
        {
            ColumnName = col.ColumnName,
            FieldKey = col.FieldKey,
            FieldPath = fieldPath,
            Value = val,
            NormalizedValue = val,
            Status = string.IsNullOrWhiteSpace(val) ? "NOT_FOUND" : "PRESENT",
            Origin = changedFromModel ? "MANUAL" : "MODEL",
            ChangedFromModel = changedFromModel,
            ModelValue = changedFromModel ? modelValue : null,
            Evidence = new List<TableCellEvidenceDto>(),
            Issues = matchingIssues
        };
    }

    private static TableCellDto BuildSystemOrUnmappedCell(
        TableColumnDefDto col,
        DocumentSchemaSpec spec,
        string docId,
        string? headerPk,
        int rowIndex)
    {
        string? sysVal = null;
        if (col.IsPrimaryKey || col.IsForeignKey)
        {
            sysVal = headerPk ?? "(AUTO)";
        }
        else if (col.IsSequence)
        {
            sysVal = rowIndex.ToString();
        }
        else if (col.IsConstant && !string.IsNullOrWhiteSpace(col.ConstantTemplate))
        {
            sysVal = col.ConstantTemplate!.Trim() switch
            {
                "$DOC_ID" => docId,
                "$TARGET_SCHEMA" => spec.TargetSchema,
                "$SCHEMA_VERSION" => spec.SchemaVersion,
                "$UTC_NOW" => "(UTC_NOW)",
                var literal => literal
            };
        }

        return new TableCellDto
        {
            ColumnName = col.ColumnName,
            FieldKey = null,
            FieldPath = null,
            Value = sysVal,
            Status = col.IsMapped ? "SYSTEM" : "UNMAPPED",
            Origin = "SYSTEM"
        };
    }

    private static (string? RawValue, string Status, string Origin, List<TableCellEvidenceDto> Evidence) ReadExtractionField(
        JsonElement container,
        string fieldKey)
    {
        if (container.ValueKind != JsonValueKind.Object || !TryGetPropertyIgnoreCase(container, fieldKey, out var fieldEl))
        {
            return (null, "NOT_FOUND", "MODEL", new List<TableCellEvidenceDto>());
        }

        if (fieldEl.ValueKind != JsonValueKind.Object)
        {
            var scalar = ReadScalarAsString(fieldEl);
            return (scalar, string.IsNullOrWhiteSpace(scalar) ? "NOT_FOUND" : "PRESENT", "MODEL", new List<TableCellEvidenceDto>());
        }

        string? rawValue = null;
        if (TryGetPropertyIgnoreCase(fieldEl, "rawValue", out var rv))
        {
            rawValue = ReadScalarAsString(rv);
        }

        string status = !string.IsNullOrWhiteSpace(rawValue) ? "PRESENT" : "NOT_FOUND";
        if (TryGetPropertyIgnoreCase(fieldEl, "status", out var st) && st.ValueKind == JsonValueKind.String)
        {
            status = st.GetString() ?? status;
        }

        string origin = "MODEL";
        if (TryGetPropertyIgnoreCase(fieldEl, "origin", out var org) && org.ValueKind == JsonValueKind.String)
        {
            origin = org.GetString() ?? "MODEL";
        }

        var evidence = new List<TableCellEvidenceDto>();
        if (TryGetPropertyIgnoreCase(fieldEl, "evidence", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var evEl in evArr.EnumerateArray())
            {
                if (evEl.ValueKind != JsonValueKind.Object) continue;
                var item = new TableCellEvidenceDto();
                if (TryGetPropertyIgnoreCase(evEl, "blockId", out var bid) && bid.ValueKind == JsonValueKind.String)
                    item.BlockId = bid.GetString();
                if (TryGetPropertyIgnoreCase(evEl, "quote", out var q) && q.ValueKind == JsonValueKind.String)
                    item.Quote = q.GetString();
                if (TryGetPropertyIgnoreCase(evEl, "page", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pageNum))
                    item.Page = pageNum;
                if (TryGetPropertyIgnoreCase(evEl, "bbox", out var bb) && bb.ValueKind == JsonValueKind.Array)
                {
                    var coords = new List<double>();
                    foreach (var n in bb.EnumerateArray())
                    {
                        if (n.ValueKind == JsonValueKind.Number && n.TryGetDouble(out var d)) coords.Add(d);
                    }
                    if (coords.Count == 4) item.Bbox = coords.ToArray();
                }
                evidence.Add(item);
            }
        }

        return (rawValue, status, origin, evidence);
    }

    private static string? ReadNormalizedColumnValue(JsonElement dataObj, TableColumnDefDto col)
    {
        if (dataObj.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(col.FieldKey))
        {
            return null;
        }

        var key = col.FieldKey!;
        var dt = (col.DataType ?? "string").Trim().ToLowerInvariant();

        if (dt == "master_data:ports")
        {
            if (TryGetPropertyIgnoreCase(dataObj, key, out var portEl) && portEl.ValueKind == JsonValueKind.Object)
            {
                var prop = col.IsRawColumn ? "rawValue" : "unlocode";
                if (TryGetPropertyIgnoreCase(portEl, prop, out var pv))
                {
                    return ReadScalarAsString(pv);
                }
            }
            return null;
        }

        if (col.IsRawColumn)
        {
            if (TryGetPropertyIgnoreCase(dataObj, $"{key}Raw", out var rawEl))
                return ReadScalarAsString(rawEl);
            return null;
        }

        if (dt == "weight_kg" && TryGetPropertyIgnoreCase(dataObj, $"{key}Kg", out var kgEl))
            return ReadScalarAsString(kgEl);
        if (dt == "dimension_cm" && TryGetPropertyIgnoreCase(dataObj, $"{key}Cm", out var cmEl))
            return ReadScalarAsString(cmEl);
        if (dt == "temperature_c" && TryGetPropertyIgnoreCase(dataObj, $"{key}C", out var cEl))
            return ReadScalarAsString(cEl);

        if (TryGetPropertyIgnoreCase(dataObj, key, out var valEl))
            return ReadScalarAsString(valEl);

        return null;
    }

    private static (Dictionary<string, string?> HeaderPreview, Dictionary<string, int> ChildCounts) BuildSummaryPreview(
        Document doc,
        DocumentSchemaSpec? spec)
    {
        var headerPreview = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var childCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var sourceJson = !string.IsNullOrWhiteSpace(doc.VerifiedExtractionJson)
            ? doc.VerifiedExtractionJson
            : doc.DraftJson;

        if (spec == null || string.IsNullOrWhiteSpace(sourceJson))
        {
            return (headerPreview, childCounts);
        }

        using var parsed = TryParseJson(sourceJson);
        if (parsed == null || parsed.RootElement.ValueKind != JsonValueKind.Object)
        {
            return (headerPreview, childCounts);
        }

        var root = parsed.RootElement;
        foreach (var field in spec.Header.Fields.Take(4))
        {
            var colName = string.IsNullOrWhiteSpace(field.Column) ? field.Key : field.Column!;
            var (val, _, _, _) = ReadExtractionField(root, field.Key);
            headerPreview[colName] = val;
        }

        foreach (var group in spec.ChildGroups)
        {
            var items = ExtractChildDraftItems(root, group.Key);
            childCounts[group.Key] = items.Count;
        }

        return (headerPreview, childCounts);
    }

    private static List<JsonElement> ExtractChildDraftItems(JsonElement? root, string groupKey)
    {
        var list = new List<JsonElement>();
        if (!root.HasValue || root.Value.ValueKind != JsonValueKind.Object) return list;

        if (!TryGetPropertyIgnoreCase(root.Value, groupKey, out var groupEl)) return list;
        if (groupEl.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(groupEl, "items", out var itemsEl) &&
            itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) list.Add(item);
            }
        }
        else if (groupEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in groupEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) list.Add(item);
            }
        }

        return list;
    }

    private static List<JsonElement> ExtractChildNormalizedItems(JsonElement? dataRoot, string groupKey)
    {
        var list = new List<JsonElement>();
        if (!dataRoot.HasValue || dataRoot.Value.ValueKind != JsonValueKind.Object) return list;
        if (TryGetPropertyIgnoreCase(dataRoot.Value, groupKey, out var arrEl) && arrEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arrEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) list.Add(item);
            }
        }
        return list;
    }

    private static JsonElement? TryGetFinalDataElement(JsonElement? finalRoot)
    {
        if (!finalRoot.HasValue || finalRoot.Value.ValueKind != JsonValueKind.Object) return null;
        if (TryGetPropertyIgnoreCase(finalRoot.Value, "data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            return dataEl;
        }
        return finalRoot.Value;
    }

    private static JsonDocument? TryParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonDocument.Parse(json);
        }
        catch
        {
            return null;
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

    private static List<ValidationIssue> ParseValidationIssues(string? validationErrorsJson)
    {
        if (string.IsNullOrWhiteSpace(validationErrorsJson)) return new List<ValidationIssue>();
        try
        {
            return JsonSerializer.Deserialize<List<ValidationIssue>>(validationErrorsJson, CaseInsensitiveOptions)
                ?? new List<ValidationIssue>();
        }
        catch
        {
            return new List<ValidationIssue>();
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ReadScalarAsString(JsonElement el)
    {
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.GetRawText()
        };
    }

    private static object? ExtractPkObject(string? targetPkJson)
    {
        if (string.IsNullOrWhiteSpace(targetPkJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(targetPkJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("pk", out var el))
            {
                el = doc.RootElement.EnumerateObject().FirstOrDefault().Value;
            }

            return el.ValueKind switch
            {
                JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
                JsonValueKind.String => el.GetString(),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractPkDisplayValue(string? targetPkJson)
    {
        return ExtractPkObject(targetPkJson)?.ToString();
    }

    private static string InferSqlType(string? dataType)
    {
        var dt = (dataType ?? "string").Trim().ToLowerInvariant();
        return dt switch
        {
            "number" or "weight_kg" or "dimension_cm" or "temperature_c" => "REAL",
            _ => "TEXT"
        };
    }

    private static bool ContainsIgnoreCase(string? haystack, string needle)
    {
        return !string.IsNullOrEmpty(haystack) &&
               haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }
}
