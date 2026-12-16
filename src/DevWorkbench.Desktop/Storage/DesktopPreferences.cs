using System.IO;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class DesktopPreferences(HostProfile profile)
{
    private string SelectionPath { get; } = Path.Combine(profile.DataRoot, "desktop-workspace-id.txt");
    private string WindowLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-window-layout.json");
    private string UpdateChannelPath { get; } = Path.Combine(profile.DataRoot, "desktop-update-channel.txt");
    private string ThemePath { get; } = Path.Combine(profile.DataRoot, "desktop-theme.txt");
    private string LanguagePath { get; } = Path.Combine(profile.DataRoot, "desktop-language.txt");
    private static readonly JsonSerializerOptions LayoutJson = new() { RespectRequiredConstructorParameters = true };

    internal WindowLayout? ReadWindowLayout()
    {
        try
        {
            return JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(WindowLayoutPath), LayoutJson);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void RememberWindowLayout(WindowLayout layout) =>
        PreferenceFile.Write(WindowLayoutPath, JsonSerializer.Serialize(layout, LayoutJson));

    internal UpdateChannel ReadUpdateChannel() =>
        PreferenceFile.Read(UpdateChannelPath) == nameof(UpdateChannel.Preview) ? UpdateChannel.Preview : UpdateChannel.Release;

    internal void RememberUpdateChannel(UpdateChannel channel) =>
        PreferenceFile.Write(UpdateChannelPath, channel.ToString());

    internal DesktopTheme ReadTheme() =>
        PreferenceFile.Read(ThemePath) == nameof(DesktopTheme.Light) ? DesktopTheme.Light : DesktopTheme.Dark;

    internal void RememberTheme(DesktopTheme theme) => PreferenceFile.Write(ThemePath, theme.ToString());

    internal string ReadLanguage() => PreferenceFile.Read(LanguagePath) == UiText.English ? UiText.English : UiText.Chinese;

    internal void RememberLanguage(string language) => PreferenceFile.Write(LanguagePath, language);

    internal Guid? ReadSelection()
    {
        try
        {
            return Guid.TryParse(File.ReadAllText(SelectionPath), out var id) ? id : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void RememberSelection(Guid id)
        => PreferenceFile.Write(SelectionPath, id.ToString("D"));
}
