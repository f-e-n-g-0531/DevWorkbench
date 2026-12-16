using System.IO;
using System.Text.Json.Serialization;

namespace DevWorkbench.Desktop;

internal enum AiReviewProtocol
{
    OpenAiChatCompletions,
    OpenAiResponses,
    AnthropicMessages,
    GeminiGenerateContent
}

internal sealed record AiReviewModel(string Id, string DisplayName = "", int? ContextTokens = null,
    int? MaxOutputTokens = null, string ReasoningEffort = "", bool SupportsImages = false)
{
    [JsonIgnore]
    internal string Label => string.IsNullOrWhiteSpace(DisplayName) ? Id : $"{DisplayName} ({Id})";
}

internal sealed record AiReviewProfile(string Id, string Name, AiReviewProtocol Protocol, string Endpoint,
    string ApiKey, AiReviewModel[] Models, string DefaultModelId)
{
    [JsonIgnore]
    internal Uri? BaseAddress => AiReviewSettings.ValidateAddress(Endpoint);

    [JsonIgnore]
    internal AiReviewModel[] ModelCatalog => Models ?? [];

    [JsonIgnore]
    internal AiReviewModel? DefaultModel => ModelCatalog.FirstOrDefault(model => model.Id == DefaultModelId);

    [JsonIgnore]
    internal bool IsConfigured => BaseAddress is not null && DefaultModel is not null
        && ApiKey is not null && ApiKey.All(character => character is >= (char)33 and <= (char)126);

    [JsonIgnore]
    internal Uri? RequestAddress
    {
        get
        {
            if (BaseAddress is not { } address || DefaultModel is not { } model)
                return null;
            var path = address.AbsolutePath.TrimEnd('/');
            var route = Protocol switch
            {
                AiReviewProtocol.OpenAiChatCompletions => path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? "" : "/chat/completions",
                AiReviewProtocol.OpenAiResponses => path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
                    ? "" : "/responses",
                AiReviewProtocol.AnthropicMessages => path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                    ? "" : path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/messages" : "/v1/messages",
                AiReviewProtocol.GeminiGenerateContent => $"/v1beta/models/{Uri.EscapeDataString(model.Id)}:generateContent",
                _ => throw new InvalidDataException(UiText.Get("不支持此 AI 接口协议。"))
            };
            var builder = new UriBuilder(address) { Path = path + route, Query = "", Fragment = "" };
            return builder.Uri;
        }
    }
}

internal sealed record AiReviewSettings(string Endpoint = "", string Model = "", string ApiKey = "",
    AiReviewProfile[]? Profiles = null, string ActiveProfileId = "")
{
    [JsonIgnore]
    internal AiReviewProfile[] EffectiveProfiles => Profiles is { Length: > 0 } ? Profiles :
        !string.IsNullOrEmpty(Endpoint) || !string.IsNullOrEmpty(Model) || !string.IsNullOrEmpty(ApiKey)
            ? [new("legacy-openai", "默认服务", AiReviewProtocol.OpenAiChatCompletions, Endpoint ?? "", ApiKey ?? "",
                string.IsNullOrWhiteSpace(Model) ? [] : [new(Model)], Model ?? "")] : [];

    [JsonIgnore]
    internal AiReviewProfile? ActiveProfile => EffectiveProfiles.FirstOrDefault(profile => profile.Id == ActiveProfileId)
        ?? EffectiveProfiles.FirstOrDefault();

    [JsonIgnore]
    internal bool IsConfigured => ActiveProfile?.IsConfigured == true;

    [JsonIgnore]
    internal Uri? Address => ValidateAddress(ActiveProfile?.Endpoint ?? Endpoint);

    internal AiReviewSettings WithProfiles(IEnumerable<AiReviewProfile> profiles, string activeProfileId) =>
        new(Profiles: profiles.ToArray(), ActiveProfileId: activeProfileId);

    internal static Uri? ValidateAddress(string? endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Query.Length == 0
        && endpoint.IndexOfAny(['?', '#']) < 0
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            ? uri : null;
}
