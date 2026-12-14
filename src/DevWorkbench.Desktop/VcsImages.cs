using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record ImagePreviewSide(BitmapSource? Bitmap, int Width = 0, int Height = 0,
    string? Digest = null, string? Error = null, bool Reduced = false);

internal sealed record ImagePreviewPair(ImagePreviewSide Before, ImagePreviewSide After);

internal static partial class VcsReader
{
    private const int ImagePreviewLimit = 12 * 1024 * 1024;
    private const int ImageMaxPreviewEdge = 2048;

    internal static bool CanPreviewImage(VcsChange file) =>
        !file.IsDirectory && !file.IsSubmodule && file.Area != ChangeArea.Conflict
        && (IsImage(file.Path) || file.OldPath is { } oldPath && IsImage(oldPath));

    private static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico";

    internal static async Task<ImagePreviewPair> ReadImageComparisonAsync(VcsRepository repository, VcsChange file,
        (HistoryFileVersion? Before, HistoryFileVersion? After) history, bool toWorkingTree,
        ImagePreviewPair? previous, CancellationToken token)
    {
        var (before, after, readWorkingFile) = ComparisonSources(repository, file, history, toWorkingTree);
        var left = await ReadSideAsync(before, false, previous?.Before);
        var right = await ReadSideAsync(after, readWorkingFile, previous?.After);
        return previous is not null && left == previous.Before && right == previous.After ? previous : new(left, right);

        async Task<ImagePreviewSide> ReadSideAsync(HistoryFileVersion? version, bool working, ImagePreviewSide? cached)
        {
            if (version is null && !working)
                return cached is { Bitmap: null, Error: null } ? cached : new(null);

            try
            {
                using var bytes = new MemoryStream();
                if (working)
                    await ReadWorkingImageAsync(repository, file.Path, bytes, token);
                else
                    await ExportHistoryFileAsync(repository, version!, bytes, token, previewLimit: ImagePreviewLimit);

                token.ThrowIfCancellationRequested();
                var digest = Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
                if (cached?.Digest == digest)
                    return cached;
                return DecodeImage(bytes, digest);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or Win32Exception or NotSupportedException or FormatException)
            {
                return new(null, Error: UiText.Format("无法预览图片。{0}", error.Message));
            }
        }
    }

    private static async Task ReadWorkingImageAsync(VcsRepository repository, string name, Stream output, CancellationToken token)
    {
        await using var input = OpenWorkingPreview(repository, name);
        if (input.Length > ImagePreviewLimit)
            throw new InvalidDataException(UiText.Get("图片超过 12 MiB 预览上限。"));
        var buffer = new byte[32 * 1024];
        while (await input.ReadAsync(buffer, token) is var count && count > 0)
        {
            if (output.Length + count > ImagePreviewLimit)
                throw new InvalidDataException(UiText.Get("图片超过 12 MiB 预览上限。"));
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    private static FileStream OpenWorkingPreview(VcsRepository repository, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var path = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            throw new InvalidDataException(UiText.Get("路径不在当前工作目录内。"));
        for (var candidate = path; !candidate.Equals(root, StringComparison.OrdinalIgnoreCase); candidate = Path.GetDirectoryName(candidate)!)
            if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(UiText.Get("此路径包含链接，无法预览正文。"));
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static ImagePreviewSide DecodeImage(MemoryStream bytes, string digest)
    {
        bytes.Position = 0;
        var decoder = BitmapDecoder.Create(bytes, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.Count == 0)
            throw new InvalidDataException(UiText.Get("图片没有可预览的画面。"));
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        var reduce = Math.Max(width, height) > ImageMaxPreviewEdge;
        bytes.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (reduce)
        {
            if (width >= height)
                image.DecodePixelWidth = ImageMaxPreviewEdge;
            else
                image.DecodePixelHeight = ImageMaxPreviewEdge;
        }
        image.StreamSource = bytes;
        image.EndInit();
        image.Freeze();
        return new(image, width, height, digest, Reduced: reduce);
    }
}

public partial class VcsView
{
    private ImagePreviewPair? _imagePreview;

    private async Task LoadImagePreviewAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        string? parent, RevisionPair? pair, string comparison, bool keepPreview)
    {
        keepPreview = keepPreview && _imagePreview is not null && DiffTitle.Text == file.Label
            && _diffComparison == comparison;

        if (!keepPreview)
        {
            ResetDiff(UiText.Get("正在读取图片…"));
            FilesList(file).ScrollIntoView(file);
            DiffTitle.Text = file.Label;
        }
        SelectImageSurface(true);
        _diffComparison = comparison;
        var history = file.Area == ChangeArea.History ? HistoryFileVersions(repository, file, commit, parent, pair) : default;
        var previous = _imagePreview;
        await RunAsync(token => VcsReader.ReadImageComparisonAsync(repository, file, history,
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
            if (keepPreview)
                DiffStatus.ToolTip = message;
            else
                DiffStatus.Text = message;
        });
    }

    private void SelectImageSurface(bool visible)
    {
        ImagePreviewHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        UpdateFileComparisonSurface();
    }

    private void ClearImagePreview()
    {
        _imagePreview = null;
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
        ImagePreviewHost.Content = new ImageComparisonView(images, both && ImageMode.SelectedIndex == 1);
    }
}
