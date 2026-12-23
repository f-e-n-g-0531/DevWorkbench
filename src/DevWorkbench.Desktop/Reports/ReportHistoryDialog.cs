using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed class ReportHistoryDialog : WorkbenchDialog
{
    internal ReportHistoryDialog(FileInfo[] files)
    {
        Title = UiText.Get("报告历史");
        Width = 780;
        Height = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var content = new DockPanel { Margin = new Thickness(14) };
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(toolbar, Dock.Top);
        content.Children.Add(toolbar);
        var save = new Button { Content = UiText.Get("另存为…"), Margin = new Thickness(8, 0, 0, 0), MinWidth = 92 };
        DockPanel.SetDock(save, Dock.Right);
        toolbar.Children.Add(save);
        var reports = new ComboBox { ItemsSource = files.Select(file => file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")) };
        toolbar.Children.Add(reports);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        DockPanel.SetDock(status, Dock.Bottom);
        content.Children.Add(status);
        var preview = new CodeReportReader();
        content.Children.Add(preview);
        string markdown = "";
        save.Click += async (_, _) =>
        {
            if (reports.SelectedIndex < 0 || markdown.Length == 0) return;
            var selected = files[reports.SelectedIndex];
            save.IsEnabled = reports.IsEnabled = false;
            try
            {
                status.Text = await CodeReportReader.SaveMarkdownAsync(this, markdown, $"release-report-{selected.LastWriteTime:yyyyMMdd-HHmmssfff}.md");
            }
            finally { save.IsEnabled = reports.IsEnabled = true; }
        };
        reports.SelectionChanged += (_, _) =>
        {
            save.IsEnabled = false;
            markdown = "";
            status.Text = "";
            if (reports.SelectedIndex < 0)
                return;
            try
            {
                var selected = files[reports.SelectedIndex];
                markdown = WorkspaceCodeReports.Read(selected);
                preview.ShowReport(markdown);
                save.IsEnabled = markdown.Length > 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                preview.ShowReport(error.Message, raw: true);
            }
        };
        reports.SelectedIndex = 0;
        Content = content;
    }
}
