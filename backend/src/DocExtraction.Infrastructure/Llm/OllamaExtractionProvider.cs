using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocExtraction.Infrastructure.Llm;

public class OllamaExtractionProvider : IExtractionProvider
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _defaultModel;
    private readonly double _temperature;
    private readonly int _timeoutSeconds;
    private readonly int _maxOutputTokens;
    private readonly int _contextWindow;
    private readonly bool _useJsonSchemaFormat;
    private readonly int _maxJsonRetries;
    private readonly ILogger<OllamaExtractionProvider> _logger;

    public string ProviderName => "Ollama";

    public OllamaExtractionProvider(
        HttpClient httpClient,
        IConfiguration configuration,
        ILogger<OllamaExtractionProvider> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        _baseUrl = (configuration["LLM:BaseUrl"] ?? "http://localhost:11434").TrimEnd('/');
        _defaultModel = configuration["LLM:Model"] ?? "llama3.1:latest";
        _temperature = double.TryParse(configuration["LLM:Temperature"], out var temp) ? temp : 0.0;
        _timeoutSeconds = int.TryParse(configuration["LLM:TimeoutSeconds"], out var timeout) ? timeout : 120;
        _maxOutputTokens = int.TryParse(configuration["LLM:MaxOutputTokens"], out var maxOut) ? maxOut : 4096;
        _contextWindow = int.TryParse(configuration["LLM:ContextWindow"], out var ctx) ? ctx : 8192;
        _useJsonSchemaFormat = !bool.TryParse(configuration["LLM:UseJsonSchemaFormat"], out var useSchema) || useSchema;
        _maxJsonRetries = int.TryParse(configuration["LLM:MaxJsonRetries"], out var retries) ? Math.Clamp(retries, 0, 2) : 1;
    }

    public async Task<ExtractionProviderResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrWhiteSpace(request.ModelOverride)
            ? _defaultModel
            : request.ModelOverride.Trim();

        var useJsonSchemaFormat = request.UseJsonSchemaFormatOverride ?? _useJsonSchemaFormat;
        var useJsonFormat = request.UseJsonFormatOverride ?? true;
        var temperature = request.TemperatureOverride ?? _temperature;
        var maxOutputTokens = request.MaxOutputTokensOverride ?? _maxOutputTokens;
        var contextWindow = request.ContextWindowOverride ?? _contextWindow;
        var effectiveBaseUrl = string.IsNullOrWhiteSpace(request.BaseUrlOverride)
            ? _baseUrl
            : request.BaseUrlOverride.Trim().TrimEnd('/');

        object? formatObj = useJsonFormat ? "json" : null;
        if (useJsonSchemaFormat && !string.IsNullOrWhiteSpace(request.JsonSchemaText))
        {
            try
            {
                using var schemaDoc = JsonDocument.Parse(request.JsonSchemaText);
                formatObj = schemaDoc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Invalid JSON schema text for docId {DocId}; falling back to format='json'.", request.DocId);
                formatObj = useJsonFormat ? "json" : null;
            }
        }

        var sw = Stopwatch.StartNew();
        var endpoint = $"{effectiveBaseUrl}/api/chat";
        string? lastRaw = null;
        string? lastError = null;
        int? promptTokens = null;
        int? completionTokens = null;

        var maxAttempts = 1 + _maxJsonRetries;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            var messages = new List<OllamaChatMessageDto>
            {
                new() { Role = "system", Content = request.SystemPrompt }
            };

            // Add canonical few-shot samples as distinct multi-turn chat exchanges
            foreach (var turn in request.FewShotTurns)
            {
                messages.Add(new OllamaChatMessageDto { Role = "user", Content = turn.UserContent });
                messages.Add(new OllamaChatMessageDto { Role = "assistant", Content = turn.AssistantContent });
            }

            messages.Add(new OllamaChatMessageDto { Role = "user", Content = request.UserPrompt });

            if (attempt > 0)
            {
                messages.Add(new OllamaChatMessageDto
                {
                    Role = "user",
                    Content = "Your previous response was not valid JSON. Output ONLY a single strictly valid JSON object conforming to the schema, with no markdown fences or commentary."
                });
            }

            var payload = new OllamaChatRequestDto
            {
                Model = model,
                Messages = messages,
                Stream = false,
                Format = formatObj,
                Options = new OllamaOptionsDto
                {
                    Temperature = temperature,
                    NumPredict = maxOutputTokens,
                    NumCtx = contextWindow
                }
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));

            HttpResponseMessage httpResp;
            try
            {
                var jsonBody = JsonSerializer.Serialize(payload);
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };
                httpResp = await _httpClient.SendAsync(httpReq, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                sw.Stop();
                _logger.LogError("Ollama inference timed out for docId {DocId}, model {Model} after {Timeout}s.", request.DocId, model, _timeoutSeconds);
                return new ExtractionProviderResult
                {
                    Success = false,
                    ModelName = model,
                    DurationMs = sw.ElapsedMilliseconds,
                    RetryCount = attempt,
                    ErrorCode = "LLM_TIMEOUT",
                    ErrorMessage = $"Ollama inference timed out after {_timeoutSeconds}s."
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logger.LogError(ex, "Ollama HTTP request failed for docId {DocId}, model {Model}.", request.DocId, model);
                return new ExtractionProviderResult
                {
                    Success = false,
                    ModelName = model,
                    DurationMs = sw.ElapsedMilliseconds,
                    RetryCount = attempt,
                    ErrorCode = "LLM_HTTP_ERROR",
                    ErrorMessage = $"Ollama HTTP request failed: {ex.Message}"
                };
            }

            if (!httpResp.IsSuccessStatusCode)
            {
                var body = await httpResp.Content.ReadAsStringAsync(cancellationToken);
                sw.Stop();
                _logger.LogError("Ollama returned HTTP {Status} for docId {DocId}, model {Model}.", (int)httpResp.StatusCode, request.DocId, model);
                return new ExtractionProviderResult
                {
                    Success = false,
                    ModelName = model,
                    DurationMs = sw.ElapsedMilliseconds,
                    RetryCount = attempt,
                    ErrorCode = "LLM_HTTP_ERROR",
                    ErrorMessage = $"Ollama returned HTTP {(int)httpResp.StatusCode}: {Truncate(body, 300)}"
                };
            }

            OllamaChatResponseDto? chatResp;
            try
            {
                chatResp = await httpResp.Content.ReadFromJsonAsync<OllamaChatResponseDto>(cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new ExtractionProviderResult
                {
                    Success = false,
                    ModelName = model,
                    DurationMs = sw.ElapsedMilliseconds,
                    RetryCount = attempt,
                    ErrorCode = "LLM_INVALID_RESPONSE",
                    ErrorMessage = $"Failed to deserialize Ollama chat response: {ex.Message}"
                };
            }

            lastRaw = chatResp?.Message?.Content;
            promptTokens = chatResp?.PromptEvalCount;
            completionTokens = chatResp?.EvalCount;

            if (TryExtractValidJsonObject(lastRaw, out var normalizedJson, out var parseErr))
            {
                sw.Stop();
                _logger.LogInformation(
                    "Ollama extraction succeeded for docId {DocId} using model {Model} in {DurationMs}ms (attempt {Attempt}, promptTokens={PromptTokens}, evalTokens={EvalTokens}).",
                    request.DocId, model, sw.ElapsedMilliseconds, attempt + 1, promptTokens, completionTokens);

                return new ExtractionProviderResult
                {
                    Success = true,
                    RawResponseContent = lastRaw,
                    NormalizedJson = normalizedJson,
                    ModelName = chatResp?.Model ?? model,
                    DurationMs = sw.ElapsedMilliseconds,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    RetryCount = attempt
                };
            }

            lastError = parseErr;
            _logger.LogWarning("Ollama returned invalid JSON for docId {DocId} on attempt {Attempt}: {Error}", request.DocId, attempt + 1, parseErr);
        }

        sw.Stop();
        return new ExtractionProviderResult
        {
            Success = false,
            RawResponseContent = lastRaw,
            ModelName = model,
            DurationMs = sw.ElapsedMilliseconds,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            RetryCount = _maxJsonRetries,
            ErrorCode = "LLM_INVALID_JSON",
            ErrorMessage = $"Model did not return valid JSON object after {maxAttempts} attempt(s): {lastError}"
        };
    }

    public static bool TryExtractValidJsonObject(string? rawContent, out string? normalizedJson, out string? error)
    {
        normalizedJson = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawContent))
        {
            error = "Empty model response.";
            return false;
        }

        var cleaned = rawContent.Trim();

        // Strip accidental ```json ... ``` fences
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = cleaned.IndexOf('\n');
            if (firstNewline >= 0)
            {
                cleaned = cleaned[(firstNewline + 1)..];
            }
            if (cleaned.EndsWith("```", StringComparison.Ordinal))
            {
                cleaned = cleaned[..^3];
            }
            cleaned = cleaned.Trim();
        }

        if (TryParseJsonObject(cleaned, out normalizedJson, out error))
        {
            return true;
        }

        // Fallback for format=null finetuned outputs: extract balanced outer { ... } block
        // and tolerate minor trailing commas (without inventing any missing business fields).
        if (TryExtractBalancedJsonObject(cleaned, out var candidate))
        {
            if (TryParseJsonObject(candidate, out normalizedJson, out error))
            {
                return true;
            }

            var withoutTrailingCommas = System.Text.RegularExpressions.Regex.Replace(candidate, @",\s*([}\]])", "$1");
            if (!string.Equals(withoutTrailingCommas, candidate, StringComparison.Ordinal) &&
                TryParseJsonObject(withoutTrailingCommas, out normalizedJson, out error))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseJsonObject(string jsonText, out string? normalizedJson, out string? error)
    {
        normalizedJson = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = $"Expected JSON object at root, got {doc.RootElement.ValueKind}.";
                return false;
            }
            normalizedJson = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryExtractBalancedJsonObject(string text, out string candidate)
    {
        candidate = string.Empty;
        var start = text.IndexOf('{');
        if (start < 0) return false;

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    candidate = text[start..(i + 1)];
                    return true;
                }
            }
        }

        return false;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }
}
