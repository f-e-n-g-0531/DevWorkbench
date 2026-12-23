using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;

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

    internal static async Task<AiReviewModel[]> FetchModelsAsync(AiReviewProfile profile, CancellationToken token,
        HttpClient? client = null, TimeSpan? timeout = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout ?? RequestTimeout);
        token = budget.Token;
        var address = AiProtocolRequest.ModelsAddress(profile);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        AiProtocolRequest.ApplyAuthentication(request, profile);
        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException(UiText.Format("获取模型失败（HTTP {0}）。", (int)response.StatusCode));
        var bytes = await ReadResponseBytesAsync(response.Content, token);
        return AiProtocolResponse.ParseModels(bytes);
    }

    internal static async Task<T> SendAsync<T>(AiReviewProfile profile, string input, string prompt,
        Func<string, T> parse, CancellationToken token, HttpClient client, bool isReport = false)
    {
        if (profile.RequestAddress is not { } address || !profile.IsConfigured || profile.DefaultModel is not { } model)
            throw new InvalidDataException(UiText.Get("请先配置 AI 接口地址和模型。"));
        CheckInputSize(input);
        token.ThrowIfCancellationRequested();

        var requestBody = AiProtocolRequest.Serialize(profile, model, input, prompt);
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        AiProtocolRequest.ApplyAuthentication(request, profile);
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
