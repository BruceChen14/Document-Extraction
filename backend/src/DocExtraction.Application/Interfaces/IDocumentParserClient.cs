using DocExtraction.Application.DTOs;

namespace DocExtraction.Application.Interfaces;

public interface IDocumentParserClient
{
    Task<ParseDocumentResult> ParseAsync(ParseDocumentRequest request, CancellationToken cancellationToken = default);
}
