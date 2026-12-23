using System.IO;
using System.Text;
using System.Text.Json;

namespace DevWorkbench.Desktop;

internal static class AiProtocolResponse
{
    internal static T Parse<T>(byte[] bytes, AiReviewProtocol protocol, Func<string, T> parse)
    {
        try
        {
            using var response = JsonDocument.Parse(bytes);
            var text = ReadProtocolText(response.RootElement, protocol);
            return string.IsNullOrWhiteSpace(text) ? throw InvalidResponse() : parse(ExtractJson(text));
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static string? ReadProtocolText(JsonElement root, AiReviewProtocol protocol)
    {
        if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        switch (protocol)
        {
            case AiReviewProtocol.OpenAiChatCompletions:
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0 && choices[0].ValueKind == JsonValueKind.Object)
                {
                    var choice = choices[0];
                    if (IsTruncated(choice, "finish_reason", "length"))
                        throw TruncatedResponse();
                    return choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                        && message.TryGetProperty("content", out var content) ? ReadMessageContent(content) : null;
                }
                return null;
            case AiReviewProtocol.OpenAiResponses:
                if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                    && status.GetString() == "incomplete")
                    throw TruncatedResponse();
                if (root.TryGetProperty("output_text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
                    return outputText.GetString();
                return root.TryGetProperty("output", out var output) ? ReadTextParts(output, "content", "text") : null;
            case AiReviewProtocol.AnthropicMessages:
                if (IsTruncated(root, "stop_reason", "max_tokens"))
                    throw TruncatedResponse();
                return root.TryGetProperty("content", out var blocks) ? ReadTypedTextParts(blocks, "text") : null;
            case AiReviewProtocol.GeminiGenerateContent:
                if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array
                    && candidates.GetArrayLength() > 0 && candidates[0].ValueKind == JsonValueKind.Object
                    && IsTruncated(candidates[0], "finishReason", "MAX_TOKENS"))
                    throw TruncatedResponse();
                if (!root.TryGetProperty("candidates", out var geminiCandidates)
                    || geminiCandidates.ValueKind != JsonValueKind.Array)
                    return null;
                var geminiText = new StringBuilder();
                foreach (var candidate in geminiCandidates.EnumerateArray())
                    if (candidate.ValueKind == JsonValueKind.Object
                        && candidate.TryGetProperty("content", out var candidateContent)
                        && candidateContent.ValueKind == JsonValueKind.Object
                        && candidateContent.TryGetProperty("parts", out var parts))
                        AppendTextParts(geminiText, parts, "text");
                return geminiText.Length == 0 ? null : geminiText.ToString();
            default:
                throw new InvalidDataException(UiText.Get("不支持此 AI 接口协议。"));
        }
    }

    private static bool IsTruncated(JsonElement element, string property, string value) =>
        element.TryGetProperty(property, out var result) && result.ValueKind == JsonValueKind.String
        && string.Equals(result.GetString(), value, StringComparison.OrdinalIgnoreCase);

    private static string? ReadTextParts(JsonElement root, string containerProperty, string textProperty)
    {
        if (root.ValueKind != JsonValueKind.Array)
            return null;
        var text = new StringBuilder();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            var container = item;
            if (containerProperty.Length > 0 && (!item.TryGetProperty(containerProperty, out container)
                || container.ValueKind != JsonValueKind.Array))
                continue;
            if (container.ValueKind == JsonValueKind.Object)
            {
                if (container.TryGetProperty(textProperty, out var value) && value.ValueKind == JsonValueKind.String)
                    AppendText(text, value.GetString());
                continue;
            }
            if (container.ValueKind != JsonValueKind.Array)
                continue;
            AppendTextParts(text, container, textProperty);
        }
        return text.Length == 0 ? null : text.ToString();

    }

    private static void AppendTextParts(StringBuilder text, JsonElement parts, string textProperty)
    {
        if (parts.ValueKind != JsonValueKind.Array)
            return;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty(textProperty, out var value)
                || value.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(value.GetString()))
                continue;
            AppendText(text, value.GetString());
        }
    }

    private static void AppendText(StringBuilder text, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        if (text.Length > 0)
            text.AppendLine();
        text.Append(value);
    }

    private static string? ReadTypedTextParts(JsonElement blocks, string textProperty) =>
        ReadTextParts(blocks, "", textProperty);

    private static InvalidDataException TruncatedResponse() =>
        new(UiText.Get("AI 响应因长度限制被截断，请缩小审查范围后重试。"));

    private static string? ReadMessageContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString();
        if (content.ValueKind != JsonValueKind.Array)
            return null;

        var text = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object
                || !part.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String)
                return null;
            if (!string.Equals(type.GetString(), "text", StringComparison.Ordinal))
                continue;
            if (!part.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String)
                return null;
            var partText = value.GetString();
            if (string.IsNullOrEmpty(partText))
                continue;
            if (text.Length > 0)
                text.AppendLine();
            text.Append(partText);
        }
        return text.Length == 0 ? null : text.ToString();
    }

    private static string ExtractJson(string content)
    {
        var text = content.Trim();
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..].TrimStart();
        if (!text.StartsWith("```", StringComparison.Ordinal))
            return text;
        if (!text.EndsWith("```", StringComparison.Ordinal) || text.Length < 6)
            throw InvalidResponse();

        var firstLineBreak = text.IndexOfAny(['\r', '\n']);
        if (firstLineBreak < 0)
            throw InvalidResponse();
        var fenceLanguage = text[3..firstLineBreak].Trim();
        if (fenceLanguage.Length > 0 && !string.Equals(fenceLanguage, "json", StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();

        var start = firstLineBreak + 1;
        if (text[firstLineBreak] == '\r' && start < text.Length && text[start] == '\n')
            start++;
        var json = text[start..^3].Trim();
        return string.IsNullOrEmpty(json) ? throw InvalidResponse() : json;
    }

    internal static InvalidDataException InvalidResponse() =>
        new(UiText.Get("AI 未返回有效的审查报告。"));

    internal static AiReviewModel[] ParseModels(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var entries)
                && !document.RootElement.TryGetProperty("models", out entries))
                throw new InvalidDataException(UiText.Get("模型列表响应格式无效。"));
            if (entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException(UiText.Get("模型列表响应格式无效。"));
            var root = document.RootElement;
            if ((root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True)
                || !string.IsNullOrEmpty(StringProperty(root, "nextPageToken"))
                || !string.IsNullOrEmpty(StringProperty(root, "next_cursor")))
                throw new InvalidDataException(UiText.Get("服务返回了多页模型，请手动添加所需模型。"));
            return entries.EnumerateArray().Select(entry =>
            {
                if (entry.ValueKind != JsonValueKind.Object) throw AiProtocolResponse.InvalidResponse();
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
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }
}
