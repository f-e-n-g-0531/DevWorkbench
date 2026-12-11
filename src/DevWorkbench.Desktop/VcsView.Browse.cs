using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private string _historySearch = "";
    private bool _searchAuthor;
    private DiffLine[] _hunkHeaders = [];
    private int _hunkPosition;
    private readonly DispatcherTimer _fileFilterTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };

    private void SearchHistory(object sender, RoutedEventArgs e) => StartHistorySearch(HistorySearchBox.Text.Trim());

    private void ClearHistorySearch(object sender, RoutedEventArgs e)
    {
        HistorySearchBox.Clear();
        StartHistorySearch("");
    }

    private void StartHistorySearch(string query)
    {
        if (_writing || RepositoryTabs.SelectedItem is not VcsRepository repository || HistoryView.IsChecked != true)
            return;
        _historySearch = query;
        _searchAuthor = HistorySearchMode.SelectedIndex == 1;
        _historyCount = HistoryPageSize;
        ClearSearchButton.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _rememberedFile = null;
        ClearLists();
        LoadHistory(repository);
    }

    private void ResetHistorySearch()
    {
        _historySearch = "";
        _searchAuthor = false;
        HistorySearchBox.Clear();
        HistorySearchMode.SelectedIndex = 0;
        ClearSearchButton.Visibility = Visibility.Collapsed;
    }

    private void ChangeFileFilter(object sender, TextChangedEventArgs e)
    {
        _fileFilterTimer.Stop();
        if (_visibleScopeFiles.Length == 0)
            return;
        _fileFilterTimer.Start();
    }

    private void ApplyPendingFileFilter(object? sender, EventArgs e)
    {
        _fileFilterTimer.Stop();
        ShowFiles(_visibleScopeFiles, preserveSelection: true);
        UpdateWriteControls();
    }

    private void PrepareHunkNavigation(DiffLine[] lines)
    {
        _hunkHeaders = lines.Where(line => line.Header).ToArray();
        _hunkPosition = 0;
    }

    private void UpdateHunkNavigation()
    {
        if (HunkNavigation is null || SideBySide is null)
            return;
        HunkNavigation.Visibility = SideBySide.Visibility == Visibility.Visible && _hunkHeaders.Length > 1
            ? Visibility.Visible : Visibility.Collapsed;
        HunkPosition.Text = _hunkHeaders.Length == 0 ? "" : $"{_hunkPosition + 1} / {_hunkHeaders.Length}";
        PreviousHunk.IsEnabled = _hunkPosition > 0;
        NextHunk.IsEnabled = _hunkPosition < _hunkHeaders.Length - 1;
    }

    private void JumpDiffHunk(object sender, RoutedEventArgs e) => JumpHunk(ReferenceEquals(sender, PreviousHunk) ? -1 : 1);

    private void JumpHunk(int delta)
    {
        if (_hunkHeaders.Length == 0 || SideBySide.Visibility != Visibility.Visible)
            return;
        _hunkPosition = Math.Clamp(_hunkPosition + delta, 0, _hunkHeaders.Length - 1);
        var header = _hunkHeaders[_hunkPosition];
        SideBySide.SelectedItem = header;
        SideBySide.ScrollIntoView(header);
        UpdateHunkNavigation();
    }

    private void HandleVcsKey(object sender, KeyEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository)
            return;
        if (e.Key == Key.Escape && _diffFocused && DiffLayout.IsDropDownOpen == false)
        {
            SetDiffFocus(false);
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var input = HistoryView.IsChecked == true ? HistorySearchBox : FileFilter;
            if (!input.IsVisible)
                return;
            input.Focus();
            input.SelectAll();
        }
        else if (e.Key == Key.Enter && HistorySearchBox.IsKeyboardFocusWithin)
        {
            StartHistorySearch(HistorySearchBox.Text.Trim());
        }
        else if (e.Key == Key.F7 && SideBySide.Visibility == Visibility.Visible && _hunkHeaders.Length > 1)
        {
            JumpHunk(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }
}
