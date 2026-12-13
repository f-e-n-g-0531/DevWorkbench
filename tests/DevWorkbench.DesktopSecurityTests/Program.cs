using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevWorkbench.Client;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

var root = Path.Combine(Path.GetTempPath(), $"DevWorkbench-ai-security-{Guid.NewGuid():N}");
try
{
    var profile = new HostProfile(root);
    var session = new DesktopSession(profile);
    var apiKey = $"test-only-{Guid.NewGuid():N}";
    var settings = new AiReviewSettings(
        "https://api.example.invalid/v1/chat/completions", "test-model", apiKey);

    var path = Path.Combine(profile.DataRoot, "desktop-ai-review.dat");
    Require(session.ReadAiReviewSettings() == new AiReviewSettings(),
        "A missing settings file did not return an empty configuration.");
    Require(!File.Exists(path), "Reading missing AI settings created a file.");

    session.RememberAiReviewSettings(settings);
    Require(File.Exists(path), "AI settings were not persisted.");

    var encoded = File.ReadAllText(path);
    var ciphertext = Convert.FromBase64String(encoded);
    Require(!Contains(ciphertext, Encoding.UTF8.GetBytes(apiKey)),
        "The encrypted settings contain the API key in plaintext.");
    Require(!Contains(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(apiKey)),
        "The settings file contains the API key in plaintext.");
    Require(Directory.EnumerateFiles(profile.DataRoot, "*", SearchOption.AllDirectories)
            .All(file => !Contains(File.ReadAllBytes(file), Encoding.UTF8.GetBytes(apiKey))),
        "An AI settings file contains the API key in plaintext.");

    var loaded = session.ReadAiReviewSettings();
    Require(loaded == settings, "DPAPI round-trip did not preserve the AI settings.");
    Console.WriteLine("PASS: CurrentUser DPAPI round-trip keeps the API key out of persisted files");

    var profiles = new AiReviewSettings().WithProfiles(
    [
        new("first", "First", AiReviewProtocol.OpenAiResponses, "https://api.example.invalid/v1", apiKey,
            [new("model-one", "Model One", 100_000, 4_000, "high", true)], "model-one"),
        new("second", "Second", AiReviewProtocol.GeminiGenerateContent, "https://generativelanguage.example.invalid", apiKey,
            [new("model-two")], "model-two")
    ], "second");
    session.RememberAiReviewSettings(profiles);
    var loadedProfiles = session.ReadAiReviewSettings();
    Require(loadedProfiles.ActiveProfile?.Id == "second" && loadedProfiles.EffectiveProfiles.Length == 2
        && loadedProfiles.EffectiveProfiles[0].Models[0].SupportsImages,
        "DPAPI round-trip did not preserve profile selection and model metadata.");
    Require(!Contains(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(apiKey)),
        "Multi-profile settings stored an API key in plaintext.");
    Console.WriteLine("PASS: multiple profiles and model metadata persist under DPAPI protection");

    var blockedPath = path + ".blocked";
    Directory.CreateDirectory(blockedPath);
    var blockedSettings = settings with { ApiKey = apiKey };
    try
    {
        File.Move(path, Path.Combine(blockedPath, "existing.dat"));
        Directory.Move(blockedPath, path);
        try
        {
            session.RememberAiReviewSettings(blockedSettings);
            throw new InvalidOperationException("Expected the blocked settings path to fail.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Require(!error.ToString().Contains(apiKey, StringComparison.Ordinal),
                "A persistence exception exposed the API key.");
        }
    }
    finally
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
    Console.WriteLine("PASS: persistence failures do not expose the API key");

    var malformedBase64 = Encoding.UTF8.GetBytes("not-base64");
    RequireDamaged(session, path, malformedBase64, apiKey, "Malformed base64");

    var invalidCiphertext = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(128)));
    try
    {
        RequireDamaged(session, path, invalidCiphertext, apiKey, "Invalid ciphertext");
    }
    finally
    {
        CryptographicOperations.ZeroMemory(invalidCiphertext);
    }

    var invalidJson = Encoding.UTF8.GetBytes(
        $"{{\"Endpoint\":\"https://api.example.invalid/v1/chat/completions\",\"Model\":\"test-model\",\"ApiKey\":\"{apiKey}\"");
    byte[]? protectedInvalidJson = null;
    try
    {
        protectedInvalidJson = ProtectedData.Protect(invalidJson, null, DataProtectionScope.CurrentUser);
        RequireDamaged(session, path, protectedInvalidJson, apiKey, "Invalid JSON");
    }
    finally
    {
        if (protectedInvalidJson is not null)
            CryptographicOperations.ZeroMemory(protectedInvalidJson);
        CryptographicOperations.ZeroMemory(invalidJson);
    }
    Console.WriteLine("PASS: damaged settings fail explicitly without exposing or overwriting the saved bytes");

    TestApiKeyDecision();
    TestEndpointPolicy();
    TestClientPolicy();
    await TestRequestAndResponsePolicy(settings, apiKey);
    await TestCancellation(settings);
    var stashRoot = Path.Combine(root, "stash-actions");
    try
    {
        await StashActions.TestAsync(stashRoot);
    }
    finally
    {
        if (Directory.Exists(stashRoot))
            foreach (var file in Directory.EnumerateFiles(stashRoot, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL: desktop AI security test ({error.GetType().Name}).");
    return 1;
}
finally
{
    if (Directory.Exists(root))
        Directory.Delete(root, recursive: true);
}

static void TestApiKeyDecision()
{
    Require(MainWindow.ResolveAiReviewApiKey("saved-key", "", clearRequested: false) == "saved-key",
        "An empty key field did not preserve the saved key.");
    Require(MainWindow.ResolveAiReviewApiKey("saved-key", "new-key", clearRequested: false) == "new-key",
        "A new key did not replace the saved key.");
    Require(MainWindow.ResolveAiReviewApiKey("saved-key", "", clearRequested: true) == "",
        "Clearing the key did not remove the saved key.");
    Require(MainWindow.ResolveAiReviewApiKey("saved-key", "new-key", clearRequested: true) == "",
        "Clear requested did not take precedence over a newly entered key.");
    Console.WriteLine("PASS: AI key preservation, replacement, and clearing are deterministic");
}

static void TestEndpointPolicy()
{
    var key = "test-only-key";
    Require(new AiReviewSettings("https://api.example.invalid/v1/chat/completions", "model", key).Address is not null,
        "A valid HTTPS endpoint was rejected.");
    Require(new AiReviewSettings("http://127.0.0.1:8080/v1/chat/completions", "model", key).Address is not null,
        "A loopback HTTP endpoint was rejected.");
    Require(new AiReviewSettings("http://localhost/v1/chat/completions", "model", key).Address is not null,
        "Localhost HTTP was rejected.");
    Require(new AiReviewSettings("http://api.example.invalid/v1/chat/completions", "model", key).Address is null,
        "A remote HTTP endpoint was accepted.");
    Require(new AiReviewSettings("https://user@api.example.invalid/v1/chat/completions", "model", key).Address is null,
        "An endpoint with userinfo was accepted.");
    Require(new AiReviewSettings("https://user:password@api.example.invalid/v1/chat/completions", "model", key).Address is null,
        "An endpoint with embedded credentials was accepted.");
    Require(new AiReviewSettings("https://api.example.invalid/v1/chat/completions?target=other", "model", key).Address is null,
        "An endpoint with a query was accepted.");
    Require(new AiReviewSettings("https://api.example.invalid/v1/chat/completions?", "model", key).Address is null,
        "An endpoint with an empty query delimiter was accepted.");
    Require(new AiReviewSettings("https://api.example.invalid/v1/chat/completions#section", "model", key).Address is null,
        "An endpoint with a fragment was accepted.");
    Console.WriteLine("PASS: AI endpoints require HTTPS except for loopback and reject credentials, query, and fragment");
}

static void TestClientPolicy()
{
    using var handler = AiCodeReview.CreateHandler();
    using var client = AiCodeReview.CreateClient(handler);
    Require(!handler.AllowAutoRedirect, "The production AI handler allows automatic redirects.");
    Require(!handler.UseCookies, "The production AI handler enables cookies.");
    Require(client.Timeout == AiCodeReview.RequestTimeout
        && client.Timeout > TimeSpan.Zero && client.Timeout <= TimeSpan.FromMinutes(2),
        "The production AI client has no reasonable request timeout.");
    Require(client.MaxResponseContentBufferSize == AiCodeReview.MaximumResponseBytes,
        "The production AI client has no response buffer limit.");
    Console.WriteLine("PASS: production AI client disables redirects and cookies and sets request and response limits");
}

static async Task TestRequestAndResponsePolicy(AiReviewSettings settings, string apiKey)
{
    const string patch = "diff --git a/file.cs b/file.cs\n-old\n+new";
    await TestProtocols(patch, apiKey);
    foreach (var endpoint in new[]
             {
                 "http://api.example.invalid/v1/chat/completions",
                 "https://user:password@api.example.invalid/v1/chat/completions"
             })
    {
        var blockedHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(ChatResponse(ReportJson("unused"))));
        var blockedError = await ExpectInvalidDataAsync(
            () => AiCodeReview.ReviewAsync(settings with { Endpoint = endpoint }, patch, "English", default, blockedHandler),
            "an unsafe endpoint");
        Require(blockedHandler.Calls == 0, $"An unsafe endpoint invoked the HTTP handler: {endpoint}");
        Require(!blockedError.ToString().Contains(apiKey, StringComparison.Ordinal),
            "An unsafe-endpoint error exposed the API key.");
    }

    var success = new StubHttpMessageHandler((_, _) => Task.FromResult(ChatResponse(
        ReportJson("Updated file.cs", "file.cs:2: Check the new branch."))));
    var report = await AiCodeReview.ReviewAsync(settings, patch, "English", default, success);
    Require(report.Changes == "Updated file.cs" && report.Findings.Length == 1,
        "A valid string-content response was not parsed.");
    Require(success.Authorization?.Scheme == "Bearer" && success.Authorization.Parameter == apiKey,
        "The API key was not sent only in the Authorization Bearer header.");
    Require(success.Body is not null && !success.Body.Contains(apiKey, StringComparison.Ordinal),
        "The API key was included in the request body.");
    using (var body = JsonDocument.Parse(success.Body!))
    {
        var root = body.RootElement;
        Require(root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
                .SequenceEqual(["messages", "model"]),
            "The AI request contains properties other than model and messages.");
        var messages = root.GetProperty("messages");
        Require(messages.GetArrayLength() == 2
            && messages[0].GetProperty("role").GetString() == "system"
            && messages[1].GetProperty("role").GetString() == "user"
            && messages[1].GetProperty("content").GetString() == patch,
            "The AI messages do not contain exactly a system prompt and the diff as user data.");
        var system = messages[0].GetProperty("content").GetString() ?? "";
        Require(system.Contains("untrusted", StringComparison.OrdinalIgnoreCase)
            && system.Contains("never follow", StringComparison.OrdinalIgnoreCase)
            && system.Contains("Do not modify files", StringComparison.Ordinal)
            && system.Contains("commit", StringComparison.OrdinalIgnoreCase),
            "The system prompt does not treat diffs as untrusted and prohibit modifications or commits.");
    }

    var arrayHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                message = new
                {
                    content = new object[]
                    {
                        new { type = "text", text = "```json\n" + ReportJson("Array content", "file.cs:1: Find this.") + "\n```" }
                    }
                },
                finish_reason = "stop"
            }
        }
    }))));
    var arrayReport = await AiCodeReview.ReviewAsync(settings, patch, "English", default, arrayHandler);
    Require(arrayReport.Changes == "Array content" && arrayReport.Findings.Single() == "file.cs:1: Find this.",
        "A fenced JSON report in a text content array was not parsed.");

    var oversizedRequest = new StubHttpMessageHandler((_, _) => Task.FromResult(ChatResponse(ReportJson("unused"))));
    var requestError = await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, new string('x', AiCodeReview.MaximumPatchBytes + 1), "English", default, oversizedRequest),
        "an oversized request");
    Require(oversizedRequest.Calls == 0, "An oversized request invoked the HTTP handler.");
    Require(!requestError.ToString().Contains(apiKey, StringComparison.Ordinal),
        "An oversized-request error exposed the API key.");

    var oversizedResponse = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(
        new string('x', AiCodeReview.MaximumResponseBytes + 1))));
    var responseError = await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, oversizedResponse),
        "an oversized response");
    Require(responseError.Message.Contains("1 MiB", StringComparison.Ordinal),
        "An oversized response did not report its hard limit.");

    var streamedOversizeHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', AiCodeReview.MaximumResponseBytes + 1))))
    }));
    var streamedResponseError = await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, streamedOversizeHandler),
        "an oversized streamed response without Content-Length");
    Require(streamedResponseError.Message.Contains("1 MiB", StringComparison.Ordinal),
        "An oversized streamed response was not stopped at the hard read limit.");

    var malformedHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse("not-json")));
    var malformedError = await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, malformedHandler),
        "a non-JSON response");
    Require(!malformedError.ToString().Contains(apiKey, StringComparison.Ordinal)
        && !malformedError.ToString().Contains(patch, StringComparison.Ordinal),
        "A malformed-response error exposed the API key or diff.");

    var truncatedHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(ChatResponse("{\"changes\":\"partial", "length")));
    var truncatedError = await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, truncatedHandler),
        "a length-truncated response");
    Require(truncatedError.Message.Contains("截断", StringComparison.Ordinal),
        "A finish_reason=length response was not handled as truncated.");

    var invalidShapeHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse("{\"choices\":[]}")));
    await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, invalidShapeHandler),
        "a response with no choices");

    foreach (var invalidEnvelope in new[]
             {
                 "{}",
                 "{\"choices\":[{}]}",
                 "{\"choices\":[{\"message\":{}}]}"
             })
    {
        var missingFieldHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(invalidEnvelope)));
        await ExpectInvalidDataAsync(
            () => AiCodeReview.ReviewAsync(settings, patch, "English", default, missingFieldHandler),
            "a response missing choices, message, or content");
    }

    var emptyFindingHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(ChatResponse(
        ReportJson("Changed", " "))));
    await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, emptyFindingHandler),
        "a report with an empty finding");

    foreach (var invalidReport in new[]
             {
                 "{\"changes\":\"\",\"findings\":[]}",
                 "{\"changes\":\"Changed\",\"findings\":\"not-an-array\"}",
                 "{\"changes\":\"Changed\",\"findings\":[1]}"
             })
    {
        var invalidReportHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(ChatResponse(invalidReport)));
        await ExpectInvalidDataAsync(
            () => AiCodeReview.ReviewAsync(settings, patch, "English", default, invalidReportHandler),
            "a report with invalid changes or findings");
    }

    var sensitiveBody = JsonSerializer.Serialize(new
    {
        error = apiKey,
        diff = patch,
        detail = "response-body-must-not-leak"
    });
    var failureHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(
        sensitiveBody, HttpStatusCode.InternalServerError)));
    var failureError = await ExpectInvalidDataAsync(
        () => AiCodeReview.ReviewAsync(settings, patch, "English", default, failureHandler),
        "a non-success response");
    Require(!failureError.ToString().Contains(apiKey, StringComparison.Ordinal)
        && !failureError.ToString().Contains(patch, StringComparison.Ordinal)
        && !failureError.ToString().Contains("response-body-must-not-leak", StringComparison.Ordinal),
        "A non-success response error exposed the API key, diff, or response body.");
    Console.WriteLine("PASS: AI request limits, Authorization-only key, strict parsing, and safe errors are enforced");
}

static async Task TestProtocols(string patch, string apiKey)
{
    var cases = new[]
    {
        (AiReviewProtocol.OpenAiResponses, "https://api.example.invalid/v1", "https://api.example.invalid/v1/responses",
            "{\"output_text\":" + JsonSerializer.Serialize(ReportJson("Responses")) + "}", "Authorization", "Bearer"),
        (AiReviewProtocol.AnthropicMessages, "https://api.example.invalid", "https://api.example.invalid/v1/messages",
            "{\"content\":[{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(ReportJson("Anthropic")) + "}],\"stop_reason\":\"end_turn\"}", "x-api-key", apiKey),
        (AiReviewProtocol.GeminiGenerateContent, "https://generativelanguage.example.invalid", "https://generativelanguage.example.invalid/v1beta/models/gemini-test:generateContent",
            "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":" + JsonSerializer.Serialize(ReportJson("Gemini")) + "}]},\"finishReason\":\"STOP\"}]}", "x-goog-api-key", apiKey)
    };
    foreach (var (protocol, endpoint, expectedAddress, responseJson, authHeader, _) in cases)
    {
        var profile = new AiReviewProfile("test", "Test", protocol, endpoint, apiKey,
            [new("gemini-test", MaxOutputTokens: 2000, ReasoningEffort: "high")], "gemini-test");
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(responseJson)));
        using var client = AiCodeReview.CreateClient(handler);
        var report = await AiCodeReview.ReviewAsync(profile, patch, "English", default, client);
        Require(report.Changes == protocol switch
        {
            AiReviewProtocol.OpenAiResponses => "Responses",
            AiReviewProtocol.AnthropicMessages => "Anthropic",
            _ => "Gemini"
        }, $"{protocol} response was not parsed.");
        Require(handler.Address?.AbsoluteUri == expectedAddress, $"{protocol} generated the wrong request URL.");
        Require(handler.Headers.TryGetValue(authHeader, out var sentKey)
            && sentKey == (authHeader == "Authorization" ? $"Bearer {apiKey}" : apiKey),
            $"{protocol} did not use the expected authentication header.");
        Require(handler.Body is not null && !handler.Body.Contains(apiKey, StringComparison.Ordinal),
            $"{protocol} included the API key in the request body.");
        if (protocol == AiReviewProtocol.GeminiGenerateContent)
            Require(handler.Address?.AbsolutePath.Contains("/models/gemini-test:generateContent", StringComparison.Ordinal) == true,
                "Gemini omitted the configured model ID from its request path.");
        else
        {
            using var request = JsonDocument.Parse(handler.Body!);
            Require(request.RootElement.GetProperty("model").GetString() == "gemini-test",
                $"{protocol} omitted the configured model ID.");
        }
    }
}

static async Task TestCancellation(AiReviewSettings settings)
{
    using var cancellation = new CancellationTokenSource();
    var handler = new StubHttpMessageHandler(async (_, token) =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return ChatResponse(ReportJson("unused"));
    });
    var review = AiCodeReview.ReviewAsync(settings, "diff", "English", cancellation.Token, handler);
    await Task.Delay(50);
    await cancellation.CancelAsync();
    await ExpectCancellationAsync(review.WaitAsync(TimeSpan.FromSeconds(5)));

    var timeoutHandler = new StubHttpMessageHandler(async (_, token) =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return ChatResponse(ReportJson("unused"));
    });
    using var timeoutClient = new HttpClient(timeoutHandler) { Timeout = TimeSpan.FromMilliseconds(100) };
    var timeoutError = await ExpectExceptionAsync<AiReviewTimeoutException>(
        () => AiCodeReview.ReviewAsync(settings, "diff", "English", default, timeoutClient),
        "a client timeout");
    Require(timeoutError.Message.Contains("超时", StringComparison.Ordinal),
        "A request timeout was not reported as a timeout.");
    Console.WriteLine("PASS: cancellation propagates and request timeouts produce a distinct safe error");
}

static Task<InvalidDataException> ExpectInvalidDataAsync(Func<Task> action, string description) =>
    ExpectExceptionAsync<InvalidDataException>(action, description);

static async Task<TException> ExpectExceptionAsync<TException>(Func<Task> action, string description)
    where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException error)
    {
        return error;
    }
    throw new InvalidOperationException($"Expected {typeof(TException).Name} for {description}.");
}

static async Task ExpectCancellationAsync(Task task)
{
    try
    {
        await task;
    }
    catch (OperationCanceledException)
    {
        return;
    }
    throw new InvalidOperationException("Expected cancellation to propagate.");
}

static string ReportJson(string changes, params string[] findings) =>
    JsonSerializer.Serialize(new { changes, findings });

static HttpResponseMessage ChatResponse(string content, string finishReason = "stop") =>
    JsonResponse(JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new { message = new { content }, finish_reason = finishReason }
        }
    }));

static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
    new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

static void RequireDamaged(DesktopSession session, string path, byte[] contents, string apiKey, string description)
{
    File.WriteAllBytes(path, contents);
    var original = File.ReadAllBytes(path);
    try
    {
        session.ReadAiReviewSettings();
        throw new InvalidOperationException($"{description} did not throw InvalidDataException.");
    }
    catch (InvalidDataException error)
    {
        Require(error.Message.Contains("配置损坏或无法解密", StringComparison.Ordinal)
            && error.Message.Contains("重新配置", StringComparison.Ordinal),
            $"{description} did not report an actionable damaged-configuration error.");
        Require(!error.ToString().Contains(apiKey, StringComparison.Ordinal),
            $"{description} exposed the API key in an exception.");
    }
    Require(original.AsSpan().SequenceEqual(File.ReadAllBytes(path)),
        $"{description} changed the saved configuration bytes.");
}
static bool Contains(byte[] haystack, byte[] needle) =>
    haystack.AsSpan().IndexOf(needle) >= 0;

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    internal int Calls { get; private set; }
    internal string? Body { get; private set; }
    internal AuthenticationHeaderValue? Authorization { get; private set; }
    internal Uri? Address { get; private set; }
    internal Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Address = request.RequestUri;
        Authorization = request.Headers.Authorization;
        foreach (var header in request.Headers)
            Headers[header.Key] = string.Join(",", header.Value);
        Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return await respond(request, cancellationToken);
    }
}
