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
    private sealed record TextDisplay(TextWrapping Wrapping, bool ShowWhitespace);
    private const int FullDiffContext = 1_000_000;
    private int _diffContext = DiffOptions.Default.Context;
    private DiffOptions _loadedDiffOptions = DiffOptions.Default;

    private bool IsDiffWrapped => WrapDiffButton?.IsChecked == true;
    private DiffOptions CurrentDiffOptions => new(
        FullContextButton?.IsChecked == true ? FullDiffContext : _diffContext,
        IgnoreWhitespaceButton?.IsChecked == true);

    private void ReloadDiffOptions(object sender, RoutedEventArgs e)
    {
        UpdateDiffTools();
        LoadFile(keepPreview: true);
    }

    private void ChangeDiffContext(object sender, RoutedEventArgs e)
    {
        _diffContext = Math.Clamp(_diffContext + (ReferenceEquals(sender, LessContextButton) ? -1 : 1), 0, 100);
        ReloadDiffOptions(sender, e);
    }

    private void ToggleDiffColumns(object sender, RoutedEventArgs e) =>
        SetDiffLayout(SplitViewButton.IsChecked == true ? "Split" : "Unified");

    private void ChangeDiffWrapping(object sender, RoutedEventArgs e)
    {
        UpdateDiffTextDisplay();
        UpdateDiffColumnWidths();
    }

    private void UpdateDiffTextDisplay()
    {
        RawDiff.TextWrapping = IsDiffWrapped ? TextWrapping.Wrap : TextWrapping.NoWrap;
        SideBySide.Tag = new TextDisplay(RawDiff.TextWrapping, WhitespaceCharactersButton?.IsChecked == true);
        SideBySide.RowHeight = IsDiffWrapped ? double.NaN : 23;
        ScrollViewer.SetHorizontalScrollBarVisibility(SideBySide, IsDiffWrapped ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
    }

    private void UpdateDiffTools()
    {
        if (DiffTools is null || SideBySide is null)
            return;
        DiffTools.Visibility = _previewPatch is not null ? Visibility.Visible : Visibility.Collapsed;
        var hasPatch = _previewPatch is { IsRaw: true } && _previewFile?.Area != ChangeArea.Untracked;
        var adjustContext = hasPatch && FullContextButton.IsChecked != true;
        IgnoreWhitespaceButton.IsEnabled = FullContextButton.IsEnabled = hasPatch;
        LessContextButton.IsEnabled = adjustContext && _diffContext > 0;
        MoreContextButton.IsEnabled = adjustContext && _diffContext < 100;
        WhitespaceCharactersButton.IsEnabled = SideBySide.Visibility == Visibility.Visible;
        SplitViewButton.IsEnabled = _hasDiff && _pairedDiff.Length > 0;
        SplitViewButton.IsChecked = ReferenceEquals(DiffLayout.SelectedItem, SplitDiffLayout);
        var context = UiText.Format("上下文行数：{0}", _diffContext);
        LessContextButton.ToolTip = UiText.Get("减少上下文") + " · " + context;
        MoreContextButton.ToolTip = UiText.Get("增加上下文") + " · " + context;
    }
}
