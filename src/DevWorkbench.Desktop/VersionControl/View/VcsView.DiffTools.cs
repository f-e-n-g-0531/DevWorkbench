using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal readonly record struct DiffOptions(int Context, bool IgnoreWhitespace)
{
    internal static DiffOptions Default => new(3, false);
    internal string SvnExtensions => FormattableString.Invariant($"--extensions=-p -U {Context}{(IgnoreWhitespace ? " -w" : "")}");
}

public partial class VcsView
{
    private sealed record TextDisplay(TextWrapping Wrapping, bool ShowWhitespace, bool Split,
        System.Windows.Controls.Primitives.ScrollBar? HorizontalScroll);
    private const int FullDiffContext = 1_000_000;
    private int _diffContext = DiffOptions.Default.Context;
    private DiffOptions _loadedDiffOptions = DiffOptions.Default;

    internal void RestoreDiffTools(DiffToolPreferences preferences)
    {
        _diffContext = Math.Clamp(preferences.Context, 0, 100);
        IgnoreWhitespaceButton.IsChecked = preferences.IgnoreWhitespace;
        WhitespaceCharactersButton.IsChecked = preferences.ShowWhitespace;
        WrapDiffButton.IsChecked = preferences.Wrap;
        FullContextButton.IsChecked = preferences.FullContext;
        UpdateDiffTextDisplay();
        SetDiffFocus(preferences.Focus);
    }

    private bool IsDiffWrapped => WrapDiffButton?.IsChecked == true;
    private DiffOptions CurrentDiffOptions => new(
        FullContextButton?.IsChecked == true ? FullDiffContext : _diffContext,
        IgnoreWhitespaceButton?.IsChecked == true);

    private void ReloadDiffOptions(object sender, RoutedEventArgs e)
    {
        RememberDiffTools();
        UpdateDiffTools();
        LoadFile(keepPreview: true);
    }

    private void ChangeDiffContext(object sender, RoutedEventArgs e)
    {
        _diffContext = Math.Clamp(_diffContext + (ReferenceEquals(sender, LessContextButton) ? -1 : 1), 0, 100);
        ReloadDiffOptions(sender, e);
    }

    private void ChangeDiffWrapping(object sender, RoutedEventArgs e)
    {
        RememberDiffTools();
        UpdateDiffTextDisplay();
        UpdateDiffColumnWidths();
    }

    private void RememberDiffTools()
    {
        if (_preferences is not { } preferences)
            return;
        try
        {
            preferences.RememberDiffTools(new(_diffContext, IgnoreWhitespaceButton.IsChecked == true,
                WhitespaceCharactersButton.IsChecked == true, WrapDiffButton.IsChecked == true,
                FullContextButton.IsChecked == true, _diffFocused));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存差异设置。{0}", error.Message);
        }
    }

    private void UpdateDiffTextDisplay()
    {
        RawDiff.TextWrapping = IsDiffWrapped ? TextWrapping.Wrap : TextWrapping.NoWrap;
        var split = OldDiffColumn.Visibility == Visibility.Visible;
        SideBySide.Tag = new TextDisplay(RawDiff.TextWrapping, WhitespaceCharactersButton?.IsChecked == true, split,
            split ? SplitDiffHorizontalScroll : null);
        SideBySide.RowHeight = IsDiffWrapped ? double.NaN : 23;
        ScrollViewer.SetHorizontalScrollBarVisibility(SideBySide, IsDiffWrapped || split ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
    }

    private void UpdateDiffTools()
    {
        if (DiffTools is null || SideBySide is null)
            return;
        DiffTools.Visibility = _previewPatch is not null && !_pureRename ? Visibility.Visible : Visibility.Collapsed;
        var hasPatch = (_previewPatch is { IsRaw: true } or { IsTextPreview: true }) && _previewFile?.Area != ChangeArea.Untracked;
        var adjustContext = hasPatch && FullContextButton.IsChecked != true;
        IgnoreWhitespaceButton.IsEnabled = FullContextButton.IsEnabled = hasPatch;
        LessContextButton.IsEnabled = adjustContext && _diffContext > 0;
        MoreContextButton.IsEnabled = adjustContext && _diffContext < 100;
        WhitespaceCharactersButton.IsEnabled = SideBySide.Visibility == Visibility.Visible;
        var context = UiText.Format("上下文行数：{0}", _diffContext);
        LessContextButton.ToolTip = UiText.Get("减少上下文") + " · " + context;
        MoreContextButton.ToolTip = UiText.Get("增加上下文") + " · " + context;
    }
}
