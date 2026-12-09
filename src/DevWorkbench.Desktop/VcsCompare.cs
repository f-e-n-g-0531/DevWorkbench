using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record RevisionPair(string From, string To, string? SvnFromUrl = null, string? SvnToUrl = null)
{
    internal string Label => SvnFromUrl is null ? $"{From[..10]} → {To[..10]}" : $"r{From} → r{To}";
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
        var oldUrl = SvnUrl(from);
        var newUrl = SvnUrl(to);
        await Task.WhenAll(oldUrl, newUrl);
        return new(from, to, await oldUrl, await newUrl);

        async Task<string> ResolveGit(string revision) =>
            (await CheckedAsync(repository, token, "rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}")).Trim();

        async Task<string> SvnUrl(string revision)
        {
            var xml = await CheckedAsync(repository, token, "info", "--xml", "-r", revision, "--", ".");
            return XDocument.Parse(xml).Descendants("url").FirstOrDefault()?.Value
                ?? throw new InvalidDataException($"找不到 r{revision} 对应的仓库路径。");
        }

        static string Revision(string revision) =>
            long.TryParse(revision.TrimStart('r', 'R'), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : throw new InvalidDataException("SVN 版本请输入修订号，例如 42 或 r42。");
    }

    internal static async Task<VcsChange[]> CompareFilesAsync(VcsRepository repository, RevisionPair pair, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
            return await RevisionFilesAsync(repository, AsCommit(pair.To), token, pair.From);

        var old = pair.SvnFromUrl!;
        var next = pair.SvnToUrl!;
        var xml = await CheckedAsync(repository, token, "diff", "--summarize", "--xml",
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
                ?? throw new InvalidDataException("差异文件不在比较路径内。");
            return new VcsChange(path, status, ChangeArea.History);
        }).ToArray();
    }

    internal static Task<string> ComparePatchAsync(VcsRepository repository, RevisionPair pair, VcsChange file,
        CancellationToken token) => repository.Kind == RepositoryKind.Git
        ? PatchAsync(repository, file, AsCommit(pair.To), token, pair.From)
        : CheckedAsync(repository, token, "diff", "--internal-diff", "--depth", "empty",
            $"--old={SvnChild(pair.SvnFromUrl!, file.Path)}@{pair.From}",
            $"--new={SvnChild(pair.SvnToUrl!, file.Path)}@{pair.To}");

    internal static VcsCommit AsCommit(string id) => new(id, id[..10], "", "", null);

    private static string? RelativeSvnPath(string target, string root)
    {
        var path = Uri.UnescapeDataString(new Uri(target).AbsolutePath).TrimEnd('/');
        var prefix = Uri.UnescapeDataString(new Uri(root).AbsolutePath).TrimEnd('/');
        if (path == prefix)
            return ".";
        return path.StartsWith(prefix + "/", StringComparison.Ordinal) ? path[(prefix.Length + 1)..] : null;
    }

    private static string SvnChild(string url, string file) => file == "." ? url
        : $"{url.TrimEnd('/')}/{string.Join('/', file.Split('/').Select(Uri.EscapeDataString))}";
}

internal sealed class RevisionPickerWindow : Window
{
    private readonly ComboBox _from = new() { IsEditable = true, MinHeight = 29 };
    private readonly ComboBox _to = new() { IsEditable = true, MinHeight = 29 };

    internal string From => _from.Text.Trim();
    internal string To => _to.Text.Trim();

    internal RevisionPickerWindow(VcsRepository repository, string start, string target, string[] choices)
    {
        Title = "比较版本";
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
        var type = repository.Kind == RepositoryKind.Git ? "提交、分支或标签" : "修订号";
        panel.Children.Add(new Label { Content = $"基准{type}", Target = _from });
        panel.Children.Add(_from);
        panel.Children.Add(new Label { Content = $"目标{type}", Target = _to, Margin = new(0, 6, 0, 0) });
        panel.Children.Add(_to);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 15, 0, 0) };
        var swap = new Button { Content = "交换", Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(swap, "SwapRevisions");
        swap.Click += (_, _) => (_from.Text, _to.Text) = (_to.Text, _from.Text);
        buttons.Children.Add(swap);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) });
        var compare = new Button { Content = "比较", IsDefault = true, Padding = new(12, 4, 12, 4) };
        AutomationProperties.SetAutomationId(compare, "CompareRevisions");
        compare.Click += (_, _) => { if (From.Length > 0 && To.Length > 0) DialogResult = true; };
        buttons.Children.Add(compare);
        panel.Children.Add(buttons);
    }
}

public partial class VcsView
{
    private RevisionPair? _revisionPair;
    private bool _comparingVersions;

    private async void CompareHistory(object sender, RoutedEventArgs e)
    {
        if (_writing || _comparingVersions || Repositories.SelectedItem is not VcsRepository repository)
            return;
        var rows = CommitList.SelectedItems.OfType<HistoryRow>().OrderBy(row => CommitList.Items.IndexOf(row)).ToArray();
        var selected = rows.FirstOrDefault()?.Commit;
        var from = _revisionPair?.From ?? (rows.Length > 1 ? rows[^1].Commit.Id : selected?.FirstParent ?? "");
        var to = _revisionPair?.To ?? selected?.Id ?? "";
        if (repository.Kind == RepositoryKind.Svn && from.Length == 0 && long.TryParse(to, out var revision) && revision > 0)
            from = (revision - 1).ToString(CultureInfo.InvariantCulture);
        var refs = repository.Kind == RepositoryKind.Git
            ? ReferenceList.Items.OfType<VcsReference>().Where(reference => reference.Name.Length > 0)
                .Select(reference => reference.Name).Prepend("HEAD") : [];
        var choices = refs.Concat(CommitList.Items.OfType<HistoryRow>().Select(row => row.Commit.Id)).Distinct().ToArray();
        var dialog = new RevisionPickerWindow(repository, from, to, choices) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true)
            return;

        ShowWriteStatus("正在比较版本…");
        _comparingVersions = true;
        CompareHistoryButton.IsEnabled = false;
        try
        {
            var completed = false;
            await RunAsync(async token =>
            {
                var endpoints = await VcsReader.ResolveComparisonAsync(repository, dialog.From, dialog.To, token);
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
                ShowWriteStatus($"版本比较 · {result.Endpoints.Label} · {result.Files.Length} 个文件");
                ShowFiles(result.Files);
            }, error =>
            {
                completed = true;
                ShowWriteStatus(error);
            });
            if (!completed && !_closed && WriteStatus.Text == "正在比较版本…")
                ShowWriteStatus("");
        }
        finally
        {
            _comparingVersions = false;
            if (!_closed)
                CompareHistoryButton.IsEnabled = true;
        }
    }

    private void ReturnToCommit(object sender, RoutedEventArgs e)
    {
        ClearVersionComparison();
        LoadCommit();
    }

    private void ClearVersionComparison()
    {
        if (_revisionPair is not null || _comparingVersions && WriteStatus.Text == "正在比较版本…")
        {
            _revisionPair = null;
            ShowWriteStatus("");
        }
        UpdateComparisonLayout();
    }

    private void UpdateComparisonLayout()
    {
        if (ReturnToCommitButton is null)
            return;
        ReturnToCommitButton.Visibility = _revisionPair is null ? Visibility.Collapsed : Visibility.Visible;
        CommitDetails.IsEnabled = _revisionPair is null;
        UpdateGitToolbar();
    }
}
