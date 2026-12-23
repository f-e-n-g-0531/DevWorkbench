using System.Text;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace DevWorkbench.Desktop;

internal partial class CodeReportReader : UserControl
{
    private readonly List<int> _offsets = [];
    private string _source = "";
    private int _page;

    public static readonly DependencyProperty HintProperty =
        DependencyProperty.Register(nameof(Hint), typeof(string), typeof(CodeReportReader));

    public string? Hint
    {
        get => (string?)GetValue(HintProperty);
        set => SetValue(HintProperty, value);
    }

    public CodeReportReader() => InitializeComponent();

    internal void ShowReport(string markdown, bool raw = false)
    {
        _source = markdown;
        _offsets.Clear();
        _offsets.Add(0);
        var limit = raw ? 80000 : 18000;
        while (_offsets[^1] < markdown.Length)
        {
            var start = _offsets[^1];
            var end = Math.Min(start + limit, markdown.Length);
            if (end < markdown.Length)
            {
                var newline = markdown.LastIndexOf('\n', end - 1, end - start);
                if (newline >= start)
                    end = newline + 1;
                else if (char.IsLowSurrogate(markdown[end]) || markdown[end - 1] == '\r')
                    end--;
            }
            _offsets.Add(end);
        }
        EmptyState.Visibility = markdown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Raw.Visibility = raw && markdown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Formatted.Visibility = !raw && markdown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Pages.Visibility = _offsets.Count > 2 ? Visibility.Visible : Visibility.Collapsed;
        Raw.Clear();
        Formatted.Document.Blocks.Clear();
        if (markdown.Length > 0)
            ShowPage(0);
    }

    private void PreviousPage(object sender, RoutedEventArgs e) => ShowPage(_page - 1);
    private void NextPage(object sender, RoutedEventArgs e) => ShowPage(_page + 1);

    private void ShowPage(int page)
    {
        _page = page;
        Previous.IsEnabled = page > 0;
        Next.IsEnabled = page + 2 < _offsets.Count;
        Position.Text = $"{page + 1} / {_offsets.Count - 1}";
        var content = _source[_offsets[page].._offsets[page + 1]];
        if (Raw.Visibility == Visibility.Visible)
        {
            Raw.Text = content;
            Raw.ScrollToHome();
            return;
        }
        var document = new FlowDocument
        {
            PagePadding = new Thickness(18, 12, 18, 16), FontFamily = FontFamily, FontSize = 14,
            LineHeight = 22, TextAlignment = TextAlignment.Left
        };
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 7) };
            var level = line.StartsWith("### ") ? 3 : line.StartsWith("## ") ? 2 : line.StartsWith("# ") ? 1 : 0;
            if (level > 0)
            {
                paragraph.Margin = new Thickness(0, level == 1 ? 0 : 10, 0, 6);
                paragraph.FontSize = level == 1 ? 19 : level == 2 ? 16 : 14;
                paragraph.FontWeight = FontWeights.SemiBold;
                line = line[(level + 1)..];
            }
            else if (line.StartsWith("- **") && line.IndexOf("**", 4, StringComparison.Ordinal) is var stop && stop > 4)
            {
                var label = new Run(WebUtility.HtmlDecode(line[4..stop]) + "   ") { FontWeight = FontWeights.SemiBold };
                label.SetResourceReference(TextElement.ForegroundProperty, "WorkbenchAccent");
                paragraph.Inlines.Add(label);
                line = line[(stop + 2)..].TrimStart();
            }
            else if (line.StartsWith("- "))
                line = "•  " + line[2..];
            paragraph.Inlines.Add(new Run(WebUtility.HtmlDecode(line)));
            document.Blocks.Add(paragraph);
        }
        Formatted.Document = document;
        Formatted.ScrollToHome();
    }

    internal static async Task<string> SaveMarkdownAsync(Window owner, string markdown, string fileName)
    {
        var dialog = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.SaveFile)
        {
            Filter = UiText.Get("Markdown 文件 (*.md)|*.md"),
            DefaultExt = ".md",
            FileName = fileName
        };
        if (dialog.ShowDialog(owner) != true)
            return "";
        try
        {
            await AtomicExport.WriteAsync(dialog.FileName, path => File.WriteAllTextAsync(path, markdown, Encoding.UTF8));
            return UiText.Format("已导出 {0}", Path.GetFileName(dialog.FileName));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return UiText.Format("无法导出报告。{0}", error.Message);
        }
    }
}
