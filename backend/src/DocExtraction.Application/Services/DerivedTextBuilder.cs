using System.Text;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Application.Services;

public class DerivedTextBuilder : IDerivedTextBuilder
{
    public string BuilderVersion => "1.0";

    public DerivedTextBuildResult Build(
        DocumentRepresentationDto representation,
        string blockNamespace = "TARGET",
        bool includeQuotedHistory = false)
    {
        ArgumentNullException.ThrowIfNull(representation);
        var ns = string.IsNullOrWhiteSpace(blockNamespace) ? "TARGET" : blockNamespace.Trim().ToUpperInvariant();

        var sb = new StringBuilder();
        var includedIds = new List<string>();
        var excludedQuoted = 0;

        if (representation.Email != null)
        {
            AppendEmailDerivedText(sb, representation.Email, ns, includeQuotedHistory, includedIds, ref excludedQuoted);
        }
        else if (representation.Pages.Count > 0)
        {
            AppendPagesDerivedText(sb, representation.Pages, ns, includedIds);
        }

        var text = sb.ToString().TrimEnd();
        return new DerivedTextBuildResult
        {
            DerivedText = text,
            BuilderVersion = BuilderVersion,
            EstimatedTokens = EstimateTokens(text),
            IncludedBlockIds = includedIds,
            ExcludedQuotedBlockCount = excludedQuoted
        };
    }

    public int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // Conservative token estimate (~3.5 chars per token for mixed English/numbers/symbols)
        return (int)Math.Ceiling(text.Length / 3.5);
    }

    private static void AppendPagesDerivedText(
        StringBuilder sb,
        List<PageRepresentationDto> pages,
        string ns,
        List<string> includedIds)
    {
        var orderedPages = pages.OrderBy(p => p.PageNum).ToList();
        for (int i = 0; i < orderedPages.Count; i++)
        {
            var page = orderedPages[i];
            if (orderedPages.Count > 1)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine($"--- PAGE {page.PageNum} ---");
            }

            AppendOrderedBlocks(sb, page.Blocks, ns, includedIds);
        }
    }

    private static void AppendEmailDerivedText(
        StringBuilder sb,
        EmailRepresentationDto email,
        string ns,
        bool includeQuotedHistory,
        List<string> includedIds,
        ref int excludedQuoted)
    {
        var headers = email.Headers;
        if (!string.IsNullOrWhiteSpace(headers.Subject) ||
            !string.IsNullOrWhiteSpace(headers.FromAddress) ||
            headers.ToAddresses.Count > 0)
        {
            sb.AppendLine("=== EMAIL HEADERS ===");
            if (!string.IsNullOrWhiteSpace(headers.Subject))
                sb.AppendLine($"Subject: {headers.Subject}");
            if (!string.IsNullOrWhiteSpace(headers.FromAddress))
                sb.AppendLine($"From: {headers.FromAddress}");
            if (headers.ToAddresses.Count > 0)
                sb.AppendLine($"To: {string.Join(", ", headers.ToAddresses)}");
            if (!string.IsNullOrWhiteSpace(headers.SentDate))
                sb.AppendLine($"Date: {headers.SentDate}");
            sb.AppendLine();
        }

        var filteredBlocks = new List<DocumentBlockDto>();
        foreach (var blk in email.Blocks)
        {
            var isQuoted = string.Equals(blk.Section, "QUOTED_HISTORY", StringComparison.OrdinalIgnoreCase);
            if (isQuoted && !includeQuotedHistory)
            {
                excludedQuoted++;
                continue;
            }
            filteredBlocks.Add(blk);
        }

        AppendOrderedBlocks(sb, filteredBlocks, ns, includedIds);
    }

    private static void AppendOrderedBlocks(
        StringBuilder sb,
        List<DocumentBlockDto> blocks,
        string ns,
        List<string> includedIds)
    {
        var ordered = blocks.OrderBy(b => b.ReadingOrder).ToList();
        var emittedTables = new HashSet<string>(StringComparer.Ordinal);

        // Pre-group table cells by table_id so each table is emitted cleanly by row & col
        var tableGroups = ordered
            .Where(b => string.Equals(b.Type, "table_cell", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(b.TableId))
            .GroupBy(b => b.TableId!)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var blk in ordered)
        {
            if (string.Equals(blk.Type, "table_cell", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(blk.TableId))
            {
                var tableId = blk.TableId!;
                if (!emittedTables.Add(tableId))
                {
                    continue;
                }

                var cells = tableGroups[tableId];
                if (sb.Length > 0) sb.AppendLine();
                sb.AppendLine($"=== {ns} TABLE {tableId} ===");

                var rows = cells
                    .GroupBy(c => c.Row ?? 0)
                    .OrderBy(g => g.Key);

                foreach (var rowGroup in rows)
                {
                    sb.AppendLine($"Row {rowGroup.Key}:");
                    var rowCells = rowGroup
                        .OrderBy(c => c.Col ?? 0)
                        .Select(c =>
                        {
                            includedIds.Add(c.BlockId);
                            return $"[{ns}:{c.BlockId}] {c.Text.Trim()}";
                        });
                    sb.AppendLine(string.Join(" | ", rowCells));
                }

                sb.AppendLine();
            }
            else
            {
                if (string.IsNullOrWhiteSpace(blk.Text))
                {
                    continue;
                }
                includedIds.Add(blk.BlockId);
                sb.AppendLine($"[{ns}:{blk.BlockId}] {blk.Text.Trim()}");
            }
        }
    }
}
