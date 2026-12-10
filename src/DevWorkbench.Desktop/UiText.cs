using System.Globalization;
using System.Text.Json;
using System.Windows.Markup;

namespace DevWorkbench.Desktop;

internal enum DesktopTheme { Dark, Light }

internal static class UiText
{
    internal const string Chinese = "zh-CN";
    internal const string English = "en-US";
    private static Dictionary<string, string>? _translations;
    internal static string Language { get; private set; } = Chinese;
    private static CultureInfo Culture { get; set; } = CultureInfo.GetCultureInfo(Chinese);

    internal static void SetLanguage(string language)
    {
        if (language == English && _translations is null)
        {
            using var stream = typeof(UiText).Assembly.GetManifestResourceStream("DevWorkbench.English.json")!;
            _translations = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        }
        Language = language;
        Culture = CultureInfo.GetCultureInfo(language);
    }

    internal static string Get(string text) =>
        Language == English && _translations?.TryGetValue(text, out var translation) == true ? translation : text;

    internal static string Format(string text, params object?[] args) =>
        string.Format(Culture, Get(text), args);
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class TextExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.Get(source);
}
