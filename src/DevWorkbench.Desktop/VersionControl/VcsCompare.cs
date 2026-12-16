using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record RevisionPair(string From, string To, string? SvnFromUrl = null, string? SvnToUrl = null,
    bool EmptyBase = false, bool ToWorkingTree = false)
{
    internal string Label => SvnFromUrl is null
        ? $"{(EmptyBase ? UiText.Get("空树") : From[..10])} → {(ToWorkingTree ? UiText.Get("工作区变更") : To[..10])}"
        : $"{(EmptyBase ? UiText.Get("空目录") : $"r{From}")} → r{To}";
}

internal static partial class VcsReader
{
    internal static async Task<RevisionPair> ResolveComparisonAsync(VcsRepository repository, string from, string to,
        CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            var left = ResolveGit(from);
            var right = ResolveGit(to);
            await Task.WhenAll(left, right);
            return new(await left, await right);
        }

        from = Revision(from);
        to = Revision(to);
        return await ResolveSvnComparisonAsync(repository, from, to, token);

        async Task<string> ResolveGit(string revision) =>
            (await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}")).Trim();

        static string Revision(string revision) =>
            long.TryParse(revision.TrimStart('r', 'R'), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : throw new InvalidDataException(UiText.Get("SVN 版本请输入修订号，例如 42 或 r42。"));
    }

    internal static async Task<RevisionPair> ResolveHistoryRangeAsync(VcsRepository repository, VcsCommit oldest,
        VcsCommit newest, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var previous = long.Parse(oldest.Id, CultureInfo.InvariantCulture) - 1;
            return await ResolveSvnComparisonAsync(repository, previous.ToString(CultureInfo.InvariantCulture), newest.Id,
                token, allowEmptyBase: true);
        }
        if (oldest.FirstParent is { } parent)
            return new(parent, newest.Id);

        // Git computes the correct empty-tree ID for the repository's object format without writing an object.
        var emptyTree = (await RepositoryCommand.CheckedAsync(repository, token, "hash-object", "-t", "tree", "--", "NUL")).Trim();
        return new(emptyTree, newest.Id, EmptyBase: true);
    }

    private static async Task<RevisionPair> ResolveSvnComparisonAsync(VcsRepository repository, string from, string to,
        CancellationToken token, bool allowEmptyBase = false, string? fromTarget = null, string? toTarget = null)
    {
        var oldInfo = SvnInfo(from, fromTarget ?? ".", allowEmptyBase);
        var newInfo = SvnInfo(to, toTarget ?? ".", allowMissing: false);
        await Task.WhenAll(oldInfo, newInfo);
        var before = await oldInfo;
        var after = await newInfo ?? throw new InvalidDataException(UiText.Format("找不到 r{0} 对应的仓库路径。", to));
        if (before is not null)
            return new(from, to, before.Value.Url, after.Url);
        if (after.Root is null)
            throw new InvalidDataException(UiText.Get("无法确定 SVN 仓库根路径。"));
        return new("0", to, after.Root, after.Url, EmptyBase: true);

        async Task<(string Url, string? Root)?> SvnInfo(string revision, string target, bool allowMissing)
        {
            var result = await RepositoryCommand.RunAsync(repository, token, "info", "--xml", "-r", revision, "--", target);
            if (result.ExitCode != 0)
            {
                if (allowMissing && (result.Error.Contains("E195012:", StringComparison.Ordinal)
                    || result.Error.Contains("E160013:", StringComparison.Ordinal)))
                    return null;
                throw new IOException(UiText.Format("SVN 返回错误（{0}）。{1}", result.ExitCode, result.Error.Trim()));
            }
            var info = XDocument.Parse(result.Output).Descendants("entry").FirstOrDefault();
            return (info?.Element("url")?.Value ?? throw new InvalidDataException(UiText.Format("找不到 r{0} 对应的仓库路径。", revision)),
                info?.Element("repository")?.Element("root")?.Value);
        }
    }

    internal static async Task<VcsChange[]> CompareFilesAsync(VcsRepository repository, RevisionPair pair, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            if (pair.ToWorkingTree)
            {
                var tracked = RepositoryCommand.CheckedAsync(repository, token, "diff", "--name-status", "-z", "-M", pair.From, "--");
                var untracked = RepositoryCommand.CheckedAsync(repository, token, "ls-files", "--others", "--exclude-standard", "-z", "--");
                await Task.WhenAll(tracked, untracked);
                var files = ParseGitChangedFiles(await tracked);
                var paths = files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                return [.. files, .. (await untracked).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Where(path => paths.Add(path)).Select(path => new VcsChange(path, "?", ChangeArea.Untracked))];
            }
            return await RevisionFilesAsync(repository, AsCommit(pair.To), token, pair.From);
        }

        var old = pair.SvnFromUrl!;
        var next = pair.SvnToUrl!;
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "diff", "--summarize", "--xml",
            $"--old={old}@{pair.From}", $"--new={next}@{pair.To}");
        return XDocument.Parse(xml).Descendants("path").Select(entry =>
        {
            var status = entry.Attribute("item")?.Value switch
            {
                "added" => "A",
                "deleted" => "D",
                "replaced" => "R",
                _ => "M"
            };
            var path = RelativeSvnPath(entry.Value, status == "A" ? next : old)
                ?? RelativeSvnPath(entry.Value, status == "A" ? old : next)
                ?? throw new InvalidDataException(UiText.Get("差异文件不在比较路径内。"));
            return new VcsChange(path, status, ChangeArea.History)
            {
                IsDirectory = (string?)entry.Attribute("kind") == "dir"
            };
        }).ToArray();
    }

    internal static async Task<VcsPatch> ComparePatchAsync(VcsRepository repository, RevisionPair pair, VcsChange file,
        CancellationToken token, DiffOptions? options = null)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            if (pair.ToWorkingTree)
                return file.Area == ChangeArea.Untracked ? await NewFileAsync(repository.Path, file.Path, token)
                    : await GitFilePatchAsync(repository, file, [pair.From], rootCommit: false, options ?? DiffOptions.Default, token);
            return await PatchAsync(repository, file, AsCommit(pair.To), token, pair.From, options);
        }

        var target = SvnChild(pair.SvnToUrl!, file.Path);
        // An empty old tree uses the repository root for the summary. Use the target's real path
        // at revision zero for file diffs so SVN can find the path on one side of the comparison.
        var baseline = pair.EmptyBase ? target : SvnChild(pair.SvnFromUrl!, file.Path);
        var patch = await ReadPatchAsync(repository, token, "diff", "--internal-diff", (options ?? DiffOptions.Default).SvnExtensions, "--depth", "empty",
            $"--old={baseline}@{pair.From}", $"--new={target}@{pair.To}");
        return patch with { SvnBase = ($"{baseline}@{pair.From}", null) };
    }

    internal static VcsCommit AsCommit(string id) => new(id, id[..10], "", "", null);

    private static string? RelativeSvnPath(string target, string root)
    {
        var path = Uri.UnescapeDataString(new Uri(target).AbsolutePath).TrimEnd('/');
        var prefix = Uri.UnescapeDataString(new Uri(root).AbsolutePath).TrimEnd('/');
        if (path == prefix)
            return ".";
        return path.StartsWith(prefix + "/", StringComparison.Ordinal) ? path[(prefix.Length + 1)..] : null;
    }

    internal static string SvnChild(string url, string file) => file is "" or "." ? url
        : $"{url.TrimEnd('/')}/{string.Join('/', file.Split('/', '\\').Select(Uri.EscapeDataString))}";
}

internal sealed class RevisionPickerWindow : WorkbenchDialog
{
    private readonly ComboBox _from = new() { IsEditable = true, MinHeight = 29 };
    private readonly ComboBox _to = new() { IsEditable = true, MinHeight = 29 };

    internal string From => _from.Text.Trim();
    internal string To => _to.Text.Trim();

    internal RevisionPickerWindow(VcsRepository repository, string start, string target, string[] choices)
    {
        Title = UiText.Get("比较版本");
        _from.SetResourceReference(StyleProperty, "CompactComboBox");
        _to.SetResourceReference(StyleProperty, "CompactComboBox");
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new(18) };
        Content = panel;
        _from.ItemsSource = _to.ItemsSource = choices;
        _from.Text = start;
        _to.Text = target;
        AutomationProperties.SetAutomationId(_from, "RevisionFrom");
        AutomationProperties.SetAutomationId(_to, "RevisionTo");
        var type = repository.Kind == RepositoryKind.Git ? UiText.Get("提交、分支或标签") : UiText.Get("修订号");
        panel.Children.Add(new Label { Content = UiText.Format("基准{0}", type), Target = _from });
        panel.Children.Add(_from);
        panel.Children.Add(new Label { Content = UiText.Format("目标{0}", type), Target = _to, Margin = new(0, 6, 0, 0) });
        panel.Children.Add(_to);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 15, 0, 0) };
        var swap = new Button { Content = UiText.Get("交换"), Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(swap, "SwapRevisions");
        swap.Click += (_, _) => (_from.Text, _to.Text) = (_to.Text, _from.Text);
        buttons.Children.Add(swap);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) });
        var compare = new Button { Content = UiText.Get("比较"), IsDefault = true, Padding = new(12, 4, 12, 4) };
        compare.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(compare, "CompareRevisions");
        compare.Click += (_, _) => { if (From.Length > 0 && To.Length > 0) DialogResult = true; };
        buttons.Children.Add(compare);
        panel.Children.Add(buttons);
    }
}

public partial class VcsView
{
    private RevisionPair? _revisionPair;
    private RevisionPair? _historySelectionPair;
    private RevisionPair? ActiveComparison => _revisionPair ?? _historySelectionPair;
    private bool _comparingVersions;

    private HistoryRow[] SelectedHistoryRows()
    {
        if (CommitList.SelectedItems.Count <= 1)
            return CommitList.SelectedItems.OfType<HistoryRow>().ToArray();

        var selected = CommitList.SelectedItems.OfType<HistoryRow>().ToHashSet<HistoryRow>(ReferenceEqualityComparer.Instance);
        return CommitList.Items.OfType<HistoryRow>().Where(selected.Contains).ToArray();
    }

    private async void LoadHistorySelectionRange(VcsRepository repository, HistoryRow[] rows)
    {
        _rememberedCommit = rows[0].Commit.Id;
        _previewFile = null;
        SetFiles([]);
        ClearCommitOverview();
        ResetDiff(UiText.Get("正在读取所选提交的差异…"));
        ChangeDetails.IsChecked = true;
        ShowHistoryDetail();
        if (_individualHistorySelection)
        {
            _historySelectionPair = null;
            UpdateComparisonLayout();
            await _read.RunAsync(async token =>
            {
                var changes = new List<VcsChange>();
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var files = await VcsReader.RevisionFilesAsync(repository, row.Commit, token);
                    changes.AddRange(files.Select(file => file with { SourceCommit = row.Commit }));
                }
                return changes.ToArray();
            }, files => ShowFiles(files), ResetDiff, defer: IsRapidSelection(ref _lastCommitRead));
            return;
        }
        await _read.RunAsync(async token =>
        {
            var pair = await VcsReader.ResolveHistoryRangeAsync(repository, rows[^1].Commit, rows[0].Commit, token);
            var files = await VcsReader.CompareFilesAsync(repository, pair, token);
            return (Pair: pair, Files: files);
        }, result =>
        {
            _historySelectionPair = result.Pair;
            UpdateComparisonLayout();
            ShowFiles(result.Files);
        }, ResetDiff, defer: IsRapidSelection(ref _lastCommitRead));
    }

    internal async void CompareHistory(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
            await CompareHistoryAsync(repository, SelectedHistoryRows(), _revisionPair);
    }

    private async Task CompareHistoryAsync(VcsRepository repository, HistoryRow[] rows, RevisionPair? comparison)
    {
        if (_closed || _writing || _comparingVersions || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        var selected = rows.FirstOrDefault()?.Commit;
        var from = comparison?.From ?? (rows.Length > 1 ? rows[^1].Commit.Id : selected?.FirstParent ?? "");
        var to = comparison is { ToWorkingTree: false } pair ? pair.To : selected?.Id ?? "";
        if (repository.Kind == RepositoryKind.Svn && from.Length == 0 && long.TryParse(to, out var revision) && revision > 0)
            from = (revision - 1).ToString(CultureInfo.InvariantCulture);
        var refs = repository.Kind == RepositoryKind.Git
            ? _references.Where(reference => reference.Name.Length > 0)
                .Select(reference => reference.Name).Prepend("HEAD") : [];
        var choices = refs.Concat(CommitList.Items.OfType<HistoryRow>().Select(row => row.Commit.Id)).Distinct().ToArray();
        var dialog = new RevisionPickerWindow(repository, from, to, choices) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || _closed || !Equals(RepositoryTabs.SelectedItem, repository))
            return;

        var (fromRevision, toRevision) = (dialog.From, dialog.To);
        _comparingVersions = true;
        CompareHistoryButton.IsEnabled = false;
        NotifyRepositoryMenuChanged();
        try
        {
            var completed = false;
            await _read.RunAsync(async token =>
            {
                var endpoints = await VcsReader.ResolveComparisonAsync(repository, fromRevision, toRevision, token);
                var files = await VcsReader.CompareFilesAsync(repository, endpoints, token);
                return (Endpoints: endpoints, Files: files);
            }, result =>
            {
                completed = true;
                _revisionPair = result.Endpoints;
                _rememberedFile = null;
                ChangeDetails.IsChecked = true;
                CommitInfo.Text = $"{result.Endpoints.Label}\n{result.Endpoints.From}\n{result.Endpoints.To}";
                UpdateComparisonLayout();
                ShowHistoryDetail();
                RecordOperation(repository, UiText.Get("比较版本"), UiText.Format("版本比较 · {0} · {1} 个文件", result.Endpoints.Label, result.Files.Length));
                ShowFiles(result.Files);
            }, error =>
            {
                completed = true;
                RecordOperation(repository, UiText.Get("比较版本"), error, VcsOperationResult.Failed);
            });
            if (!completed && !_closed)
                RecordOperation(repository, UiText.Get("比较版本"), UiText.Get("版本比较已取消。"), VcsOperationResult.Canceled);
        }
        finally
        {
            _comparingVersions = false;
            if (!_closed)
            {
                CompareHistoryButton.IsEnabled = true;
                NotifyRepositoryMenuChanged();
            }
        }
    }

    private void ReturnToCommit(object sender, RoutedEventArgs e)
    {
        ClearVersionComparison();
        LoadHistorySelection();
    }

    private async void LoadWorkingTreeComparison(VcsRepository repository, RevisionPair pair, bool refresh = false)
    {
        if (!refresh)
        {
            _pendingHistorySelection?.Abort();
            _pendingHistorySelection = null;
            _rememberedFile = _previewFile = null;
            SetFiles([]);
            ResetDiff(UiText.Get("正在读取所选提交的差异…"));
        }
        await _read.RunAsync(token => VcsReader.CompareFilesAsync(repository, pair, token), files =>
        {
            if (!refresh)
            {
                _historySelectionPair = null;
                _revisionPair = pair;
                ChangeDetails.IsChecked = true;
                UpdateComparisonLayout();
                ShowHistoryDetail();
            }
            if (refresh && _fileTree.Files.SequenceEqual(files))
                LoadFile(keepPreview: true);
            else
                ShowFiles(files, preserveSelection: refresh, refreshPreview: refresh);
        }, error =>
        {
            if (refresh)
                DiffStatus.ToolTip = error;
            else
            {
                ClearVersionComparison();
                ResetDiff(error);
            }
        });
    }

    private void ClearVersionComparison()
    {
        _revisionPair = null;
        _historySelectionPair = null;
        UpdateComparisonLayout();
    }

    private void UpdateComparisonLayout()
    {
        if (ReturnToCommitButton is null || HistorySelectionStatus is null)
            return;
        var count = CommitList.SelectedItems.Count;
        ReturnToCommitButton.Visibility = _revisionPair is null ? Visibility.Collapsed : Visibility.Visible;
        CommitDetails.IsEnabled = _revisionPair is null && count == 1;
        HistorySelectionStatus.Visibility = count > 1 && _revisionPair is null ? Visibility.Visible : Visibility.Collapsed;
        HistorySelectionStatus.Text = _historySelectionPair is { } pair ? UiText.Format("已选 {0} 项 · {1}", count, pair.Label) : UiText.Format("已选 {0} 项", count);
        NotifyRepositoryMenuChanged();
    }
}
