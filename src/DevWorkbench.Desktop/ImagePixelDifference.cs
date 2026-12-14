using System.Buffers.Binary;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DevWorkbench.Desktop;

internal sealed record ImagePixelDifference(BitmapSource Bitmap, int Changed, Rect Bounds, bool Sampled)
{
    private const int MaxEdge = 2048;

    internal static ImagePixelDifference Create(ImagePreviewPair pair, CancellationToken token)
    {
        var before = new PixelReader(pair.Before);
        var after = new PixelReader(pair.After);
        var width = Math.Max(pair.Before.Width, pair.After.Width);
        var height = Math.Max(pair.Before.Height, pair.After.Height);
        var scale = Math.Min(1d, (double)MaxEdge / Math.Max(width, height));
        var previewWidth = Math.Max(1, (int)Math.Round(width * scale));
        var previewHeight = Math.Max(1, (int)Math.Round(height * scale));
        var pixels = new byte[previewWidth * previewHeight * 4];
        var changed = 0;
        var minX = previewWidth;
        var minY = previewHeight;
        var maxX = -1;
        var maxY = -1;
        for (var y = 0; y < previewHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            var sourceY = (int)((long)y * height / previewHeight);
            for (var x = 0; x < previewWidth; x++)
            {
                var sourceX = (int)((long)x * width / previewWidth);
                var hasLeft = before.TryRead(sourceX, sourceY, out var left);
                var hasRight = after.TryRead(sourceX, sourceY, out var right);
                var i = (y * previewWidth + x) * 4;
                if (hasLeft != hasRight || left != right)
                {
                    changed++;
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                    pixels[i] = 139;
                    pixels[i + 1] = 77;
                    pixels[i + 2] = 239;
                    pixels[i + 3] = 255;
                }
                else if (right != 0)
                {
                    var red = (byte)(right >> 16);
                    var green = (byte)(right >> 8);
                    var blue = (byte)right;
                    var gray = (byte)(36 + (red * 54 + green * 183 + blue * 19) / 768);
                    pixels[i] = pixels[i + 1] = pixels[i + 2] = gray;
                    pixels[i + 3] = (byte)(right >> 24);
                }
            }
        }

        var bitmap = BitmapSource.Create(previewWidth, previewHeight, 96, 96, PixelFormats.Bgra32,
            null, pixels, previewWidth * 4);
        bitmap.Freeze();
        var bounds = changed == 0 ? Rect.Empty : new Rect(
            (double)minX * width / previewWidth, (double)minY * height / previewHeight,
            (double)(maxX + 1 - minX) * width / previewWidth, (double)(maxY + 1 - minY) * height / previewHeight);
        return new(bitmap, changed, bounds, scale < 1 || pair.Before.Reduced || pair.After.Reduced);
    }

    private sealed class PixelReader
    {
        private readonly BitmapSource _bitmap;
        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _pixels;

        internal PixelReader(ImagePreviewSide side)
        {
            _bitmap = side.Bitmap!.Format == PixelFormats.Bgra32 ? side.Bitmap
                : new FormatConvertedBitmap(side.Bitmap, PixelFormats.Bgra32, null, 0);
            _width = side.Width;
            _height = side.Height;
            _pixels = new byte[_bitmap.PixelWidth * _bitmap.PixelHeight * 4];
            _bitmap.CopyPixels(_pixels, _bitmap.PixelWidth * 4, 0);
        }

        internal bool TryRead(int x, int y, out uint color)
        {
            color = default;
            if (x >= _width || y >= _height)
                return false;
            var px = (int)((long)x * _bitmap.PixelWidth / _width);
            var py = (int)((long)y * _bitmap.PixelHeight / _height);
            var index = (py * _bitmap.PixelWidth + px) * 4;
            if (_pixels[index + 3] != 0)
                color = BinaryPrimitives.ReadUInt32LittleEndian(_pixels.AsSpan(index, 4));
            return true;
        }
    }
}
