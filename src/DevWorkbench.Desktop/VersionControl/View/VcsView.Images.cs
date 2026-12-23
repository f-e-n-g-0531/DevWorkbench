using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private ImagePreviewPair? _imagePreview;

    private async Task LoadImagePreviewAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        string? parent, RevisionPair? pair, string comparison, bool keepPreview, bool moved)
    {
        keepPreview = keepPreview && _imagePreview is not null && _diffFileLabel == file.Label
            && (moved || _diffComparison == comparison);

        if (!keepPreview)
        {
            ResetDiff(UiText.Get("正在读取图片…"));
            FilesList(file).ScrollIntoView(file);
            SetDiffTitle(file);
        }
        SelectImageSurface(true);
        _diffComparison = comparison;
        var history = file.Area == ChangeArea.History ? HistoryFileVersions(repository, file, commit, parent, pair) : default;
        var previous = _imagePreview;
        await _read.RunAsync(token => VcsImages.ReadImageComparisonAsync(repository, file, history,
            pair?.ToWorkingTree == true, previous, token), images =>
        {
            DiffStatus.Text = comparison;
            DiffStatus.ToolTip = null;
            if (ReferenceEquals(_imagePreview, images))
                return;
            _imagePreview = images;
            RenderImagePreview();
            UpdateDiffFocusButton();
        }, message =>
        {
            if (moved)
                ResetDiff(message);
            else if (keepPreview)
                DiffStatus.ToolTip = message;
            else
                DiffStatus.Text = message;
        }, defer: !keepPreview && IsRapidSelection(ref _lastFileRead));
    }

    private void SelectImageSurface(bool visible)
    {
        ImagePreviewHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        UpdateFileComparisonSurface();
    }

    private void ClearImagePreview()
    {
        _imagePreview = null;
        if (ImagePreviewHost.Content is ImageComparisonView view)
            view.CancelAnalysis();
        ImagePreviewHost.Content = null;
        ImageMode.Visibility = Visibility.Collapsed;
        SelectImageSurface(false);
    }

    private void ChangeImageMode(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => RenderImagePreview();

    private void RenderImagePreview()
    {
        if (_imagePreview is not { } images)
            return;

        var both = images.Before.Bitmap is not null && images.After.Bitmap is not null;
        ImageMode.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        var mode = both ? (ImageComparisonMode)Math.Max(0, ImageMode.SelectedIndex) : ImageComparisonMode.SideBySide;
        if (ImagePreviewHost.Content is ImageComparisonView view)
            view.Show(images, mode);
        else
            ImagePreviewHost.Content = new ImageComparisonView(images, mode);
    }
}
