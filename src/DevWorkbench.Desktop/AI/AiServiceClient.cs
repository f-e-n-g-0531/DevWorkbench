using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevWorkbench.Desktop;

internal sealed class AiReviewTimeoutException(string message) : Exception(message);

internal static class AiServiceClient
{
    internal const int MaximumResponseBytes = 1024 * 1024;
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    internal static readonly HttpClient Client = CreateClient(CreateHandler());
    internal static readonly HttpClient ReportClient = new(CreateHandler())
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = MaximumResponseBytes
    };
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static void CheckInputSize(string patch)
    {
        if (string.IsNullOrWhiteSpace(patch))
            throw new InvalidDataException(UiText.Get("没有可审查的文本差异。"));
    }

    internal static HttpClientHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false
    };

    internal static HttpClient CreateClient(HttpMessageHandler handler) => new(handler, disposeHandler: true)
    {
        Timeout = RequestTimeout,
        MaxResponseContentBufferSize = MaximumResponseBytes
    };

    internal static async Task<AiReviewModel[]> FetchModelsAsync(AiReviewProfile profile, CancellationToken token)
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
        var address = new UriBuilder(baseAddress) { Path = path + route, Query = "", Fragment = "" }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        ApplyAuthentication(request, profile);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException(UiText.Format("获取模型失败（HTTP {0}）。", (int)response.StatusCode));
        var bytes = await ReadResponseBytesAsync(response.Content, token);
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var entries)
                && !document.RootElement.TryGetProperty("models", out entries))
                throw new InvalidDataException(UiText.Get("模型列表响应格式无效。"));
            if (entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException(UiText.Get("模型列表响应格式无效。"));
            return entries.EnumerateArray().Select(entry =>
            {
                var id = StringProperty(entry, "id") ?? StringProperty(entry, "name");
                if (id?.StartsWith("models/", StringComparison.Ordinal) == true)
                    id = id["models/".Length..];
                if (string.IsNullOrWhiteSpace(id))
                    return null;
                return new AiReviewModel(id,
                    StringProperty(entry, "display_name") ?? StringProperty(entry, "displayName") ?? "",
                    IntProperty(entry, "context_length") ?? IntProperty(entry, "inputTokenLimit"),
                    IntProperty(entry, "max_output_tokens") ?? IntProperty(entry, "outputTokenLimit"));
            }).Where(model => model is not null).Cast<AiReviewModel>().DistinctBy(model => model.Id, StringComparer.Ordinal).ToArray();
        }
        catch (JsonException)
        {
            throw new InvalidDataException(UiText.Get("模型列表响应格式无效。"));
        }

        static string? StringProperty(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static int? IntProperty(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : null;
    }

    internal static async Task<T> SendAsync<T>(AiReviewProfile profile, string input, string prompt,
        Func<string, T> parse, CancellationToken token, HttpClient client, bool isReport = false)
    {
        if (profile.RequestAddress is not { } address || !profile.IsConfigured || profile.DefaultModel is not { } model)
            throw new InvalidDataException(UiText.Get("请先配置 AI 接口地址和模型。"));
        CheckInputSize(input);
        token.ThrowIfCancellationRequested();

        var requestBody = CreateRequestBodyWithPrompt(profile, model, input, prompt);
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        ApplyAuthentication(request, profile);
        request.Content = new ByteArrayContent(requestBody);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        using var timeout = isReport ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout?.CancelAfter(RequestTimeout);
        var requestToken = timeout?.Token ?? token;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
            if (isReport && (int)response.StatusCode is 408 or 504)
                throw new AiReviewTimeoutException(UiText.Format("报告服务返回超时（HTTP {0}）。", (int)response.StatusCode));
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException(UiText.Format("AI 接口请求失败（HTTP {0}）。", (int)response.StatusCode));
            var responseBody = await ReadResponseBytesAsync(response.Content, requestToken);
            return AiProtocolResponse.Parse(responseBody, profile.Protocol, parse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (isReport)
                throw new InvalidDataException(UiText.Get("无法连接 AI 接口或读取响应。"));
            throw new AiReviewTimeoutException(UiText.Get("AI 接口请求超时，请缩小审查范围后重试。"));
        }
        catch (HttpRequestException)
        {
            throw new InvalidDataException(UiText.Get("无法连接 AI 接口或读取响应。"));
        }
        catch (IOException)
        {
            throw new InvalidDataException(UiText.Get("无法连接 AI 接口或读取响应。"));
        }
    }

    internal static byte[] CreateRequestBodyWithPrompt(AiReviewProfile profile, AiReviewModel model, string patch, string prompt)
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

    private static void ApplyAuthentication(HttpRequestMessage request, AiReviewProfile profile)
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

    private static async Task<byte[]> ReadResponseBytesAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength is long length && length > MaximumResponseBytes)
            throw ResponseTooLarge();

        await using var stream = await content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var rented = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(rented, token);
                if (read == 0)
                    break;

                if (buffer.Length + read > MaximumResponseBytes)
                    throw ResponseTooLarge();
                buffer.Write(rented, 0, read);
            }
            return buffer.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static InvalidDataException ResponseTooLarge() =>
        new(UiText.Get("AI 响应超过 1 MiB 上限，请缩小审查范围或更换模型后重试。"));
}
