using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private FileComparison? _fileComparison;

    private void ShowFileComparison(FileComparison result, string scope)
    {
        var label = result.Format switch
        {
            FileComparisonFormat.Slides => "PowerPoint 幻灯片对比",
            FileComparisonFormat.OpenDocument => "OpenDocument 正文对比",
            FileComparisonFormat.Pdf => "PDF 逐页文本对比",
            FileComparisonFormat.Archive or FileComparisonFormat.Compressed => "压缩包对比",
            FileComparisonFormat.Word => "Word 正文对比",
            FileComparisonFormat.Excel => "Excel 单元格对比",
            _ => "十六进制对比"
        };
        DiffStatus.SetText(() => $"{scope} · {UiText.Get(label)}");
        if (!ReferenceEquals(_fileComparison, result))
        {
            _fileComparison = result;
            FileComparisonHost.Content = BuildFileComparisonView(result);
        }
        FileComparisonHost.Visibility = Visibility.Visible;
        UpdateFileComparisonSurface();
    }

    private void ClearFileComparison()
    {
        _fileComparison = null;
        FileComparisonHost.Visibility = Visibility.Collapsed;
        FileComparisonHost.Content = null;
        UpdateFileComparisonSurface();
    }

    private void UpdateFileComparisonSurface()
    {
        var showText = ImagePreviewHost.Visibility != Visibility.Visible && FileComparisonHost.Visibility != Visibility.Visible;
        DiffTextSurface.Visibility = EncodingChoice.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiffFocusButton();
    }

    private static DockPanel BuildFileComparisonView(FileComparison result)
    {
        var panel = new DockPanel { Margin = new Thickness(10) };
        var metadata = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        metadata.ColumnDefinitions.Add(new());
        metadata.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        metadata.ColumnDefinitions.Add(new());
        metadata.Children.Add(Metadata("之前", result.Before));
        var after = Metadata("之后", result.After);
        Grid.SetColumn(after, 2);
        metadata.Children.Add(after);
        DockPanel.SetDock(metadata, Dock.Top);
        panel.Children.Add(metadata);

        if (result.Notice.Length != 0)
        {
            var notice = new TextBlock { Text = result.Notice, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            notice.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
            DockPanel.SetDock(notice, Dock.Top);
            panel.Children.Add(notice);
        }

        var table = new DataGrid
        {
            ItemsSource = result.Rows,
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            CanUserSortColumns = false, CanUserReorderColumns = false, EnableRowVirtualization = true,
            SelectionMode = DataGridSelectionMode.Extended,
            ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader,
            HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.None
        };
        VirtualizingPanel.SetVirtualizationMode(table, VirtualizationMode.Recycling);
        AutomationProperties.SetName(table, UiText.Get("文件差异"));
        var binary = result.Format == FileComparisonFormat.Binary;
        table.Columns.Add(Column("状态", nameof(FileComparisonRow.Status), new DataGridLength(68), false));
        var itemColumn = Column(binary ? "字节偏移" : "对比项", nameof(FileComparisonRow.Item), new DataGridLength(110), binary);
        var beforeColumn = Column("之前", nameof(FileComparisonRow.BeforeText), new DataGridLength(180), binary);
        var afterColumn = Column("之后", nameof(FileComparisonRow.AfterText), new DataGridLength(180), binary);
        table.Columns.Add(itemColumn);
        table.Columns.Add(beforeColumn);
        table.Columns.Add(afterColumn);
        table.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged)
                return;
            var available = args.NewSize.Width - table.Columns[0].ActualWidth - SystemParameters.VerticalScrollBarWidth;
            var itemWidth = binary ? 88 : Math.Clamp(available * .23, 110, 250);
            var sideWidth = Math.Max(132, (available - itemWidth) / 2);
            itemColumn.Width = new DataGridLength(itemWidth);
            beforeColumn.Width = afterColumn.Width = new DataGridLength(sideWidth);
        };
        if (result.Rows.Length > 0)
            panel.Children.Add(table);
        return panel;
    }

    private static Border Metadata(string caption, FileComparisonSide side)
    {
        var details = new StackPanel();
        var heading = new TextBlock { FontWeight = FontWeights.SemiBold };
        heading.SetText(() => UiText.Get(caption));
        details.Children.Add(heading);
        var size = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
        size.SetText(() => side.SizeText ?? UiText.Get("此侧没有文件"));
        details.Children.Add(size);
        if (side.Hash is { } hash)
        {
            var box = new TextBox
            {
                Text = $"SHA-256 {hash}", IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"), FontSize = 11, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0)
            };
            AutomationProperties.SetName(box, $"{UiText.Get(caption)} SHA-256");
            details.Children.Add(box);
        }
        var card = new Border { Child = details, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(4) };
        card.SetResourceReference(Border.BackgroundProperty, "WorkbenchSidebar");
        return card;
    }

    private static DataGridTextColumn Column(string title, string property, DataGridLength width, bool monospace)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(5, 4, 5, 4)));
        if (monospace)
            style.Setters.Add(new Setter(TextBlock.FontFamilyProperty, new FontFamily("Consolas")));
        var column = new DataGridTextColumn { Binding = new Binding(property), Width = width, ElementStyle = style };
        BindingOperations.SetBinding(column, DataGridColumn.HeaderProperty, UiText.Bind(() => UiText.Get(title)));
        return column;
    }
}
