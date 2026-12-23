using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private FileComparison? _decodedComparison;
    private bool _pureRename;
    private HistoryFileVersion? _renameVersion;

    private void ViewRenamedFile(object sender, RoutedEventArgs e)
    {
        if (_renameVersion is not { } version || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        var encoding = CurrentDiffEncoding;
        ShowFileDetails(version.Path, "文件内容",
            (mode, token) => VcsHistoryFiles.HistoryFileDetailsAsync(repository, version, mode, encoding, token));
    }

    private async void LoadFile(bool keepPreview = false, bool moved = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || _previewFile is not { } file)
        {
            _read.Cancel();
            SetDiffFocus(false);
            ResetDiff("没有可显示的文件差异。");
            return;
        }
        var commit = file.SourceCommit ?? _fileHistoryCommit ?? (HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null);
        var parent = commit is null || file.SourceCommit is not null ? null : ComparisonParent.SelectedItem as ParentChoice;
        var pair = ActiveComparison;
        var options = CurrentDiffOptions;
        var encoding = CurrentDiffEncoding;
        var comparison = pair?.Label ?? (parent is not null ? $"{parent.Label} → {commit!.Abbreviation}"
            : commit?.Abbreviation ?? file.Group);
        _rememberedFile = file;
        if (VcsImages.CanPreviewImage(file))
        {
            await LoadImagePreviewAsync(repository, file, commit, parent?.Id, pair, comparison, keepPreview, moved);
            return;
        }
        var canCompare = VcsFileComparison.CanCompareFileContents(file);
        var format = canCompare ? VcsFileComparison.KnownFileComparisonFormat(file.Path) : null;
        var versions = canCompare && file.Area == ChangeArea.History
            ? HistoryFileVersions(repository, file, commit, parent?.Id, pair) : default;
        keepPreview = keepPreview && (_previewPatch is not null || _fileComparison is not null)
            && _diffFileLabel == file.Label && (moved || comparison == _diffComparison);
        if (keepPreview)
        {
            _refreshingPreview = true;
            UpdateHunkButton();
        }
        else
        {
            FilesList(file).ScrollIntoView(file);
            ResetDiff(UiText.Get("正在读取差异…"));
            SetDiffTitle(file);
        }
        var existingPatch = keepPreview && encoding == _displayedDiffEncoding && comparison == _diffComparison ? _previewPatch : null;
        var previousComparison = _fileComparison ?? (existingPatch is not null && options == _loadedDiffOptions
            ? _decodedComparison : null);
        await _read.RunAsync<(VcsPatch? Patch, DecodedDiff? Preview, FileComparison? Files)>(async token =>
        {
            if (format is { } known && known != FileComparisonFormat.Binary)
                return (null, null, await CompareContents(known, token));
            VcsPatch patch;
            try
            {
                patch = pair is null
                    ? await PatchPreview.PatchAsync(repository, file, commit, token, parent?.Id, options).ConfigureAwait(false)
                    : await PatchPreview.ComparePatchAsync(repository, pair, file, token, options).ConfigureAwait(false);
            }
            catch (PreviewLimitException) when (canCompare)
            {
                var fallback = await CompareContents(FileComparisonFormat.DetectText, token);
                return (fallback.TextPreview, fallback.TextPreview is { } text
                    ? await DecodeDiffAsync(repository, text, encoding, token) : null, fallback);
            }
            FileComparison? decoded = null;
            if (canCompare && (patch.IsBinary || patch.Content.Contains('\0')))
            {
                var detected = await CompareContents(FileComparisonFormat.DetectText, token);
                if (detected.TextPreview is not { } preview)
                    return (null, null, detected);
                decoded = detected;
                patch = preview;
            }
            return (patch, patch == existingPatch ? null : await DecodeDiffAsync(repository, patch, encoding, token), decoded);
        }, result =>
        {
            _refreshingPreview = false;
            _loadedDiffOptions = options;
            DiffStatus.ToolTip = null;
            if (result.Files is { TextPreview: null } files)
            {
                if (_previewPatch is not null)
                {
                    ResetDiff("");
                    SetDiffTitle(file);
                }
                _diffComparison = comparison;
                ShowFileComparison(files, comparison);
                return;
            }
            _decodedComparison = result.Files;
            if (_fileComparison is not null)
                ClearFileComparison();
            if (result.Preview is null)
            {
                UpdateDiffTools();
                UpdateHunkButton();
                return;
            }
            _previewPatch = result.Patch;
            _pureRename = repository.Kind == RepositoryKind.Git && file.OldPath is not null
                && result.Patch is { IsPureRename: true };
            _renameVersion = _pureRename ? versions.After : null;
            if (_pureRename)
            {
                RenameFrom.Text = file.OldPath;
                RenameTo.Text = file.Path;
                RenameContent.Visibility = _renameVersion is null ? Visibility.Collapsed : Visibility.Visible;
            }
            if (file.OldPath is not null)
                SetDiffTitle(file);
            _diffComparison = comparison;
            EncodingChoice.IsEnabled = result.Patch is { IsRaw: true, Content.Length: > 0 } or { IsTextPreview: true };
            RenderPatch(result.Preview, encoding, keepPosition: keepPreview);
        }, message =>
        {
            if (keepPreview && !moved)
            {
                // Keep the readable comparison, but prevent applying it until a fresh read succeeds.
                DiffStatus.ToolTip = message;
            }
            else if (moved)
                ResetDiff(message);
            else
            {
                _refreshingPreview = false;
                _previewPatch = null;
                EncodingChoice.IsEnabled = false;
                DiffStatus.Text = message;
            }
            UpdateHunkButton();
        }, defer: !keepPreview && IsRapidSelection(ref _lastFileRead));

        async Task<FileComparison> CompareContents(FileComparisonFormat kind, CancellationToken token) =>
            await VcsFileComparison.ReadFileComparisonAsync(repository, file, versions, pair?.ToWorkingTree == true,
                kind, previousComparison, token, encoding, options).ConfigureAwait(false);
    }

    private async void ChangePatchEncoding(object sender, SelectionChangedEventArgs e)
    {
        var encoding = CurrentDiffEncoding;
        try
        {
            _preferences?.RememberDiffEncoding(encoding);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存设置。{0}", error.Message);
        }
        if (_previewPatch is not { } patch || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        if (_refreshingPreview || patch.IsTextPreview)
        {
            LoadFile(keepPreview: true);
            return;
        }
        _refreshingPreview = true;
        UpdateHunkButton();
        await _read.RunAsync(token => DecodeDiffAsync(repository, patch, encoding, token), preview =>
        {
            _refreshingPreview = false;
            RenderPatch(preview, encoding);
        }, message =>
        {
            DiffStatus.ToolTip = message;
            UpdateHunkButton();
        });
    }

    private sealed record DecodedDiff(string Text, DiffLine[] Paired, DiffLine[] Inline, bool HasDecodingErrors);

    private static async Task<DecodedDiff> DecodeDiffAsync(VcsRepository repository, VcsPatch patch, DiffEncoding encoding,
        CancellationToken token)
    {
        var text = PatchPreview.DisplayPatch(patch, encoding, repository.Kind, out var errors);
        var paired = DiffLine.Parse(text, token);
        await VcsHunkTitles.CompleteHunkTitlesAsync(repository, patch, paired, encoding, token).ConfigureAwait(false);
        return new(text, paired, DiffLine.ToInline(paired, token), errors);
    }

    private void RenderPatch(DecodedDiff preview, DiffEncoding encoding, bool keepPosition = false)
    {
        var decoded = preview.Text;
        _patchDecodingErrors = preview.HasDecodingErrors;
        _displayedDiffEncoding = encoding;
        if (keepPosition && string.Equals(decoded, _decodedDiffText, StringComparison.Ordinal))
        {
            UpdateDiffStatus();
            UpdateHunkButton();
            return;
        }

        var scrollViewer = keepPosition ? SideBySide.Template?.FindName("DG_ScrollViewer", SideBySide) as ScrollViewer : null;
        var diffOffset = scrollViewer?.VerticalOffset ?? 0;
        var diffHorizontalOffset = scrollViewer?.HorizontalOffset ?? 0;
        var rawOffset = keepPosition ? RawDiff.VerticalOffset : 0;
        var rawHorizontalOffset = keepPosition ? RawDiff.HorizontalOffset : 0;
        _pairedDiff = preview.Paired;
        _inlineDiff = preview.Inline;
        var added = 0;
        var removed = 0;
        foreach (var line in preview.Paired)
        {
            if (line.Added) added++;
            if (line.Removed) removed++;
        }
        DiffAdded.Text = $"+{added}";
        DiffRemoved.Text = $"−{removed}";
        DiffCounts.Visibility = added + removed > 0 ? Visibility.Visible : Visibility.Collapsed;
        _hasDiff = !string.IsNullOrWhiteSpace(decoded);
        UpdateDiffStatus();
        _decodedDiffText = decoded;
        UpdateDiffLayout(keepPosition: keepPosition);
        if (keepPosition)
        {
            scrollViewer?.ScrollToVerticalOffset(diffOffset);
            scrollViewer?.ScrollToHorizontalOffset(diffHorizontalOffset);
            RawDiff.ScrollToVerticalOffset(rawOffset);
            RawDiff.ScrollToHorizontalOffset(rawHorizontalOffset);
        }
        else
            RawDiff.ScrollToHome();
    }

    private void UpdateDiffStatus() =>
        DiffStatus.Text = !_hasDiff ? UiText.Get("此文件没有可显示的文本差异。")
            : _previewPatch is { EncodingFallback: true } ? UiText.Format("{0} · 所选编码无法解码，已自动识别", _diffComparison)
            : _previewPatch is { IsTextPreview: true } ? UiText.Format("{0} · 解码文本预览", _diffComparison)
            : _pureRename ? _diffComparison
            : _patchDecodingErrors ? UiText.Format("{0} · 部分文字无法解码，可切换编码", _diffComparison)
            : _pairedDiff.Length > 0 ? _diffComparison : UiText.Format("{0} · 统一差异", _diffComparison);

    private string? _diffFileLabel;

    private void SetDiffTitle(VcsChange? file)
    {
        _diffFileLabel = file?.Label;
        DiffTitle.Text = file?.DisplayName ?? UiText.Get("文件差异");
        DiffTitle.ToolTip = _diffFileLabel;
        var path = file?.Path.TrimEnd('/') ?? "";
        var slash = path.LastIndexOf('/');
        DiffDirectory.Text = _pureRename ? "" : file?.OldPath is not null ? file.Label : slash > 0 ? path[..slash] : "";
    }

    private void ResetDiff(string message)
    {
        _hasDiff = false;
        _decodedComparison = null;
        _pureRename = false;
        _renameVersion = null;
        ClearFileComparison();
        ClearImagePreview();
        _refreshingPreview = false;
        _previewPatch = null;
        EncodingChoice.IsEnabled = false;
        SetDiffTitle(null);
        DiffCounts.Visibility = Visibility.Collapsed;
        DiffStatus.SetText(() => UiText.Get(message));
        DiffStatus.ToolTip = null;
        _pairedDiff = [];
        _inlineDiff = [];
        _decodedDiffText = "";
        RawDiff.Clear();
        UpdateDiffLayout();
    }
}
