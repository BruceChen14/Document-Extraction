namespace DocExtraction.Application.Interfaces;

public class OutputResult
{
    public bool Success { get; init; }
    public string? Destination { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public int? HttpStatusCode { get; init; }

    public static OutputResult Ok(string destination, int? httpStatusCode = null) => new()
    {
        Success = true,
        Destination = destination,
        HttpStatusCode = httpStatusCode
    };

    public static OutputResult Fail(string errorCode, string errorMessage, int? httpStatusCode = null) => new()
    {
        Success = false,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage,
        HttpStatusCode = httpStatusCode
    };
}

public interface IDocumentOutputAdapter
{
    string AdapterName { get; }

    Task<OutputResult> SendAsync(
        string dispatchKey,
        string payloadJson,
        CancellationToken cancellationToken = default);
}
