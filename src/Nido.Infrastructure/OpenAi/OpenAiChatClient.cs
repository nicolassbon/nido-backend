using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nido.Application.Common.OpenAi;

namespace Nido.Infrastructure.OpenAi;

public sealed class OpenAiChatClient : IOpenAiChatClient
{
    private readonly HttpClient _httpClient;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiChatClient> _logger;

    public OpenAiChatClient(
        HttpClient httpClient,
        IOptions<OpenAiOptions> options,
        ILogger<OpenAiChatClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<string> CompleteChatAsync(OpenAiChatRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var apiKey = _options.ApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new OpenAiUnavailableException(
                "El servicio de IA no está configurado en este entorno.");
        }

        // A blank env var (e.g. OpenAI__Model=${OPENAI_MODEL:-} in docker-compose) must not send an empty model.
        var textModel = string.IsNullOrWhiteSpace(_options.Model) ? OpenAiOptions.DefaultModel : _options.Model.Trim();
        var model = request.UseVisionModel && !string.IsNullOrWhiteSpace(_options.VisionModel)
            ? _options.VisionModel.Trim()
            : textModel;

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new OpenAiUnavailableException(
                "El modelo de IA no está configurado en este entorno.");
        }

        var payloadJson = BuildRequestPayload(request, model);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(httpRequest, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "OpenAI request timed out for model {Model}.", model);
            throw new OpenAiUnavailableException(
                "El servicio de IA tardó demasiado en responder. Intentá nuevamente en unos minutos.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "OpenAI HTTP request failed for model {Model}.", model);
            throw new OpenAiUnavailableException(
                "El servicio de IA no está disponible en este momento. Intentá nuevamente en unos minutos.",
                ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "OpenAI returned non-success status {StatusCode} for model {Model}.",
                    (int)response.StatusCode,
                    model);
                throw new OpenAiUnavailableException(
                    "El servicio de IA no está disponible en este momento. Intentá nuevamente en unos minutos.");
            }

            var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ExtractAssistantContent(responseBody);
        }
    }

    private static string BuildRequestPayload(OpenAiChatRequest request, string model)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["temperature"] = request.Temperature,
            ["messages"] = request.Messages.Select(ToMessagePayload).ToArray()
        };

        if (request.JsonMode)
        {
            payload["response_format"] = new Dictionary<string, string>
            {
                ["type"] = "json_object"
            };
        }

        if (request.MaxTokens.HasValue)
        {
            payload["max_tokens"] = request.MaxTokens.Value;
        }

        return JsonSerializer.Serialize(payload);
    }

    private static object ToMessagePayload(OpenAiChatMessage message)
    {
        if (message.Image is null)
        {
            return new Dictionary<string, object?>
            {
                ["role"] = message.Role,
                ["content"] = message.Content
            };
        }

        var mimeType = string.IsNullOrWhiteSpace(message.Image.ContentType)
            ? "image/jpeg"
            : message.Image.ContentType.Trim();
        var dataUrl = $"data:{mimeType};base64,{Convert.ToBase64String(message.Image.Content)}";

        var parts = new object[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = message.Content
            },
            new Dictionary<string, object?>
            {
                ["type"] = "image_url",
                ["image_url"] = new Dictionary<string, string>
                {
                    ["url"] = dataUrl
                }
            }
        };

        return new Dictionary<string, object?>
        {
            ["role"] = message.Role,
            ["content"] = parts
        };
    }

    private static string ExtractAssistantContent(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new OpenAiInvalidResponseException("La IA devolvió una respuesta inválida.");
            }

            var firstChoice = choices[0];
            if (!firstChoice.TryGetProperty("message", out var message) ||
                !message.TryGetProperty("content", out var contentElement) ||
                contentElement.ValueKind != JsonValueKind.String)
            {
                throw new OpenAiInvalidResponseException("La IA devolvió una respuesta inválida.");
            }

            return contentElement.GetString() ?? string.Empty;
        }
        catch (JsonException ex)
        {
            throw new OpenAiInvalidResponseException("La IA devolvió una respuesta inválida.", ex);
        }
    }
}
