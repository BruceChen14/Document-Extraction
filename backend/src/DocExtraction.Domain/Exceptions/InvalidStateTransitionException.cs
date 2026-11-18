using DocExtraction.Domain.Enums;

namespace DocExtraction.Domain.Exceptions;

public class InvalidStateTransitionException : Exception
{
    public DocumentStatus CurrentStatus { get; }
    public DocumentStatus TargetStatus { get; }

    public InvalidStateTransitionException(DocumentStatus current, DocumentStatus target, string? message = null)
        : base(message ?? $"Cannot transition document status from '{current}' to '{target}'.")
    {
        CurrentStatus = current;
        TargetStatus = target;
    }
}
