using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Validation;

public class EvidenceValidationOutcome
{
    public List<DocumentBlockDto> MatchedBlocks { get; set; } = new();
    public List<EvidenceProvenanceItem> ProvenanceItems { get; set; } = new();
    public string Origin { get; set; } = "MODEL";
}

public static class EvidenceIntegrityValidator
{
    private static readonly Regex MultiWhitespace = new(@"\s+", RegexOptions.Compiled);

    public static Dictionary<string, (DocumentBlockDto Block, int? PageNum)> BuildBlockIndex(DocumentRepresentationDto representation)
    {
        var index = new Dictionary<string, (DocumentBlockDto, int?)>(StringComparer.Ordinal);

        if (representation.Pages != null)
        {
            foreach (var page in representation.Pages)
            {
                foreach (var block in page.Blocks)
                {
                    if (!string.IsNullOrWhiteSpace(block.BlockId))
                    {
                        index[block.BlockId] = (block, page.PageNum);
                    }
                }
            }
        }

        if (representation.Email?.Blocks != null)
        {
            foreach (var block in representation.Email.Blocks)
            {
                if (!string.IsNullOrWhiteSpace(block.BlockId))
                {
                    index[block.BlockId] = (block, null);
                }
            }
        }

        return index;
    }

    /// <summary>
    /// Conservative whitespace normalization (Spec 7.4): collapse runs of whitespace and trim,
    /// without removing punctuation or letters.
    /// </summary>
    public static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return MultiWhitespace.Replace(text.Trim(), " ");
    }

    public static EvidenceValidationOutcome ValidateFieldEvidence(
        string fieldPath,
        string status,
        string? rawValue,
        string? origin,
        List<(string? BlockId, string? Quote, int? Page, List<double>? Bbox)> evidenceItems,
        Dictionary<string, (DocumentBlockDto Block, int? PageNum)> blockIndex,
        bool allowManualOrigin,
        List<ValidationIssue> issues)
    {
        var outcome = new EvidenceValidationOutcome
        {
            Origin = string.Equals(origin, "MANUAL", StringComparison.OrdinalIgnoreCase) ? "MANUAL" : "MODEL"
        };

        // Human-reviewed MANUAL entries (Spec 9.4)
        if (allowManualOrigin && outcome.Origin == "MANUAL")
        {
            foreach (var ev in evidenceItems)
            {
                outcome.ProvenanceItems.Add(new EvidenceProvenanceItem
                {
                    BlockId = ev.BlockId,
                    Quote = ev.Quote,
                    Page = ev.Page,
                    Bbox = ev.Bbox
                });
            }
            return outcome;
        }

        if (status != "PRESENT")
        {
            // For UNREADABLE or AMBIGUOUS, verify any cited blockIds still exist in Target
            foreach (var ev in evidenceItems)
            {
                if (string.IsNullOrWhiteSpace(ev.BlockId)) continue;
                var cleanId = StripTargetPrefixIfAny(ev.BlockId, out var isExample);
                if (isExample || !blockIndex.TryGetValue(cleanId, out var entry))
                {
                    issues.Add(new ValidationIssue
                    {
                        ErrorCode = "INVALID_EVIDENCE_ID",
                        Severity = ValidationSeverity.BLOCKING_ERROR,
                        FieldPath = fieldPath,
                        Message = $"Evidence blockId '{ev.BlockId}' does not exist in target DocumentRepresentation."
                    });
                }
                else
                {
                    outcome.MatchedBlocks.Add(entry.Block);
                    outcome.ProvenanceItems.Add(new EvidenceProvenanceItem
                    {
                        BlockId = cleanId,
                        Quote = ev.Quote,
                        Page = entry.PageNum,
                        Bbox = entry.Block.Bbox
                    });
                }
            }
            return outcome;
        }

        // PRESENT field MUST have valid evidence supporting rawValue
        if (evidenceItems.Count == 0)
        {
            issues.Add(new ValidationIssue
            {
                ErrorCode = "INVALID_FIELD_STATUS",
                Severity = ValidationSeverity.BLOCKING_ERROR,
                FieldPath = fieldPath,
                RawValue = rawValue,
                Message = $"Field '{fieldPath}' has status PRESENT but contains no evidence."
            });
            return outcome;
        }

        var validQuotes = new List<string>();
        bool anyQuoteMismatch = false;
        bool anyInvalidId = false;

        foreach (var ev in evidenceItems)
        {
            var rawBlockId = ev.BlockId ?? "";
            var quote = ev.Quote ?? "";

            var cleanId = StripTargetPrefixIfAny(rawBlockId, out var isExample);
            if (isExample || string.IsNullOrWhiteSpace(cleanId) || !blockIndex.TryGetValue(cleanId, out var entry))
            {
                anyInvalidId = true;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "INVALID_EVIDENCE_ID",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = isExample
                        ? $"Evidence blockId '{rawBlockId}' references a Canonical Example instead of the Target Document."
                        : $"Evidence blockId '{rawBlockId}' does not exist in target DocumentRepresentation."
                });
                continue;
            }

            var normBlockText = NormalizeWhitespace(entry.Block.Text);
            var normQuote = NormalizeWhitespace(quote);

            if (string.IsNullOrEmpty(normQuote) || !normBlockText.Contains(normQuote, StringComparison.Ordinal))
            {
                anyQuoteMismatch = true;
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "EVIDENCE_QUOTE_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Quote '{quote}' was not found verbatim in target block '{cleanId}'."
                });
                continue;
            }

            validQuotes.Add(normQuote);
            outcome.MatchedBlocks.Add(entry.Block);
            outcome.ProvenanceItems.Add(new EvidenceProvenanceItem
            {
                BlockId = cleanId,
                Quote = quote,
                Page = entry.PageNum,
                Bbox = entry.Block.Bbox
            });
        }

        // Check that rawValue is supported by valid quote(s) (Spec 7.4 #4, #5, #7)
        if (!anyInvalidId && !anyQuoteMismatch && !string.IsNullOrWhiteSpace(rawValue))
        {
            var normRaw = NormalizeWhitespace(rawValue);
            var singleQuoteSupports = validQuotes.Any(q => q.Contains(normRaw, StringComparison.Ordinal));
            var combinedQuotes = string.Join(" ", validQuotes);
            var combinedSupports = combinedQuotes.Contains(normRaw, StringComparison.Ordinal);

            if (!singleQuoteSupports && !combinedSupports)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "EVIDENCE_VALUE_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = fieldPath,
                    RawValue = rawValue,
                    Message = $"Extracted rawValue '{rawValue}' is not supported by cited evidence quote(s)."
                });
            }
        }

        return outcome;
    }

    public static void ValidateRowAlignment(
        string groupKey,
        int itemIndex,
        IEnumerable<DocumentBlockDto> rowBlocks,
        List<ValidationIssue> issues)
    {
        var tableCells = rowBlocks
            .Where(b => string.Equals(b.Type, "table_cell", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(b.TableId)
                        && b.Row.HasValue)
            .ToList();

        if (tableCells.Count < 2)
        {
            return;
        }

        foreach (var tableGroup in tableCells.GroupBy(c => c.TableId!, StringComparer.Ordinal))
        {
            var distinctRows = tableGroup.Select(c => c.Row!.Value).Distinct().OrderBy(r => r).ToList();
            if (distinctRows.Count > 1)
            {
                issues.Add(new ValidationIssue
                {
                    ErrorCode = "CROSS_FIELD_MISMATCH",
                    Severity = ValidationSeverity.BLOCKING_ERROR,
                    FieldPath = $"{groupKey}.items[{itemIndex}]",
                    Message = $"Item #{itemIndex + 1} in '{groupKey}' mixes evidence from different rows ({string.Join(", ", distinctRows)}) of table '{tableGroup.Key}'."
                });
            }
        }
    }

    public static void ValidateContainerRowAlignment(
        int containerIndex,
        IEnumerable<DocumentBlockDto> containerNoBlocks,
        IEnumerable<DocumentBlockDto> isoTypeBlocks,
        IEnumerable<DocumentBlockDto> grossWeightBlocks,
        List<ValidationIssue> issues)
    {
        ValidateRowAlignment(
            "containers",
            containerIndex,
            containerNoBlocks.Concat(isoTypeBlocks).Concat(grossWeightBlocks),
            issues);
    }

    private static string StripTargetPrefixIfAny(string blockId, out bool isExample)
    {
        isExample = false;
        var trimmed = blockId.Trim();
        if (trimmed.StartsWith("EXAMPLE", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("EXAMPLE_", StringComparison.OrdinalIgnoreCase))
        {
            isExample = true;
            return trimmed;
        }

        if (trimmed.StartsWith("TARGET:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["TARGET:".Length..].Trim();
        }

        return trimmed;
    }
}
