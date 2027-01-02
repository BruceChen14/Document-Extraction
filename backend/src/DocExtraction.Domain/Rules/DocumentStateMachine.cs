using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Exceptions;

namespace DocExtraction.Domain.Rules;

public static class DocumentStateMachine
{
    private static readonly Dictionary<DocumentStatus, HashSet<DocumentStatus>> AllowedTransitions = new()
    {
        [DocumentStatus.RECEIVED] = new()
        {
            DocumentStatus.PARSING,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.PARSING] = new()
        {
            DocumentStatus.PARSED,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.PARSED] = new()
        {
            DocumentStatus.EXTRACTING,
            DocumentStatus.PENDING_REVIEW,
            DocumentStatus.SKIPPED,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.EXTRACTING] = new()
        {
            DocumentStatus.EXTRACTED,
            DocumentStatus.PENDING_REVIEW,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.EXTRACTED] = new()
        {
            DocumentStatus.AUTO_APPROVED,
            DocumentStatus.PENDING_REVIEW,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.PENDING_REVIEW] = new()
        {
            DocumentStatus.HUMAN_APPROVED,
            DocumentStatus.REJECTED,
            DocumentStatus.PARSED,
            DocumentStatus.EXTRACTING,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.AUTO_APPROVED] = new()
        {
            DocumentStatus.DISPATCH_PENDING
        },
        [DocumentStatus.HUMAN_APPROVED] = new()
        {
            DocumentStatus.DISPATCH_PENDING
        },
        [DocumentStatus.DISPATCH_PENDING] = new()
        {
            DocumentStatus.DISPATCHED,
            DocumentStatus.PROCESSING_FAILED
        },
        [DocumentStatus.PROCESSING_FAILED] = new()
        {
            DocumentStatus.PARSING,
            DocumentStatus.EXTRACTING,
            DocumentStatus.DISPATCH_PENDING,
            DocumentStatus.REJECTED
        },
        [DocumentStatus.DISPATCHED] = new(),
        [DocumentStatus.REJECTED] = new(),
        [DocumentStatus.SKIPPED] = new()
    };

    public static bool CanTransition(DocumentStatus current, DocumentStatus target)
    {
        return AllowedTransitions.TryGetValue(current, out var allowed) && allowed.Contains(target);
    }

    public static void ValidateTransition(DocumentStatus current, DocumentStatus target)
    {
        if (!CanTransition(current, target))
        {
            throw new InvalidStateTransitionException(current, target);
        }
    }
}
