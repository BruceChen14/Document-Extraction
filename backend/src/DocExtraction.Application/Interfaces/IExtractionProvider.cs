using DocExtraction.Application.DTOs;

namespace DocExtraction.Application.Interfaces;

public interface IExtractionProvider
{
    string ProviderName { get; }
    Task<ExtractionProviderResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken = default);
}
