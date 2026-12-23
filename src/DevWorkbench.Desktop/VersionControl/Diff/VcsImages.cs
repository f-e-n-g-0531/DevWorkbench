using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico" or ".dds";

    internal static async Task<ImagePreviewPair> ReadImageComparisonAsync(VcsRepository repository, VcsChange file,
        (HistoryFileVersion? Before, HistoryFileVersion? After) history, bool toWorkingTree,
        ImagePreviewPair? previous, CancellationToken token)
    {
        var (before, after, readWorkingFile) = ComparisonSources(repository, file, history, toWorkingTree);
        string? lfsObjects = null;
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
                var path = working ? file.Path : version!.Path;
                var dds = Path.GetExtension(path).Equals(".dds", StringComparison.OrdinalIgnoreCase);
                var limit = dds ? 64 * 1024 * 1024 : ImagePreviewLimit;
                if (working)
                    await ReadWorkingImageAsync(repository, file.Path, bytes, limit, token);
                else
                    await ExportHistoryFileAsync(repository, version!, bytes, token, previewLimit: limit);

                token.ThrowIfCancellationRequested();
                var lfs = repository.Kind == RepositoryKind.Git ? ParseImagePointer(bytes) : null;
                if (lfs is { } pointer)
                {
                    if (pointer.Size > limit)
                        throw new InvalidDataException(UiText.Format("图片超过 {0} MiB 预览上限。", limit / (1024 * 1024)));
                    if (cached?.Bitmap is not null && pointer.Oid.Equals(cached.Digest, StringComparison.OrdinalIgnoreCase))
                        return cached;
                    lfsObjects ??= await LfsObjectsDirectoryAsync(repository, token);
                    var oid = pointer.Oid;
                    var objectPath = Path.Combine(oid[..2], oid[2..4], oid);
                    bytes.SetLength(0);
                    try
                    {
                        await using var input = OpenPreviewFile(lfsObjects, objectPath);
                        if (input.Length != pointer.Size)
                            throw new InvalidDataException(UiText.Get("本地 Git LFS 图片大小与指针不符。"));
                        await CopyImageAsync(input, bytes, limit, token);
                    }
                    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                    {
                        throw new InvalidDataException(UiText.Format("本地缺少 Git LFS 图片对象 {0}。", oid[..12]), error);
                    }
                }
                var content = bytes.GetBuffer().AsMemory(0, (int)bytes.Length);
                var digest = Convert.ToHexString(SHA256.HashData(content.Span));
                if (lfs is { } expected && !expected.Oid.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(UiText.Get("本地 Git LFS 图片校验失败。"));
                if (cached?.Digest == digest)
                    return cached;
                if (dds || content.Span.StartsWith("DDS "u8))
                    return await DdsPreview.DecodeAsync(content, digest, ImageMaxPreviewEdge, token);
                return DecodeImage(bytes, digest);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or Win32Exception or NotSupportedException or FormatException)
            {
                return new(null, Error: UiText.Format("无法预览图片。{0}", error.Message));
            }
        }
    }

    private static (string Oid, long Size)? ParseImagePointer(MemoryStream bytes)
    {
        if (bytes.Length > 1024) return null;
        var data = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
        if (!data.StartsWith("version https://git-lfs.github.com/spec/v1"u8)) return null;
        var lines = Encoding.ASCII.GetString(data).Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        const string prefix = "oid sha256:";
        if (lines.Length != 3 || lines[0] != "version https://git-lfs.github.com/spec/v1"
            || !lines[1].StartsWith(prefix, StringComparison.Ordinal)
            || lines[1][prefix.Length..] is not { Length: 64 } oid || !oid.All(char.IsAsciiHexDigit)
            || !lines[2].StartsWith("size ", StringComparison.Ordinal)
            || !long.TryParse(lines[2].AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            throw new InvalidDataException(UiText.Get("Git LFS 图片指针无效。"));
        return (oid.ToLowerInvariant(), size);
    }

    private static async Task<string> LfsObjectsDirectoryAsync(VcsRepository repository, CancellationToken token)
    {
        var common = (await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--path-format=absolute", "--git-common-dir")).TrimEnd('\r', '\n');
        var storage = (await RepositoryCommand.CheckedAsync(repository, token, "config", "--path", "--default", "lfs", "--get", "lfs.storage")).TrimEnd('\r', '\n');
        return Path.Combine(Path.GetFullPath(storage, common), "objects");
    }

    private static async Task ReadWorkingImageAsync(VcsRepository repository, string name, Stream output, int limit, CancellationToken token)
    {
        await using var input = OpenWorkingPreview(repository, name);
        await CopyImageAsync(input, output, limit, token);
    }

    private static async Task CopyImageAsync(FileStream input, Stream output, int limit, CancellationToken token)
    {
        if (input.Length > limit)
            throw new InvalidDataException(UiText.Format("图片超过 {0} MiB 预览上限。", limit / (1024 * 1024)));
        var buffer = new byte[32 * 1024];
        while (await input.ReadAsync(buffer, token) is var count && count > 0)
        {
            if (output.Length + count > limit)
                throw new InvalidDataException(UiText.Format("图片超过 {0} MiB 预览上限。", limit / (1024 * 1024)));
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    private static FileStream OpenWorkingPreview(VcsRepository repository, string name) =>
        OpenPreviewFile(repository.Path, name);

    private static FileStream OpenPreviewFile(string directory, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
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
        await _read.RunAsync(token => VcsReader.ReadImageComparisonAsync(repository, file, history,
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
