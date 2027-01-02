using System.Net;
using System.Text;
using System.Text.Json;
using DocExtraction.Application.DTOs;
using DocExtraction.Infrastructure.Llm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DocExtraction.Tests.Unit.Llm;

public class OllamaExtractionProviderTests
{
    private class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _handler;
        public int CallCount { get; private set; }
        public string? LastRequestBody { get; private set; }
        public Uri? LastRequestUri { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequestUri = request.RequestUri;
            if (request.Content != null)
            {
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }
            return await _handler(request, CallCount, cancellationToken);
        }
    }

    private class SimpleConfig : IConfiguration
    {
        private readonly Dictionary<string, string?> _values;
        public SimpleConfig(Dictionary<string, string?> values) => _values = values;
        public string? this[string key]
        {
            get => _values.TryGetValue(key, out var v) ? v : null;
            set => _values[key] = value;
        }
        public IEnumerable<IConfigurationSection> GetChildren() => Array.Empty<IConfigurationSection>();
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => throw new NotImplementedException();
        public IConfigurationSection GetSection(string key) => throw new NotImplementedException();
    }

    private static IConfiguration BuildConfig(int timeoutSec = 30, int maxRetries = 1)
    {
        return new SimpleConfig(new Dictionary<string, string?>
        {
            ["LLM:BaseUrl"] = "http://localhost:11434",
            ["LLM:Model"] = "llama3.1:latest",
            ["LLM:Temperature"] = "0",
            ["LLM:TimeoutSeconds"] = timeoutSec.ToString(),
            ["LLM:MaxOutputTokens"] = "2048",
            ["LLM:UseJsonSchemaFormat"] = "true",
            ["LLM:MaxJsonRetries"] = maxRetries.ToString()
        });
    }

    [Fact]
    public async Task ExtractAsync_ValidResponse_ShouldSendJsonSchemaFormatAndParseJson()
    {
        var handler = new StubHttpMessageHandler((_, _, _) =>
        {
            var respJson = JsonSerializer.Serialize(new
            {
                model = "llama3.1:latest",
                message = new { role = "assistant", content = "{\"schema\":\"SI_V1\",\"schemaVersion\":\"1.0\"}" },
                done = true,
                prompt_eval_count = 120,
                eval_count = 45
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            });
        });

        var provider = new OllamaExtractionProvider(new HttpClient(handler), BuildConfig(), NullLogger<OllamaExtractionProvider>.Instance);
        var result = await provider.ExtractAsync(new ExtractionRequest
        {
            DocId = "DOC-1",
            SystemPrompt = "SYS",
            UserPrompt = "USR",
            JsonSchemaText = "{\"type\":\"object\",\"properties\":{\"schema\":{\"type\":\"string\"}}}"
        });

        Assert.True(result.Success);
        Assert.Equal("llama3.1:latest", result.ModelName);
        Assert.Equal(120, result.PromptTokens);
        Assert.Equal(45, result.CompletionTokens);
        Assert.Contains("\"schema\": \"SI_V1\"", result.NormalizedJson);
        Assert.NotNull(handler.LastRequestBody);
        Assert.Contains("\"stream\":false", handler.LastRequestBody);
        Assert.Contains("\"format\":{\"type\":\"object\"", handler.LastRequestBody);
    }

    [Fact]
    public async Task ExtractAsync_InvalidJsonThenValidOnRetry_ShouldSucceed()
    {
        var handler = new StubHttpMessageHandler((_, callNum, _) =>
        {
            var content = callNum == 1
                ? "Sorry, here is the data: NOT JSON"
                : "```json\n{\"schema\":\"SI_V1\"}\n```";
            var respJson = JsonSerializer.Serialize(new
            {
                model = "llama3.1:latest",
                message = new { role = "assistant", content },
                done = true
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            });
        });

        var provider = new OllamaExtractionProvider(new HttpClient(handler), BuildConfig(maxRetries: 1), NullLogger<OllamaExtractionProvider>.Instance);
        var result = await provider.ExtractAsync(new ExtractionRequest
        {
            DocId = "DOC-RETRY",
            SystemPrompt = "SYS",
            UserPrompt = "USR"
        });

        Assert.True(result.Success);
        Assert.Equal(2, handler.CallCount);
        Assert.Equal(1, result.RetryCount);
        Assert.Contains("\"SI_V1\"", result.NormalizedJson);
    }

    [Fact]
    public async Task ExtractAsync_AlwaysInvalidJson_ShouldReturnLlmInvalidJson()
    {
        var handler = new StubHttpMessageHandler((_, _, _) =>
        {
            var respJson = JsonSerializer.Serialize(new
            {
                model = "llama3.1:latest",
                message = new { role = "assistant", content = "{ broken json" },
                done = true
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            });
        });

        var provider = new OllamaExtractionProvider(new HttpClient(handler), BuildConfig(maxRetries: 1), NullLogger<OllamaExtractionProvider>.Instance);
        var result = await provider.ExtractAsync(new ExtractionRequest
        {
            DocId = "DOC-BAD-JSON",
            SystemPrompt = "SYS",
            UserPrompt = "USR"
        });

        Assert.False(result.Success);
        Assert.Equal("LLM_INVALID_JSON", result.ErrorCode);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task ExtractAsync_Timeout_ShouldReturnLlmTimeout()
    {
        var handler = new StubHttpMessageHandler(async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var provider = new OllamaExtractionProvider(new HttpClient(handler), BuildConfig(timeoutSec: 1), NullLogger<OllamaExtractionProvider>.Instance);
        var result = await provider.ExtractAsync(new ExtractionRequest
        {
            DocId = "DOC-TIMEOUT",
            SystemPrompt = "SYS",
            UserPrompt = "USR"
        });

        Assert.False(result.Success);
        Assert.Equal("LLM_TIMEOUT", result.ErrorCode);
    }

    [Fact]
    public async Task ExtractAsync_UseJsonFormatFalseAndBaseUrlOverride_ShouldOmitFormatAndRouteToCustomUrl()
    {
        var handler = new StubHttpMessageHandler((_, _, _) =>
        {
            var respJson = JsonSerializer.Serialize(new
            {
                model = "dg-request-phi4-mini:v2",
                message = new { role = "assistant", content = "Result:\n{\"schema\":\"DG_REQUEST_V1\",\"schemaVersion\":\"1.0\",}\nDone." },
                done = true,
                prompt_eval_count = 1072,
                eval_count = 350
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            });
        });

        var provider = new OllamaExtractionProvider(new HttpClient(handler), BuildConfig(), NullLogger<OllamaExtractionProvider>.Instance);
        var result = await provider.ExtractAsync(new ExtractionRequest
        {
            DocId = "DOC-HF",
            SystemPrompt = "TASK=EXTRACT SCHEMA=DG_REQUEST_V1 VERSION=1.0 MODE=EVIDENCE_STRICT",
            UserPrompt = "<TARGET_DOCUMENT>body</TARGET_DOCUMENT>",
            ModelOverride = "dg-request-phi4-mini:v2",
            UseJsonSchemaFormatOverride = false,
            UseJsonFormatOverride = false,
            BaseUrlOverride = "http://127.0.0.1:11435/"
        });

        Assert.True(result.Success);
        Assert.Equal("http://127.0.0.1:11435/api/chat", handler.LastRequestUri?.ToString());
        Assert.NotNull(handler.LastRequestBody);
        Assert.DoesNotContain("\"format\"", handler.LastRequestBody);
        Assert.Contains("\"DG_REQUEST_V1\"", result.NormalizedJson);
    }
}
