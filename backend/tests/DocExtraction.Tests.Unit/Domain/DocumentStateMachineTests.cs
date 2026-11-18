using DocExtraction.Domain.Entities;
using DocExtraction.Domain.Enums;
using DocExtraction.Domain.Exceptions;
using DocExtraction.Domain.Rules;
using Xunit;

namespace DocExtraction.Tests.Unit.Domain;

public class DocumentStateMachineTests
{
    [Fact]
    public void ValidTransitions_ShouldSucceed()
    {
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.RECEIVED, DocumentStatus.PARSING));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PARSING, DocumentStatus.PARSED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PARSED, DocumentStatus.EXTRACTING));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.EXTRACTING, DocumentStatus.EXTRACTED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.EXTRACTED, DocumentStatus.AUTO_APPROVED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.EXTRACTED, DocumentStatus.PENDING_REVIEW));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PENDING_REVIEW, DocumentStatus.HUMAN_APPROVED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.PENDING_REVIEW, DocumentStatus.REJECTED));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.AUTO_APPROVED, DocumentStatus.DISPATCH_PENDING));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.HUMAN_APPROVED, DocumentStatus.DISPATCH_PENDING));
        Assert.True(DocumentStateMachine.CanTransition(DocumentStatus.DISPATCH_PENDING, DocumentStatus.DISPATCHED));
    }

    [Theory]
    [InlineData(DocumentStatus.RECEIVED, DocumentStatus.AUTO_APPROVED)]
    [InlineData(DocumentStatus.RECEIVED, DocumentStatus.DISPATCHED)]
    [InlineData(DocumentStatus.PARSING, DocumentStatus.HUMAN_APPROVED)]
    [InlineData(DocumentStatus.DISPATCHED, DocumentStatus.PARSING)]
    [InlineData(DocumentStatus.REJECTED, DocumentStatus.AUTO_APPROVED)]
    public void InvalidTransitions_ShouldThrowInvalidStateTransitionException(DocumentStatus current, DocumentStatus target)
    {
        Assert.False(DocumentStateMachine.CanTransition(current, target));
        Assert.Throws<InvalidStateTransitionException>(() => DocumentStateMachine.ValidateTransition(current, target));
    }

    [Fact]
    public void Document_TransitionTo_ShouldUpdateTimestampsAndRecordEvent()
    {
        var doc = new Document
        {
            DocId = "DOC-TEST-001",
            IdempotencyKey = "test:1",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/sample.pdf"
        };

        Assert.Equal(DocumentStatus.RECEIVED, doc.Status);
        Assert.Empty(doc.Events);

        // Transition RECEIVED -> PARSING
        var ev1 = doc.TransitionTo(DocumentStatus.PARSING, "PARSING_STARTED");
        Assert.Equal(DocumentStatus.PARSING, doc.Status);
        Assert.Single(doc.Events);
        Assert.Equal("RECEIVED", ev1.FromStatus);
        Assert.Equal("PARSING", ev1.ToStatus);

        // Transition PARSING -> PARSED
        doc.TransitionTo(DocumentStatus.PARSED);
        Assert.Equal(DocumentStatus.PARSED, doc.Status);
        Assert.NotNull(doc.ParsedAt);

        // Transition PARSED -> EXTRACTING -> EXTRACTED -> AUTO_APPROVED
        doc.TransitionTo(DocumentStatus.EXTRACTING);
        doc.TransitionTo(DocumentStatus.EXTRACTED);
        Assert.NotNull(doc.ExtractedAt);

        doc.TransitionTo(DocumentStatus.AUTO_APPROVED);
        Assert.Equal(DocumentStatus.AUTO_APPROVED, doc.Status);
        Assert.NotNull(doc.AutoApprovedAt);
    }

    [Fact]
    public void Document_InvalidTransition_ShouldThrowAndNotModifyStatus()
    {
        var doc = new Document
        {
            DocId = "DOC-TEST-002",
            IdempotencyKey = "test:2",
            SourceType = SourceType.PDF_NATIVE,
            TargetSchema = "SI_V1",
            SchemaVersion = "1.0",
            RawFilePath = "raw/sample.pdf"
        };

        Assert.Throws<InvalidStateTransitionException>(() => doc.TransitionTo(DocumentStatus.DISPATCHED));
        Assert.Equal(DocumentStatus.RECEIVED, doc.Status);
        Assert.Empty(doc.Events);
    }
}
