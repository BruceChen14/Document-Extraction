using System.Text;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Infrastructure.Output;

/// <summary>
/// Optional V1 HTTP Output Adapter (activated when Output:Mode == "HTTP").
/// Sends payloadJson via HTTP POST with Idempotency-Key set to dispatchKey.
/// </summary>
public class HttpOutputAdapter : IDocumentOutputAdapter
{
    private readonly HttpClient _httpClient;
    private readonly OutputOptions _options;

    public string AdapterName => "HTTP";

    public HttpOutputAdapter(HttpClient httpClient, OutputOptions options)
    {
        _httpClient = httpClient;
        _options = options;
    }

    public async Task<OutputResult> SendAsync(
        string dispatchKey,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.HttpEndpointUrl))
        {
            return OutputResult.Fail("OUTPUT_FAILED", "Output:HttpEndpointUrl is not configured.");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _options.HttpEndpointUrl)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("Idempotency-Key", dispatchKey);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                return OutputResult.Ok(_options.HttpEndpointUrl, statusCode);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var snippet = body.Length > 300 ? body[..300] : body;
            return OutputResult.Fail(
                "OUTPUT_FAILED",
                $"Downstream HTTP endpoint returned {statusCode} ({response.ReasonPhrase}): {snippet}",
                statusCode);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return OutputResult.Fail("OUTPUT_FAILED", $"Downstream HTTP request timed out: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return OutputResult.Fail("OUTPUT_FAILED", $"Downstream HTTP request failed: {ex.Message}");
        }
    }
}
