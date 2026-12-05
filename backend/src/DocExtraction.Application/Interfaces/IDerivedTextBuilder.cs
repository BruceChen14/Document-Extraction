using DocExtraction.Application.DTOs;

namespace DocExtraction.Application.Interfaces;

public interface IDerivedTextBuilder
{
    string BuilderVersion { get; }
    DerivedTextBuildResult Build(DocumentRepresentationDto representation, string blockNamespace = "TARGET", bool includeQuotedHistory = false);
    int EstimateTokens(string text);
}
