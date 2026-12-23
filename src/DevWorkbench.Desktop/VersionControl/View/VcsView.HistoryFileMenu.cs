using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void PopulateHistoryFileMenu(ItemsControl menu, VcsRepository repository, VcsChange[] files)
    {
        var ready = !_closed && RepositoryMenuState.Ready;
        var git = repository.Kind == RepositoryKind.Git;
        var commit = (CommitList.SelectedItem as HistoryRow)?.Commit;
        var parent = git && commit is not null ? SelectedGitParent(commit) : null;
        var comparison = ActiveComparison;
        var encoding = CurrentDiffEncoding;
        var paths = files.Select(file => LocalFilePath(repository, file.Path)).ToArray();
        if (files is [var file])
        {
            var local = paths[0];
            var (before, after) = HistoryFileVersions(repository, file, commit, parent, comparison);
            var version = after ?? before;
            var workingFile = comparison is { ToWorkingTree: true } && file.Status != "D" && File.Exists(local) ? local : null;
            var ordinaryFile = !file.IsSubmodule && !file.IsDirectory;
            AddMenuItem(menu, "FileContextOpen", UiText.Get("打开文件"),
                () => OpenHistoryFile(repository, file, version, encoding),
                ordinaryFile && (File.Exists(local) || version is not null), "Ctrl+Shift+Alt+O");

            var external = new MenuItem { Header = UiText.Get("外部对比"), IsEnabled = ready && ordinaryFile
                && (before is not null || after is not null || workingFile is not null) };
            AddMenuItem(external, "FileContextExternalDiff", UiText.Get("使用 Git 配置的工具"),
                async () => await RunGitFileQueryAsync(repository, UiText.Get("外部对比"),
                    token => VcsHistoryFiles.CompareHistoryFileExternallyAsync(repository, file, before, after, workingFile, token),
                    TimeSpan.FromMinutes(30)));
            menu.Items.Add(external);
            var location = File.Exists(local) || Directory.Exists(local) ? local : Path.GetDirectoryName(local);
            AddMenuItem(menu, "FileContextReveal", UiText.Get("在资源管理器中显示"), () => RevealFile(location!),
                location is not null && (File.Exists(location) || Directory.Exists(location)));
            menu.Items.Add(new Separator());

            if (ordinaryFile && comparison is not { ToWorkingTree: true })
            {
                var restore = new MenuItem
                {
                    Header = UiText.Get(git ? "将文件重置到" : "将文件更新到"),
                    IsEnabled = ready
                };
                AutomationProperties.SetAutomationId(restore, "FileContextRestore");
                if (git && comparison is null && (commit is not null || file.SourceCommit is not null))
                {
                    AddRestoreOption("FileContextRestoreAtCommit", "该提交时的状态…", after);
                    AddRestoreOption("FileContextRestoreBeforeCommit", "该提交前的状态…", before);
                }
                else
                {
                    foreach (var endpoint in new[] { after, before }.OfType<HistoryFileVersion>().Distinct())
                        AddRestoreOption($"FileContextRestore_{endpoint.Revision}", endpoint.Label, endpoint);
                }
                if (restore.HasItems)
                    menu.Items.Add(restore);

                void AddRestoreOption(string id, string label, HistoryFileVersion? endpoint)
                {
                    var canRestore = endpoint is not null && LocalFilePath(repository, endpoint.Path) is { } path
                        && !Directory.Exists(path);
                    var option = AddMenuItem(restore, id, UiText.Get(label), async () =>
                    {
                        if (endpoint is not null)
                            await RestoreHistoryFileAsync(repository, endpoint);
                    }, canRestore);
                    option.ToolTip = endpoint is null ? UiText.Get("所选修订中没有此文件。")
                        : $"{endpoint.Label} · {endpoint.Path}";
                    ToolTipService.SetShowOnDisabled(option, true);
                }
            }

            AddMenuItem(menu, "FileContextBlame", UiText.Get("逐行追踪 / 时间线…"), () => Inspect("逐行追踪"),
                ready && ordinaryFile && version is not null);
            AddMenuItem(menu, "FileContextHistory", UiText.Get("文件历史…"), () => OpenFileHistory(repository, version!),
                ready && ordinaryFile && version is not null);
            if (git)
                AddMenuItem(menu, "FileContextShowInTree", UiText.Get("在文件树中显示"), () =>
                {
                    FileTreeDetails.IsChecked = true;
                    (InlineTree.Content as GitTreeView)?.SelectFile(file.Path);
                }, ready && comparison is null && after is not null && FileTreeDetails.IsEnabled);
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "FileContextSaveAs", UiText.Get("另存为…"),
                async () => await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), Path.GetFileName(version!.Path),
                    UiText.Get("所有文件 (*.*)|*.*"),
                    (output, token) => VcsHistoryFiles.ExportHistoryFileAsync(repository, version!, output, token)),
                ready && ordinaryFile && version is not null);
            if (!git && version is not null)
                AddMenuItem(menu, "FileContextCopySvnUrl", UiText.Get("复制仓库地址"),
                    async () => await CopySvnFileUrlAsync(repository,
                        token => VcsHistoryFiles.SvnHistoryFileTargetAsync(repository, version, token)), ready);

            void Inspect(string tab) => ShowFileDetails(version!.Path, tab,
                (mode, token) => VcsHistoryFiles.HistoryFileDetailsAsync(repository, version, mode, encoding, token));
        }

        AddMenuItem(menu, "FileContextSavePatch", UiText.Get("另存为文件补丁…"),
            async () => await SaveHistoryFilePatchAsync(repository, files, commit, parent, comparison),
            ready && (commit is not null || comparison is not null));
        AddMenuItem(menu, "FileContextAiReview", UiText.Get("AI 代码审查"),
            () => ReviewFiles(repository, files, commit, parent, comparison, encoding),
            ready && (commit is not null || comparison is not null));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "FileContextCopyRelative", UiText.Get(git ? "复制路径" : "复制相对路径"),
            () => CopyContextText(string.Join(Environment.NewLine, files.Select(file => file.Path))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "FileContextCopyPath", UiText.Get("复制完整路径"),
            () => CopyContextText(string.Join(Environment.NewLine, paths)), paths.All(path => path is not null), "Ctrl+Shift+C");
    }

    private bool OpenHistoryFile(VcsRepository repository, VcsChange file, HistoryFileVersion? version, DiffEncoding encoding)
    {
        if (file.IsSubmodule || file.IsDirectory)
            return false;
        if (LocalFilePath(repository, file.Path) is { } path && File.Exists(path))
            OpenGitWorkingFile(repository, path);
        else if (version is not null)
            ShowFileDetails(version.Path, "文件内容",
                (mode, token) => VcsHistoryFiles.HistoryFileDetailsAsync(repository, version, mode, encoding, token));
        else
            return false;
        return true;
    }

    private Task SaveHistoryFilePatchAsync(VcsRepository repository, VcsChange[] files, VcsCommit? commit, string? parent,
        RevisionPair? comparison) =>
        SavePatchAsync(repository, UiText.Get("保存文件补丁"), files.Length == 1 ? files[0].DisplayName + ".patch" : "changes.patch",
            async (output, token) =>
            {
                if (repository.Kind == RepositoryKind.Git)
                {
                    await PatchExport.ExportGitHistoryPatchAsync(repository, files, commit, parent, comparison, output, token);
                    return;
                }
                foreach (var file in files)
                {
                    await PatchExport.ExportSvnHistoryPatchAsync(repository, file, file.SourceCommit ?? commit, comparison, output, token);
                }
                if (output.Length == 0)
                    throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
            });

    private static (HistoryFileVersion? Before, HistoryFileVersion? After) HistoryFileVersions(VcsRepository repository,
        VcsChange file, VcsCommit? selected, string? gitParent, RevisionPair? comparison)
    {
        if (file.SourceCommit is { } source)
        {
            selected = source;
            gitParent = source.FirstParent;
        }
        var from = comparison?.From;
        if (comparison is null && selected is not null)
            from = repository.Kind == RepositoryKind.Git ? gitParent ?? selected.FirstParent
                : (long.Parse(selected.Id, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture);
        var to = comparison?.To ?? selected?.Id;
        var before = file.Status is not ("A" or "?") && from is not null && comparison is not { EmptyBase: true }
            ? new HistoryFileVersion(from, file.OldPath ?? file.Path, comparison?.SvnFromUrl) : null;
        var after = file.Status != "D" && to is not null && comparison is not { ToWorkingTree: true }
            ? new HistoryFileVersion(to, file.Path, comparison?.SvnToUrl) : null;
        return (before, after);
    }

    private async Task RestoreHistoryFileAsync(VcsRepository repository, HistoryFileVersion version)
    {
        var git = repository.Kind == RepositoryKind.Git;
        var title = UiText.Get(git ? "将文件重置到" : "将文件更新到");
        var prompt = UiText.Format(git ? "将工作区文件「{0}」重置到 {1}？未暂存改动会被覆盖。"
            : "将工作副本文件「{0}」更新到 {1}？SVN 会尝试合并本地修改。", version.Path, version.Label);
        var localPath = LocalFilePath(repository, version.Path);
        if (localPath is null || Directory.Exists(localPath)
            || WorkbenchMessage.Show(Window.GetWindow(this), prompt, title, MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
            || _closed || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
            return;
        await RunWriteAsync(repository, title, async token =>
        {
            await VcsHistoryFiles.RestoreHistoryFileAsync(repository, version, token);
            return UiText.Format("{0}已完成。", title);
        });
    }
}
