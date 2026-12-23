using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private VcsCommit? _fileHistoryCommit;

    private void OpenFileHistory(VcsRepository repository, HistoryFileVersion start)
    {
        var scope = start.Revision switch
        {
            "HEAD" => _working?.Context ?? "HEAD",
            "BASE" => "BASE",
            _ => start.Label
        };
        new FileHistoryWindow(this, repository, start, scope) { Owner = Window.GetWindow(this) }.Show();
    }

    internal void PreviewHistoryEntry(VcsRepository repository, FileHistoryEntry entry)
    {
        _fileHistoryCommit = entry.Commit;
        _revisionPair = entry.SvnUrl is { } url
            ? new RevisionPair((long.Parse(entry.Commit.Id) - 1).ToString(), entry.Commit.Id, url, url)
            : null;
        if (!RepositoryTabs.HasItems)
        {
            RepositoryTabs.SelectedIndex = RepositoryTabs.Items.Add(repository);
            RepositorySidebarColumn.MinWidth = 0;
            RepositorySidebarColumn.Width = new GridLength(0);
            ChangedFileColumn.MinWidth = 0;
            ChangedFileColumn.Width = new GridLength(0);
            Browser.Visibility = Visibility.Visible;
            ChangeBrowser.Visibility = Visibility.Visible;
            SetDiffFocus(true);
        }
        _previewFile = entry.File;
        LoadFile();
    }

    internal void FileHistoryActions(ContextMenu menu, VcsRepository repository, FileHistoryEntry entry)
    {
        var git = repository.Kind == RepositoryKind.Git;
        var local = LocalFilePath(repository, entry.File.Path);
        var current = !_closed && Equals(RepositoryTabs.SelectedItem, repository) && RepositoryMenuState.Ready;
        var exists = entry.File.Status != "D";
        menu.Items.Clear();
        AddMenuItem(menu, "Separate", UiText.Get("在独立窗口中打开…"),
            () => OpenFileHistory(repository, entry.Version), exists);
        AddMenuItem(menu, "RevealCommit", UiText.Get("在工程台中定位提交"), () =>
        {
            if (!Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready) return;
            ResetHistoryScope();
            _updating = true;
            HistoryView.IsChecked = true;
            _updating = false;
            HistorySearchBox.Text = entry.Commit.Id;
            _historySearch = entry.Commit.Id;
            ClearSearchButton.Visibility = Visibility.Visible;
            _rememberedFile = null;
            LoadRepository();
            Window.GetWindow(this)?.Activate();
        }, current);
        AddMenuItem(menu, "Open", UiText.Get("打开文件"), () => OpenGitWorkingFile(repository, local!),
            File.Exists(local), "Ctrl+Shift+Alt+O");
        AddMenuItem(menu, "RevealFile", UiText.Get("在资源管理器中显示"), () => RevealFile(local!), File.Exists(local));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "Restore", UiText.Get(git ? "将文件重置到此提交…" : "将文件更新到此修订…"),
            async () => await RestoreHistoryFileAsync(repository, entry.Version),
            current && exists && local is not null && entry.SvnUrl is null);
        AddMenuItem(menu, "Save", UiText.Get("另存为…"),
            async () => await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), entry.File.DisplayName,
                UiText.Get("所有文件 (*.*)|*.*"),
                (output, token) => VcsHistoryFiles.ExportHistoryFileAsync(repository, entry.Version, output, token)), exists);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "CopyId", UiText.Get(git ? "复制提交 SHA" : "复制修订号"),
            () => CopyContextText(entry.Commit.Id), shortcut: "Ctrl+C");
        AddMenuItem(menu, "CopyInfo", UiText.Get("复制提交信息"), () =>
        {
            if (git) _ = CopyGitCommitInfoAsync(repository, [entry.Commit]);
            else CopyContextText(entry.Description);
        }, shortcut: "Ctrl+Shift+C");
    }
}
