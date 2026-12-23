using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class AiDialogChecks
{
    internal static void Verify(string path)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckDialog(path); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("AI dialog check failed.", failure);
        Console.WriteLine("PASS: AI profile switching, validation, default model and stale progress");
    }

    private sealed class TestApplication : App
    {
        protected override void OnStartup(StartupEventArgs e) { }
    }

    private static void CheckDialog(string path)
    {
        var app = new TestApplication { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/DevWorkbench;component/WorkbenchIcons.xaml", UriKind.Relative)
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/DevWorkbench;component/DarkWorkbench.xaml", UriKind.Relative)
        });
        var first = new AiReviewProfile("a", "First", AiReviewProtocol.OpenAiResponses,
            "https://example.invalid", "test", [new("one"), new("two")], "two");
        var second = first with { Id = "b", Name = "Second", ApiKey = "", DefaultModelId = "one" };
        var settings = new AiReviewSettings(Profiles: [first, second], ActiveProfileId: first.Id);
        var dialog = new AiSettingsDialog(settings, new AiSettingsStore(new HostProfile(path)));
        if (dialog.ModelGrid.Columns.Count != 6 || dialog.DefaultModel.SelectedIndex != 1 || !dialog.Clear.IsEnabled)
            throw new InvalidOperationException("Saved model or key state was lost.");
        dialog.Endpoint.Text = "invalid";
        dialog.ProfilePicker.SelectedIndex = 1;
        if (dialog.ProfilePicker.SelectedIndex != 0 || dialog.Notice.Text.Length == 0)
            throw new InvalidOperationException("Invalid service was accepted.");
        dialog.Endpoint.Text = "https://another.invalid";
        dialog.ProfilePicker.SelectedIndex = 1;
        if (dialog.ProfilePicker.SelectedIndex != 0 || dialog.Notice.Text.Length == 0)
            throw new InvalidOperationException("Changed origin reused a key.");
        dialog.Endpoint.Text = first.Endpoint;
        dialog.Clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        dialog.ProfilePicker.SelectedIndex = 1;
        if (dialog.ServiceName.Text != "Second" || dialog.DefaultModel.SelectedIndex != 0)
            throw new InvalidOperationException("Profile selection failed.");
        dialog.ProfilePicker.SelectedIndex = 0;
        if (dialog.Clear.IsEnabled) throw new InvalidOperationException("Cleared key was restored.");
        dialog.Close();

        var view = new AiReviewView();
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        view.RunAsync("scope", settings, _ => throw new InvalidDataException("failed")).GetAwaiter().GetResult();
        // Drain queued progress after the synchronous failure has disposed its request.
        dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        if (view.IsRunning || view.ReviewProgress.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Stale progress replaced the final result.");
        var review = view.RunAsync("cancel", settings, async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        view.CancelPending();
        DrainUntil(() => review.IsCompleted);
        review.GetAwaiter().GetResult();
        if (view.IsRunning || !view.RetryReview.IsEnabled || view.ReviewProgress.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Cancellation left a pending review.");
        view.ShowWorkspace(path);
        if (view.RetryReview.IsEnabled || view.ReviewScope.Text.Length != 0)
            throw new InvalidOperationException("Retained the previous workspace review.");

        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(2048, 1, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, new byte[8192], 8192);
        var images = new ImageComparisonView(new(new(bitmap, 4096, 2, Reduced: true), new(null)), ImageComparisonMode.SideBySide);
        var scale = (double)typeof(ImageComparisonView).GetProperty("PixelScale",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(images)!;
        var width = scale * 4096 * System.Windows.Media.VisualTreeHelper.GetDpi(images).DpiScaleX;
        if (Math.Abs(width - 2048) > 0.1) throw new InvalidOperationException("Incorrect preview size.");

        var vcs = new VcsView();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var repos = Enumerable.Range(0, 150).Select(i =>
            new VcsRepository(Path.Combine(path, "project-name-" + i), RepositoryKind.Git)).ToArray();
        vcs.RepositoryTabs.ItemsSource = repos;
        vcs.RepositoryBar.Visibility = vcs.Browser.Visibility = Visibility.Visible;
        vcs.Measure(new Size(1100, 650));
        vcs.Arrange(new Rect(0, 0, 1100, 650));
        vcs.UpdateLayout();
        if (vcs.Browser.ActualHeight < 300 || vcs.RepositoryBar.ActualHeight > 132)
            throw new InvalidOperationException("Repository tabs covered the workspace.");
        var many = Enumerable.Range(0, 35000).Select(i => new VcsChange("match" + i, "M", ChangeArea.History)).ToArray();
        typeof(VcsView).GetMethod("ShowFiles", flags)!.Invoke(vcs, [many, false, false]);
        vcs.FileFilter.Text = "match";
        DrainUntil(() => vcs.ChangedFiles.Items.Count == many.Length);
        CheckWorkspaceGuards(path, flags);
        UiText.SetLanguage("en-US");
        if (UiText.Get("确认发送代码差异") != "Confirm sending code changes" || UiText.Get("发送审查") != "Send for review")
            throw new InvalidOperationException("The English send confirmation is incomplete.");
        UiText.SetLanguage("zh-CN");
        app.Shutdown();
    }

    private static void CheckWorkspaceGuards(string path, System.Reflection.BindingFlags flags)
    {
        var session = new DesktopSession(new HostProfile(path));
        var window = new MainWindow(session);
        var vcs = window.Vcs;
        var workspace = new WorkspaceRecord(Guid.NewGuid(), path, DateTimeOffset.Now, WorkspaceAvailability.Available);
        typeof(VcsView).GetField("_workspace", flags)!.SetValue(vcs, workspace);
        VcsRepository[] discovered = [new(Path.Combine(path, "z"), RepositoryKind.Git), new(Path.Combine(path, "a"), RepositoryKind.Git)];
        typeof(VcsView).GetMethod("SetRepositories", flags)!.Invoke(vcs, [discovered, null]);
        Directory.CreateDirectory(Path.Combine(path, $"desktop-repository-sort-{workspace.Id:N}.txt"));
        void Sort(string key) => vcs.RepositorySort.SelectedItem = vcs.RepositorySort.Items.OfType<ComboBoxItem>()
            .Single(item => Equals(item.Tag, key));
        Sort("name-ascending");
        if (!Equals(vcs.RepositoryTabs.Items[0], discovered[1])) throw new InvalidOperationException("Sort failed.");
        Sort("discovery");
        if (!Equals(vcs.RepositoryTabs.Items[0], discovered[0])) throw new InvalidOperationException("Lost discovery order.");

        var writing = typeof(VcsView).GetField("_writing", flags)!;
        writing.SetValue(vcs, true);
        Func<CancellationToken, Task<WorkspaceRecord>> open = _ => throw new InvalidOperationException("Switched during write.");
        var switchTask = (Task)typeof(MainWindow).GetMethod("SwitchWorkspaceAsync", flags)!.Invoke(window, [open])!;
        switchTask.GetAwaiter().GetResult();
        writing.SetValue(vcs, false);
        typeof(MainWindow).GetField("_allowClose", flags)!.SetValue(window, true);
        window.Close();
        Console.WriteLine("PASS: repository order, failed preferences, workspace switch blocked during write");
    }

    private static void DrainUntil(Func<bool> ready)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException("Dispatcher did not settle.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(10);
        }
    }
}
