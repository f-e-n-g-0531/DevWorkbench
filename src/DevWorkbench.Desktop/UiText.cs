using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Data;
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
    private static readonly LanguageSource Source = new();

    internal static void SetLanguage(string language)
    {
        if (language == Language)
            return;
        if (language == English && _translations is null)
        {
            using var stream = typeof(UiText).Assembly.GetManifestResourceStream("DevWorkbench.English.json")!;
            _translations = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        }
        Language = language;
        Culture = CultureInfo.GetCultureInfo(language);
        Source.NotifyChanged();
    }

    internal static string Get(string text) =>
        Language == English && _translations?.TryGetValue(text, out var translation) == true ? translation : text;

    internal static string Format(string text, params object?[] args) =>
        string.Format(Culture, Get(text), args);

    internal static void SetText(this TextBlock block, Func<string> translate) =>
        block.SetBinding(TextBlock.TextProperty, Bind(translate));

    internal static Binding Bind(Func<string> translate) => new(nameof(LanguageSource.Current))
    {
        Source = Source,
        Mode = BindingMode.OneWay,
        Converter = new TranslationConverter(translate)
    };

    private sealed class LanguageSource : INotifyPropertyChanged
    {
        public string Current => Language;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void NotifyChanged() => PropertyChanged?.Invoke(this, new(nameof(Current)));
    }

    private sealed class TranslationConverter(Func<string> translate) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => translate();
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class TextExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiText.Bind(() => UiText.Get(source)).ProvideValue(serviceProvider);
}
