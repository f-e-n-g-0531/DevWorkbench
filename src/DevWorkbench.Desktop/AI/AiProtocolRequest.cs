using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevWorkbench.Desktop;

internal static class AiProtocolRequest
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static byte[] Serialize(AiReviewProfile profile, AiReviewModel model, string patch, string prompt)
    {
        object payload = profile.Protocol switch
        {
            AiReviewProtocol.OpenAiChatCompletions => new
            {
                model = model.Id,
                messages = new[] { new { role = "system", content = prompt }, new { role = "user", content = patch } },
                max_tokens = model.MaxOutputTokens,
                reasoning_effort = Optional(model.ReasoningEffort)
            },
            AiReviewProtocol.OpenAiResponses => new
            {
                model = model.Id,
                input = new[]
                {
                    new { role = "system", content = new[] { new { type = "input_text", text = prompt } } },
                    new { role = "user", content = new[] { new { type = "input_text", text = patch } } }
                },
                max_output_tokens = model.MaxOutputTokens,
                reasoning = Optional(model.ReasoningEffort) is { } effort ? new { effort } : null
            },
            AiReviewProtocol.AnthropicMessages => new
            {
                model = model.Id,
                system = prompt,
                messages = new[] { new { role = "user", content = patch } },
                max_tokens = model.MaxOutputTokens ?? 4096
            },
            AiReviewProtocol.GeminiGenerateContent => new
            {
                systemInstruction = new { parts = new[] { new { text = prompt } } },
                contents = new[] { new { role = "user", parts = new[] { new { text = patch } } } },
                generationConfig = model.MaxOutputTokens is { } outputTokens
                    ? new { responseMimeType = "application/json", maxOutputTokens = (int?)outputTokens }
                    : new { responseMimeType = "application/json", maxOutputTokens = (int?)null }
            },
            _ => throw new InvalidDataException(UiText.Get("不支持此 AI 接口协议。"))
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload, RequestJson);

        static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    internal static void ApplyAuthentication(HttpRequestMessage request, AiReviewProfile profile)
    {
        if (string.IsNullOrEmpty(profile.ApiKey))
            return;
        switch (profile.Protocol)
        {
            case AiReviewProtocol.OpenAiChatCompletions:
            case AiReviewProtocol.OpenAiResponses:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.ApiKey);
                break;
            case AiReviewProtocol.AnthropicMessages:
                request.Headers.TryAddWithoutValidation("x-api-key", profile.ApiKey);
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                break;
            case AiReviewProtocol.GeminiGenerateContent:
                request.Headers.TryAddWithoutValidation("x-goog-api-key", profile.ApiKey);
                break;
        }
    }

    internal static Uri ModelsAddress(AiReviewProfile profile)
    {
        if (profile.BaseAddress is not { } baseAddress)
            throw new InvalidDataException(UiText.Get("请输入有效的 AI API 地址。"));
        var path = baseAddress.AbsolutePath.TrimEnd('/');
        string route;
        switch (profile.Protocol)
        {
            case AiReviewProtocol.OpenAiChatCompletions:
            case AiReviewProtocol.OpenAiResponses:
                if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                    path = path[..^"/chat/completions".Length];
                else if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                    path = path[..^"/responses".Length];
                route = "/models";
                break;
            case AiReviewProtocol.AnthropicMessages:
                if (path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
                    path = path[..^"/messages".Length];
                route = path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/models" : "/v1/models";
                break;
            case AiReviewProtocol.GeminiGenerateContent:
                route = "/v1beta/models";
                break;
            default:
                throw new InvalidDataException(UiText.Get("不支持此 AI 接口协议。"));
        }
        return new UriBuilder(baseAddress) { Path = path + route, Query = "", Fragment = "" }.Uri;
    }
}
