using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using DocExtraction.Application.Validation;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Services;

public class DeterministicValidator : IDeterministicValidator
{
    private static readonly HashSet<string> AllowedRootProperties = new(StringComparer.Ordinal)
    {
        "schema", "schemaVersion", "bookingNo", "shipper", "consignee", "notifyParty",
        "portOfLoading", "portOfDischarge", "totalGrossWeight", "containers"
    };

    private static readonly HashSet<string> AllowedFieldProperties = new(StringComparer.Ordinal)
    {
        "rawValue", "status", "evidence", "origin"
    };

    private static readonly HashSet<string> AllowedContainerProperties = new(StringComparer.Ordinal)
    {
        "containerNo", "isoType", "grossWeight"
    };

    private static readonly HashSet<string> AllowedContainersWrapperProperties = new(StringComparer.Ordinal)
    {
        "status", "items", "evidence", "origin"
    };

    private static readonly HashSet<string> ValidStatuses = new(StringComparer.Ordinal)
    {
        "PRESENT", "NOT_FOUND", "UNREADABLE", "AMBIGUOUS"
    };

    private readonly IMasterDataService _masterDataService;
    private readonly IExtractionConfigProvider _configProvider;

    public DeterministicValidator(
        IMasterDataService masterDataService,
        IExtractionConfigProvider configProvider)
    {
        _masterDataService = masterDataService;
        _configProvider = configProvider;
    }

    public ValidationResult Validate(
        string draftOrReviewJson,
        DocumentRepresentationDto representation,
        string expectedSchema,
        string expectedSchemaVersion,
        SiV1ValidationRulesConfig? rulesOverride = null,
        bool allowManualOrigin = false)
    {
        var rules = rulesOverride ?? LoadRules(expectedSchema);
        var result = new ValidationResult
        {
            ValidatorVersion = rules.ValidatorVersion
        };

        // ============================================================
        // LAYER 1: JSON / Schema Validation
        // ============================================================
        JsonDocument jsonDoc;
        try
        {
            jsonDoc = JsonDocument.Parse(draftOrReviewJson);
        }
        catch (JsonException ex)
        {
            result.Issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "$",
                Message = $"Draft JSON is not valid JSON: {ex.Message}"
            });
            return result;
        }

        using (jsonDoc)
        {
            var root = jsonDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                result.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "$",
                    Message = "Root JSON element must be an object."
                });
                return result;
            }

            // Check unknown extra properties at root
            foreach (var prop in root.EnumerateObject())
            {
                if (!AllowedRootProperties.Contains(prop.Name))
                {
                    result.Issues.Add(new ValidationIssue
                    {
                        ErrorCode = "SCHEMA_VALIDATION_FAILED",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"$.{prop.Name}",
                        Message = $"Unexpected unknown root property '{prop.Name}'."
                    });
                }
            }

            // Validate schema & schemaVersion
            var actualSchema = root.TryGetProperty("schema", out var schEl) && schEl.ValueKind == JsonValueKind.String
                ? schEl.GetString()
                : null;
            var actualVer = root.TryGetProperty("schemaVersion", out var verEl) && verEl.ValueKind == JsonValueKind.String
                ? verEl.GetString()
                : null;

            if (!string.Equals(actualSchema, expectedSchema, StringComparison.Ordinal))
            {
                result.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "$.schema",
                    RawValue = actualSchema,
                    Message = $"Schema mismatch: expected '{expectedSchema}', got '{actualSchema ?? "null"}'."
                });
            }

            static string NormalizeVersion(string? v) => v?.Trim() == "1" ? "1.0" : (v?.Trim() ?? "");

            if (!string.Equals(NormalizeVersion(actualVer), NormalizeVersion(expectedSchemaVersion), StringComparison.Ordinal))
            {
                result.Issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "$.schemaVersion",
                    RawValue = actualVer,
                    Message = $"SchemaVersion mismatch: expected '{expectedSchemaVersion}', got '{actualVer ?? "null"}'."
                });
            }

            var blockIndex = EvidenceIntegrityValidator.BuildBlockIndex(representation);
            var requiredSet = new HashSet<string>(rules.RequiredFields, StringComparer.OrdinalIgnoreCase);

            var finalPayload = new FinalExtractionPayload
            {
                Schema = expectedSchema,
                SchemaVersion = expectedSchemaVersion,
                ValidatorVersion = rules.ValidatorVersion
            };

            // ============================================================
            // LAYERS 2, 3, 4: Scalar Fields (Status, Evidence, Required)
            // ============================================================
            var booking = ValidateScalarField(root, "bookingNo", requiredSet.Contains("bookingNo"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);
            var shipper = ValidateScalarField(root, "shipper", requiredSet.Contains("shipper"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);
            var consignee = ValidateScalarField(root, "consignee", requiredSet.Contains("consignee"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);
            var notifyParty = ValidateScalarField(root, "notifyParty", requiredSet.Contains("notifyParty"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);
            var pol = ValidateScalarField(root, "portOfLoading", requiredSet.Contains("portOfLoading"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);
            var pod = ValidateScalarField(root, "portOfDischarge", requiredSet.Contains("portOfDischarge"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);
            var totalGrossWeight = ValidateScalarField(root, "totalGrossWeight", requiredSet.Contains("totalGrossWeight"), blockIndex, allowManualOrigin, result.Issues, finalPayload.Provenance);

            finalPayload.Data.BookingNo = booking.RawValue?.Trim();
            finalPayload.Data.Shipper = shipper.RawValue?.Trim();
            finalPayload.Data.Consignee = consignee.RawValue?.Trim();
            finalPayload.Data.NotifyParty = notifyParty.RawValue?.Trim();

            // ============================================================
            // LAYER 5: Port Master Data & Total Gross Weight Normalization
            // ============================================================
            if (pol.Status == "PRESENT" && !string.IsNullOrWhiteSpace(pol.RawValue))
            {
                var lookup = _masterDataService.LookupPort(pol.RawValue);
                finalPayload.Data.PortOfLoading = new NormalizedPortDto
                {
                    RawValue = pol.RawValue.Trim(),
                    Unlocode = lookup.Found && !lookup.IsAmbiguous ? lookup.NormalizedCode : null
                };
                RecordMasterDataIssue("portOfLoading", pol.RawValue, "Port of Loading", lookup, result.Issues);
            }

            if (pod.Status == "PRESENT" && !string.IsNullOrWhiteSpace(pod.RawValue))
            {
                var lookup = _masterDataService.LookupPort(pod.RawValue);
                finalPayload.Data.PortOfDischarge = new NormalizedPortDto
                {
                    RawValue = pod.RawValue.Trim(),
                    Unlocode = lookup.Found && !lookup.IsAmbiguous ? lookup.NormalizedCode : null
                };
                RecordMasterDataIssue("portOfDischarge", pod.RawValue, "Port of Discharge", lookup, result.Issues);
            }

            if (totalGrossWeight.Status == "PRESENT" && !string.IsNullOrWhiteSpace(totalGrossWeight.RawValue))
            {
                finalPayload.Data.TotalGrossWeightRaw = totalGrossWeight.RawValue.Trim();
                var parsedWt = WeightParser.Parse(totalGrossWeight.RawValue);
                if (parsedWt.Success)
                {
                    finalPayload.Data.TotalGrossWeightKg = parsedWt.WeightKg;
                }
                else
                {
                    result.Issues.Add(new ValidationIssue
                    {
                        ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = "totalGrossWeight",
                        RawValue = totalGrossWeight.RawValue,
                        Message = parsedWt.ErrorMessage ?? "Invalid total gross weight."
                    });
                }
            }

            // ============================================================
            // LAYERS 2-5: Containers Array
            // ============================================================
            ValidateContainers(
                root,
                requiredSet.Contains("containers"),
                rules.CrossFieldRules,
                blockIndex,
                allowManualOrigin,
                result.Issues,
                finalPayload.Data.Containers,
                finalPayload.Provenance);

            // ============================================================
            // LAYER 6: Cross-Field Business Rules (Config-Driven Only!)
            // ============================================================
            ApplyCrossFieldRules(rules.CrossFieldRules, finalPayload.Data, result.Issues);

            result.NormalizedFinalJson = JsonSerializer.Serialize(
                finalPayload,
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                });
        }

        return result;
    }

    private (string Status, string? RawValue, EvidenceValidationOutcome? Outcome) ValidateScalarField(
        JsonElement parent,
        string fieldName,
        bool isRequired,
        Dictionary<string, (DocumentBlockDto Block, int? PageNum)> blockIndex,
        bool allowManualOrigin,
        List<ValidationIssue> issues,
        Dictionary<string, FieldProvenance> provenanceMap,
        string? customFieldPath = null)
    {
        var fieldPath = customFieldPath ?? fieldName;

        if (!parent.TryGetProperty(fieldName, out var fieldEl) || fieldEl.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Required field object '{fieldPath}' is missing or not an object."
            });
            return ("MISSING", null, null);
        }

        foreach (var prop in fieldEl.EnumerateObject())
        {
            if (!AllowedFieldProperties.Contains(prop.Name))
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"{fieldPath}.{prop.Name}",
                    Message = $"Unknown property '{prop.Name}' in field '{fieldPath}'."
                });
            }
        }

        var status = fieldEl.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString() ?? ""
            : "";

        if (!ValidStatuses.Contains(status))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Invalid status '{status}' for field '{fieldPath}'."
            });
            return ("INVALID", null, null);
        }

        string? rawValue = null;
        if (!fieldEl.TryGetProperty("rawValue", out var rawEl))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Missing 'rawValue' property in field '{fieldPath}'."
            });
        }
        else if (rawEl.ValueKind == JsonValueKind.String)
        {
            rawValue = rawEl.GetString();
        }
        else if (rawEl.ValueKind != JsonValueKind.Null)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}.rawValue' must be string or null."
            });
        }

        string? origin = fieldEl.TryGetProperty("origin", out var origEl) && origEl.ValueKind == JsonValueKind.String
            ? origEl.GetString()
            : "MODEL";

        var evidenceList = ParseEvidenceArray(fieldEl, fieldPath, issues);

        // Layer 2: Status Consistency
        if (status == "PRESENT" && string.IsNullOrWhiteSpace(rawValue))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}' has status PRESENT but rawValue is null or blank."
            });
        }
        else if (status == "NOT_FOUND")
        {
            if (rawValue != null)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Field '{fieldPath}' has status NOT_FOUND but rawValue is non-null."
                });
            }
            if (evidenceList.Count > 0)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    Message = $"Field '{fieldPath}' has status NOT_FOUND but evidence is non-empty."
                });
            }
        }
        else if (status == "UNREADABLE")
        {
            if (rawValue != null)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Field '{fieldPath}' has status UNREADABLE but rawValue is non-null."
                });
            }
            issues.Add(new ValidationIssue
            {
                ErrorCode = "FIELD_UNREADABLE",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}' was marked UNREADABLE and requires human review."
            });
        }
        else if (status == "AMBIGUOUS")
        {
            if (rawValue != null)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_FIELD_STATUS",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Field '{fieldPath}' has status AMBIGUOUS and must not select a single rawValue."
                });
            }
            issues.Add(new ValidationIssue
            {
                ErrorCode = "FIELD_AMBIGUOUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Field '{fieldPath}' is AMBIGUOUS and requires human resolution."
            });
        }

        // Layer 3: Evidence Integrity
        var outcome = EvidenceIntegrityValidator.ValidateFieldEvidence(
            fieldPath, status, rawValue, origin, evidenceList, blockIndex, allowManualOrigin, issues);

        // Layer 4: Required Field check
        if (isRequired && status != "PRESENT")
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MISSING_REQUIRED_FIELD",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                Message = $"Required field '{fieldPath}' is missing (status={status})."
            });
        }

        if (status == "PRESENT")
        {
            provenanceMap[fieldPath] = new FieldProvenance
            {
                Origin = outcome.Origin,
                RawValue = rawValue,
                Evidence = outcome.ProvenanceItems
            };
        }

        return (status, rawValue, outcome);
    }

    private void ValidateContainers(
        JsonElement root,
        bool isRequired,
        CrossFieldRulesConfig crossRules,
        Dictionary<string, (DocumentBlockDto Block, int? PageNum)> blockIndex,
        bool allowManualOrigin,
        List<ValidationIssue> issues,
        List<NormalizedContainerDto> outputContainers,
        Dictionary<string, FieldProvenance> provenanceMap)
    {
        if (!root.TryGetProperty("containers", out var containersEl) || containersEl.ValueKind != JsonValueKind.Object)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                Message = "Required 'containers' object is missing."
            });
            return;
        }

        foreach (var prop in containersEl.EnumerateObject())
        {
            if (!AllowedContainersWrapperProperties.Contains(prop.Name))
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"containers.{prop.Name}",
                    Message = $"Unknown property '{prop.Name}' in 'containers'."
                });
            }
        }

        var status = containersEl.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString() ?? ""
            : "";

        if (!ValidStatuses.Contains(status))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                Message = $"Invalid status '{status}' for 'containers'."
            });
            return;
        }

        if (!containersEl.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers.items",
                Message = "'containers.items' must be a JSON array."
            });
            return;
        }

        var itemCount = itemsEl.GetArrayLength();

        if (status == "PRESENT" && itemCount == 0)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                Message = "'containers' has status PRESENT but items array is empty."
            });
        }
        else if (status == "NOT_FOUND" && itemCount > 0)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                Message = "'containers' has status NOT_FOUND but items array is non-empty."
            });
        }
        else if (status is "AMBIGUOUS" or "UNREADABLE")
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = status == "AMBIGUOUS" ? "FIELD_AMBIGUOUS" : "FIELD_UNREADABLE",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                Message = $"'containers' has status {status} and requires human review."
            });
        }

        if (isRequired && (status != "PRESENT" || itemCount == 0))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MISSING_REQUIRED_FIELD",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "containers",
                Message = "At least one container is required."
            });
        }

        int idx = 0;
        foreach (var itemEl in itemsEl.EnumerateArray())
        {
            var itemPath = $"containers.items[{idx}]";
            if (itemEl.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = itemPath,
                    Message = $"Container item at index {idx} must be an object."
                });
                idx++;
                continue;
            }

            foreach (var prop in itemEl.EnumerateObject())
            {
                if (!AllowedContainerProperties.Contains(prop.Name))
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "SCHEMA_VALIDATION_FAILED",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"{itemPath}.{prop.Name}",
                        Message = $"Unknown property '{prop.Name}' in container item."
                    });
                }
            }

            var cNo = ValidateScalarField(itemEl, "containerNo", isRequired: true, blockIndex, allowManualOrigin, issues, provenanceMap, $"{itemPath}.containerNo");
            var iso = ValidateScalarField(itemEl, "isoType", isRequired: false, blockIndex, allowManualOrigin, issues, provenanceMap, $"{itemPath}.isoType");
            var wt = ValidateScalarField(itemEl, "grossWeight", isRequired: false, blockIndex, allowManualOrigin, issues, provenanceMap, $"{itemPath}.grossWeight");

            // Layer 3 #6: Same-table row alignment check
            EvidenceIntegrityValidator.ValidateContainerRowAlignment(
                idx,
                cNo.Outcome?.MatchedBlocks ?? Enumerable.Empty<DocumentBlockDto>(),
                iso.Outcome?.MatchedBlocks ?? Enumerable.Empty<DocumentBlockDto>(),
                wt.Outcome?.MatchedBlocks ?? Enumerable.Empty<DocumentBlockDto>(),
                issues);

            var normalizedContainer = new NormalizedContainerDto();

            // Layer 5: ISO 6346 Container Check Digit
            if (cNo.Status == "PRESENT" && !string.IsNullOrWhiteSpace(cNo.RawValue))
            {
                var check = Iso6346ContainerValidator.Validate(cNo.RawValue);
                normalizedContainer.ContainerNo = check.Normalized;
                if (!check.IsValid)
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"{itemPath}.containerNo",
                        RawValue = cNo.RawValue,
                        Message = check.ErrorMessage ?? "Invalid container number."
                    });
                }
            }

            // Layer 5: ISO Container Type Master Data lookup
            if (iso.Status == "PRESENT" && !string.IsNullOrWhiteSpace(iso.RawValue))
            {
                normalizedContainer.IsoTypeRaw = iso.RawValue.Trim();
                var typeLookup = _masterDataService.LookupContainerType(iso.RawValue);
                if (typeLookup.Found && !typeLookup.IsAmbiguous)
                {
                    normalizedContainer.IsoType = typeLookup.NormalizedCode;
                }
                else
                {
                    RecordMasterDataIssue($"{itemPath}.isoType", iso.RawValue, "Container Type", typeLookup, issues);
                }
            }

            // Layer 5: Container Gross Weight parser
            if (wt.Status == "PRESENT" && !string.IsNullOrWhiteSpace(wt.RawValue))
            {
                normalizedContainer.GrossWeightRaw = wt.RawValue.Trim();
                var wtRes = WeightParser.Parse(wt.RawValue);
                if (wtRes.Success)
                {
                    normalizedContainer.GrossWeightKg = wtRes.WeightKg;
                    if (crossRules.MaxContainerWeightKg.HasValue && wtRes.WeightKg > crossRules.MaxContainerWeightKg.Value)
                    {
                        issues.Add(new ValidationIssue
                        {
                            ErrorCode = "CROSS_FIELD_MISMATCH",
                            Severity = ValidationSeverity.BLOCKING_ERROR,
                            FieldPath = $"{itemPath}.grossWeight",
                            RawValue = wt.RawValue,
                            Message = $"Container weight {wtRes.WeightKg} kg exceeds configured max {crossRules.MaxContainerWeightKg.Value} kg."
                        });
                    }
                }
                else
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "INVALID_FORMAT_OR_CHECKSUM",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"{itemPath}.grossWeight",
                        RawValue = wt.RawValue,
                        Message = wtRes.ErrorMessage ?? "Invalid container gross weight."
                    });
                }
            }

            outputContainers.Add(normalizedContainer);
            idx++;
        }
    }

    private static void ApplyCrossFieldRules(
        CrossFieldRulesConfig rules,
        SiV1NormalizedData data,
        List<ValidationIssue> issues)
    {
        // Rule 1: Duplicate Container Numbers (Blocking Error by default per Spec 7.7)
        if (rules.CheckDuplicateContainerNo && data.Containers.Count > 1)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < data.Containers.Count; i++)
            {
                var cNo = data.Containers[i].ContainerNo;
                if (string.IsNullOrWhiteSpace(cNo)) continue;
                if (!seen.Add(cNo))
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "CROSS_FIELD_MISMATCH",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = $"containers.items[{i}].containerNo",
                        RawValue = cNo,
                        Message = $"Duplicate container number '{cNo}' detected."
                    });
                }
            }
        }

        // Rule 2: POL != POD (ONLY when explicitly enabled in config per Spec 7.7)
        if (rules.RequirePolNotEqualPod &&
            !string.IsNullOrWhiteSpace(data.PortOfLoading?.Unlocode) &&
            !string.IsNullOrWhiteSpace(data.PortOfDischarge?.Unlocode) &&
            string.Equals(data.PortOfLoading.Unlocode, data.PortOfDischarge.Unlocode, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "CROSS_FIELD_MISMATCH",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = "portOfDischarge",
                RawValue = data.PortOfDischarge.RawValue,
                Message = $"Port of Loading and Port of Discharge resolve to identical UN/LOCODE '{data.PortOfLoading.Unlocode}'."
            });
        }

        // Rule 3: TotalGrossWeight == Sum(containers.grossWeightKg) (ONLY when explicitly enabled in config per Spec 7.7)
        if (rules.RequireTotalGrossWeightMatchesSum &&
            data.TotalGrossWeightKg.HasValue &&
            data.Containers.Count > 0 &&
            data.Containers.All(c => c.GrossWeightKg.HasValue))
        {
            var sum = data.Containers.Sum(c => c.GrossWeightKg!.Value);
            if (Math.Abs(sum - data.TotalGrossWeightKg.Value) > rules.TotalWeightToleranceKg)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "CROSS_FIELD_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = "totalGrossWeight",
                    RawValue = data.TotalGrossWeightRaw,
                    Message = $"TotalGrossWeight ({data.TotalGrossWeightKg.Value} kg) does not equal sum of container weights ({sum} kg)."
                });
            }
        }
    }

    private static void RecordMasterDataIssue(
        string fieldPath,
        string rawValue,
        string label,
        MasterDataLookupResult lookup,
        List<ValidationIssue> issues)
    {
        if (lookup.IsAmbiguous)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MASTER_DATA_AMBIGUOUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"{label} '{rawValue}' matched multiple master data candidates: {string.Join(", ", lookup.CandidateCodes)}."
            });
        }
        else if (!lookup.Found)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "MASTER_DATA_NOT_FOUND",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"{label} '{rawValue}' was not found in master data."
            });
        }
    }

    private static List<(string? BlockId, string? Quote, int? Page, List<double>? Bbox)> ParseEvidenceArray(
        JsonElement fieldEl,
        string fieldPath,
        List<ValidationIssue> issues)
    {
        var list = new List<(string?, string?, int?, List<double>?)>();

        if (!fieldEl.TryGetProperty("evidence", out var evEl) || evEl.ValueKind != JsonValueKind.Array)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "SCHEMA_VALIDATION_FAILED",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = $"{fieldPath}.evidence",
                Message = $"Field '{fieldPath}.evidence' must be a JSON array."
            });
            return list;
        }

        foreach (var item in evEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "SCHEMA_VALIDATION_FAILED",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"{fieldPath}.evidence",
                    Message = "Each evidence entry must be a JSON object."
                });
                continue;
            }

            string? blockId = item.TryGetProperty("blockId", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
            string? quote = item.TryGetProperty("quote", out var qEl) && qEl.ValueKind == JsonValueKind.String ? qEl.GetString() : null;
            int? page = item.TryGetProperty("page", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt32() : null;
            List<double>? bbox = null;
            if (item.TryGetProperty("bbox", out var boxEl) && boxEl.ValueKind == JsonValueKind.Array)
            {
                bbox = new List<double>();
                foreach (var n in boxEl.EnumerateArray())
                {
                    if (n.ValueKind == JsonValueKind.Number) bbox.Add(n.GetDouble());
                }
            }

            list.Add((blockId, quote, page, bbox));
        }

        return list;
    }

    private SiV1ValidationRulesConfig LoadRules(string targetSchema)
    {
        var json = _configProvider.LoadValidationRulesJson(targetSchema);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new SiV1ValidationRulesConfig();
        }

        return JsonSerializer.Deserialize<SiV1ValidationRulesConfig>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new SiV1ValidationRulesConfig();
    }
}
