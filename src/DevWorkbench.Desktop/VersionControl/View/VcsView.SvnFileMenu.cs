using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task ValidateSvnFileSelectionAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        var current = await WorkingAsync(repository, token);
        var changes = current.Changes.ToHashSet();
        if (files.Length == 0 || files.Any(file => !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("选中的 SVN 变更已变化，请重新检查文件列表。"));
    }

    internal static async Task ApplySvnFileCommandAsync(VcsRepository repository, string[] command, VcsChange[] files,
        CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        await RepositoryCommand.CheckedAsync(repository, token, [.. command, "--depth", "empty", "--", .. files.Select(SvnLocalTarget)]);
    }

    internal static async Task AddSvnFolderChangesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        await RepositoryCommand.CheckedAsync(repository, token,
            ["add", "--parents", "--depth", "infinity", "--", .. files.Select(SvnLocalTarget)]);
    }

    internal static async Task ExportSvnWorkingPatchAsync(VcsRepository repository, VcsChange[] files, Stream output,
        CancellationToken token)
    {
        var result = await RepositoryCommand.RunAsync(repository, token,
            ["diff", "--internal-diff", "--depth", "empty", "--", .. files.Select(file => file.Path)], null, outputStream: output);
        if (result.ExitCode != 0)
            throw new IOException(result.Error.Trim());
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
    }

    internal static async Task IgnoreSvnFilesAsync(VcsRepository repository, VcsChange[] files, string folder,
        CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        var target = folder + "@";
        var properties = await RepositoryCommand.CheckedAsync(repository, token, "proplist", "--verbose", "--xml", "--depth", "empty", "--", target);
        var property = XDocument.Parse(properties).Descendants("property")
            .FirstOrDefault(item => (string?)item.Attribute("name") == "svn:ignore")?.Value ?? "";
        var existing = property.Split('\n').Select(line => line.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
        var additions = files.Select(file => string.Concat(file.DisplayName.Select(character => character switch
            {
                '[' => "[[]",
                ']' => "[]]",
                _ => character.ToString()
            }))).Distinct(StringComparer.Ordinal).Where(pattern => !existing.Contains(pattern)).ToArray();
        if (additions.Length == 0)
            return;

        var updated = property.TrimEnd('\r', '\n');
        var valueFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(valueFile, string.Join('\n', new[] { updated }.Where(value => value.Length > 0)
                .Concat(additions)) + "\n", token);
            await RepositoryCommand.CheckedAsync(repository, token, "propset", "svn:ignore", "--file", valueFile, "--", target);
        }
        finally
        {
            DeleteTemporaryFile(valueFile);
        }
    }

    internal static async Task<string> SvnWorkingFileUrlAsync(VcsRepository repository, VcsChange file, CancellationToken token) =>
        (await RepositoryCommand.CheckedAsync(repository, token, "info", "--show-item", "url", "--", SvnLocalTarget(file))).TrimEnd();

    private static string SvnLocalTarget(VcsChange file) => file.Path + "@";
}

public partial class VcsView
{
    private void PopulateSvnWorkingFileMenu(ContextMenu menu, VcsRepository repository, VcsChange[] files)
    {
        var ready = !_closed && RepositoryMenuState.Ready;
        var allUntracked = files.All(file => file.Area == ChangeArea.Untracked);
        var allTrackedChanges = files.All(VcsReader.CanCommitSvnFile);
        var paths = files.Select(file => LocalFilePath(repository, file.Path)).ToArray();
        var validPaths = paths.All(path => path is not null);
        if (files is [var file])
        {
            var path = paths[0];
            var hasLocalFile = File.Exists(path);
            var location = hasLocalFile || Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            var baseline = file.Status is "M" or "D" or "R" or "U" ? new HistoryFileVersion("BASE", file.Path) : null;
            var encoding = CurrentDiffEncoding;

            AddMenuItem(menu, "FileContextOpen", UiText.Get("打开文件"), () => OpenGitWorkingFile(repository, path!),
                hasLocalFile, "Ctrl+Shift+Alt+O");
            var external = new MenuItem
            {
                Header = UiText.Get("外部对比"),
                IsEnabled = ready && !Directory.Exists(path) && (hasLocalFile || baseline is not null)
            };
            AddMenuItem(external, "FileContextExternalDiff", UiText.Get("使用 Git 配置的工具"),
                async () => await RunGitFileQueryAsync(repository, UiText.Get("外部对比"),
                    token => VcsReader.CompareHistoryFileExternallyAsync(repository, file, baseline, null,
                        hasLocalFile ? path : null, token), TimeSpan.FromMinutes(30)));
            menu.Items.Add(external);
            AddMenuItem(menu, "FileContextReveal", UiText.Get("在资源管理器中显示"), () => RevealFile(location!),
                File.Exists(location) || Directory.Exists(location));
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "FileContextBlame", UiText.Get("逐行追踪 / 时间线…"), () => Inspect("逐行追踪"),
                ready && baseline is not null && !Directory.Exists(path));
            AddMenuItem(menu, "FileContextHistory", UiText.Get("文件历史…"), () => OpenFileHistory(repository, baseline!),
                ready && baseline is not null && !file.IsDirectory);
            AddMenuItem(menu, "FileContextSaveAs", UiText.Get("另存为…"), async () =>
                await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), file.DisplayName,
                    UiText.Get("所有文件 (*.*)|*.*"), async (output, token) =>
                    {
                        if (!hasLocalFile)
                        {
                            await VcsReader.ExportHistoryFileAsync(repository, baseline!, output, token);
                            return;
                        }
                        await using var input = File.OpenRead(path!);
                        await input.CopyToAsync(output, token);
                    }), ready && !Directory.Exists(path) && (hasLocalFile || baseline is not null));
            AddMenuItem(menu, "FileContextCopySvnUrl", UiText.Get("复制仓库地址"),
                async () => await CopySvnFileUrlAsync(repository, token => VcsReader.SvnWorkingFileUrlAsync(repository, file, token)),
                ready && !allUntracked);
            menu.Items.Add(new Separator());

            void Inspect(string tab) => ShowFileDetails(file.Path, tab,
                (mode, token) => VcsReader.HistoryFileDetailsAsync(repository, baseline!, mode, encoding, token));
        }

        if (ready && validPaths && files.All(item => item.Area != ChangeArea.Untracked))
        {
            AddMenuItem(menu, "SvnUpdatePaths", UiText.Get("更新所选路径…"),
                async () => await UpdateSvnPathsAsync(repository, files.Select(item => item.Path).ToArray()));
            if (files is [var selected])
            {
                AddMenuItem(menu, "SvnDetails", UiText.Get("信息与属性…"), () => ShowSvnDetails(repository, selected.Path));
                if (selected.Status is "M" or "U" && File.Exists(paths[0]))
                {
                    AddMenuItem(menu, "SvnLock", UiText.Get("锁定文件…"),
                        async () => await ChangeSvnLockAsync(repository, selected.Path, false));
                    AddMenuItem(menu, "SvnUnlock", UiText.Get("解除文件锁…"),
                        async () => await ChangeSvnLockAsync(repository, selected.Path, true));
                }
            }
            menu.Items.Add(new Separator());
        }

        AddMenuItem(menu, "FileContextStage", UiText.Get("加入版本控制"),
            async () => await Write(UiText.Get("加入版本控制"), async token =>
            {
                await VcsReader.ValidateSvnFileSelectionAsync(repository, files, token);
                await VcsReader.StageAsync(repository, files, unstage: false, token);
            }), ready && validPaths && allUntracked && StageButton.IsEnabled, "Enter");
        AddMenuItem(menu, "SvnFileContextCommit", UiText.Get("提交所选文件…"), () =>
        {
            if (!Equals(RepositoryTabs.SelectedItem, repository) || !ChangedFiles.SelectedItems.OfType<VcsChange>().SequenceEqual(files))
                return;
            if (CommitButton.IsEnabled)
                CommitSelected(CommitButton, new RoutedEventArgs());
            else
                CommitMessage.Focus();
        }, ready && validPaths && allTrackedChanges);
        AddDeleteUntrackedMenuItem(menu, repository, files, ready);
        var tracked = files.Where(file => file.Area != ChangeArea.Untracked).ToArray();
        if (tracked.Length > 0)
            AddMenuItem(menu, "FileContextDiscard", UiText.Get("撤销文件变更…"),
                async () => await ConfirmAndWrite("撤销文件变更", "还原所选项目的本地变更？撤销新增登记后，文件仍保留在磁盘上。",
                    token => VcsReader.ApplySvnFileCommandAsync(repository, ["revert"], tracked, token), tracked),
                ready && tracked.All(file => VcsReader.CanCommitSvnFile(file) && LocalFilePath(repository, file.Path) is not null),
                tracked.Length == files.Length ? "Delete" : "");
        AddMenuItem(menu, "SvnFileContextResolve", UiText.Get("标记为已解决…"),
            async () => await ConfirmAndWrite("标记为已解决", "将所选冲突标记为已解决，并保留工作副本中的内容？",
                token => VcsReader.ApplySvnFileCommandAsync(repository, ["resolve", "--accept", "working"], files, token)),
            ready && validPaths && files.All(file => file.Area == ChangeArea.Conflict));
        var folders = files.Select(file => Path.GetDirectoryName(file.Path) is { Length: > 0 } folder ? folder : ".")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var ignore = new MenuItem { Header = UiText.Get("忽略"), IsEnabled = ready && validPaths && allUntracked && folders.Length == 1 };
        AddMenuItem(ignore, "SvnFileContextIgnore", UiText.Get("加入目录的 svn:ignore"),
            async () => await Write(UiText.Get("加入目录的 svn:ignore"),
                token => VcsReader.IgnoreSvnFilesAsync(repository, files, folders[0], token)));
        menu.Items.Add(ignore);
        AddMenuItem(menu, "FileContextSavePatch", UiText.Get("另存为文件补丁…"),
            async () => await SavePatchAsync(repository, UiText.Get("保存文件补丁"),
                files.Length == 1 ? files[0].DisplayName + ".patch" : "changes.patch",
                (output, token) => VcsReader.ExportSvnWorkingPatchAsync(repository, files, output, token)),
            ready && validPaths && allTrackedChanges);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "FileContextCopyRelative", UiText.Get("复制相对路径"),
            () => CopyContextText(string.Join(Environment.NewLine, files.Select(file => file.Path))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "FileContextCopyPath", UiText.Get("复制完整路径"),
            () => CopyContextText(string.Join(Environment.NewLine, paths)), validPaths, "Ctrl+Shift+C");

        async Task Write(string title, Func<CancellationToken, Task> action)
        {
            if (_closed || HistoryView.IsChecked == true || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
                return;
            await RunWriteAsync(repository, title, async token =>
            {
                await action(token);
                return UiText.Format("{0}已完成。", title);
            });
        }

        async Task ConfirmAndWrite(string title, string prompt, Func<CancellationToken, Task> action, VcsChange[]? targets = null)
        {
            var caption = UiText.Get(title);
            var details = $"{UiText.Get(prompt)}\n\n{GitFileSelectionLabel(targets ?? files)}";
            if (WorkbenchMessage.Show(Window.GetWindow(this), details, caption, MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                await Write(caption, action);
        }
    }

    private Task CopySvnFileUrlAsync(VcsRepository repository, Func<CancellationToken, Task<string>> resolve) =>
        RunGitFileQueryAsync(repository, UiText.Get("复制仓库地址"), async token =>
        {
            var url = await resolve(token);
            await Dispatcher.InvokeAsync(() => { if (!_closed) CopyContextText(url); });
        }, TimeSpan.FromSeconds(25));
}
