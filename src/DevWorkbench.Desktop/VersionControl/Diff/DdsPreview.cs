using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace DevWorkbench.Desktop;

internal static class DdsPreview
{
    private const uint PitchFlag = 0x8;
    private const uint FourCcFlag = 0x4;
    private const uint RgbFlag = 0x40;
    private const uint LuminanceFlag = 0x20000;
    private const uint AlphaFlag = 0x2;
    private const uint Dx10 = 0x30315844;

    private readonly record struct ChannelMasks(int Bytes, uint Red, uint Green, uint Blue, uint Alpha);
    private readonly record struct Format(CompressionFormat? Compression, ChannelMasks Channels = default,
        bool Premultiplied = false, bool Opaque = false);

    internal static async Task<ImagePreviewSide> DecodeAsync(ReadOnlyMemory<byte> data, string digest, int edgeLimit, CancellationToken token)
    {
        if (data.Length < 128 || !data.Span.StartsWith("DDS "u8) || U32(data.Span, 4) != 124 || U32(data.Span, 76) != 32)
            throw InvalidTexture();

        var width = Dimension(data.Span, 16);
        var height = Dimension(data.Span, 12);
        var (format, offset) = ReadFormat(data.Span);
        var scale = Math.Min(1.0, (double)edgeLimit / Math.Max(width, height));
        var displayWidth = Math.Max(1, (int)Math.Round(width * scale));
        var displayHeight = Math.Max(1, (int)Math.Round(height * scale));
        var stride = displayWidth * 4;
        var pixels = new byte[stride * displayHeight];

        if (format.Compression is { } compression)
        {
            var blockSize = compression is CompressionFormat.Bc1 or CompressionFormat.Bc1WithAlpha or CompressionFormat.Bc4 ? 8 : 16;
            var blockRowBytes = ((width + 3) / 4) * blockSize;
            if (data.Length - offset < (long)blockRowBytes * ((height + 3) / 4))
                throw InvalidTexture();
            var decoder = new BcDecoder();
            decoder.Options.IsParallel = false;
            // Decode small groups of block rows so a large mip level never allocates a full-size bitmap.
            const int stripeHeight = 32;
            var outputY = 0;
            for (var firstY = 0; firstY < height && outputY < displayHeight; firstY += stripeHeight)
            {
                token.ThrowIfCancellationRequested();
                var endY = Math.Min(firstY + stripeHeight, height);
                if (Sample(outputY, displayHeight, height) >= endY)
                    continue;
                var stripe = data.Slice(offset + (firstY / 4) * blockRowBytes, ((endY - firstY + 3) / 4) * blockRowBytes);
                if (compression.IsHdrFormat())
                {
                    var colors = await decoder.DecodeRawHdrAsync(stripe, compression, width, endY - firstY, token).ConfigureAwait(false);
                    CopyStripe(colors, firstY, endY, color => new ColorRgba32(ToSrgb(color.r), ToSrgb(color.g), ToSrgb(color.b), 255));
                }
                else
                {
                    var colors = await decoder.DecodeRawAsync(stripe, compression, width, endY - firstY, token).ConfigureAwait(false);
                    var monochrome = compression == CompressionFormat.Bc4;
                    CopyStripe(colors, firstY, endY,
                        color => monochrome ? new ColorRgba32(color.r, color.r, color.r, 255) : color);
                }
            }

            void CopyStripe<T>(T[] colors, int firstY, int endY, Func<T, ColorRgba32> toColor)
            {
                for (var y = Sample(outputY, displayHeight, height);
                    outputY < displayHeight && y < endY;
                    outputY++, y = Sample(outputY, displayHeight, height))
                {
                    var row = (y - firstY) * width;
                    for (var x = 0; x < displayWidth; x++)
                    {
                        var color = toColor(colors[row + Sample(x, displayWidth, width)]);
                        WritePixel(pixels.AsSpan(outputY * stride + x * 4, 4), color, format);
                    }
                }
            }
        }
        else
        {
            DecodeUncompressed(data.Span, offset, width, height, format, pixels, displayWidth, displayHeight, token);
        }

        var bitmap = BitmapSource.Create(displayWidth, displayHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return new(bitmap, width, height, digest, Reduced: scale < 1);
    }

    private static (Format Format, int Offset) ReadFormat(ReadOnlySpan<byte> data)
    {
        var flags = U32(data, 80);
        if ((flags & FourCcFlag) == 0)
        {
            var bits = U32(data, 88);
            if (bits is not (8 or 16 or 24 or 32) || (flags & (RgbFlag | LuminanceFlag | AlphaFlag)) == 0)
                throw Unsupported($"{bits} bpp, flags 0x{flags:X}");
            var red = U32(data, 92);
            var green = (flags & LuminanceFlag) != 0 ? red : U32(data, 96);
            var blue = (flags & LuminanceFlag) != 0 ? red : U32(data, 100);
            var alpha = U32(data, 104);
            if ((flags & AlphaFlag) != 0 && (flags & (RgbFlag | LuminanceFlag)) == 0)
                alpha = alpha == 0 ? (uint)((1UL << (int)bits) - 1) : alpha;
            if (red == 0 && green == 0 && blue == 0 && alpha == 0)
                throw InvalidTexture();
            return (new(null, new((int)bits / 8, red, green, blue, alpha)), 128);
        }

        var code = U32(data, 84);
        if (code != Dx10)
        {
            var fourCc = System.Text.Encoding.ASCII.GetString(data.Slice(84, 4));
            var compression = fourCc switch
            {
                "DXT1" => CompressionFormat.Bc1WithAlpha,
                "DXT2" or "DXT3" => CompressionFormat.Bc2,
                "DXT4" or "DXT5" => CompressionFormat.Bc3,
                "ATI1" or "BC4U" => CompressionFormat.Bc4,
                "ATI2" or "BC5U" => CompressionFormat.Bc5,
                _ => throw Unsupported($"FourCC 0x{code:X8}")
            };
            return (new(compression, Premultiplied: fourCc is "DXT2" or "DXT4"), 128);
        }

        if (data.Length < 148 || U32(data, 132) is not (2 or 3 or 4) || U32(data, 140) == 0)
            throw InvalidTexture();
        var dxgi = U32(data, 128);
        var dxgiFormat = dxgi switch
        {
            27 or 28 or 29 => new Format(null, new(4, 0x000000ff, 0x0000ff00, 0x00ff0000, 0xff000000)),
            87 or 90 or 91 => new(null, new(4, 0x00ff0000, 0x0000ff00, 0x000000ff, 0xff000000)),
            88 or 92 or 93 => new(null, new(4, 0x00ff0000, 0x0000ff00, 0x000000ff, 0)),
            85 => new(null, new(2, 0xf800, 0x07e0, 0x001f, 0)),
            86 => new(null, new(2, 0x7c00, 0x03e0, 0x001f, 0x8000)),
            115 => new(null, new(2, 0x0f00, 0x00f0, 0x000f, 0xf000)),
            48 or 49 => new(null, new(2, 255, 65280, 0, 0)),
            60 or 61 => new(null, new(1, 255, 255, 255, 0)),
            65 => new(null, new(1, 0, 0, 0, 255)),
            70 or 71 or 72 => new(CompressionFormat.Bc1WithAlpha),
            73 or 74 or 75 => new(CompressionFormat.Bc2),
            76 or 77 or 78 => new(CompressionFormat.Bc3),
            79 or 80 => new(CompressionFormat.Bc4),
            82 or 83 => new(CompressionFormat.Bc5),
            94 or 95 => new(CompressionFormat.Bc6U),
            96 => new(CompressionFormat.Bc6S),
            97 or 98 or 99 => new(CompressionFormat.Bc7),
            _ => throw Unsupported($"DXGI {dxgi}")
        };
        var alphaMode = U32(data, 144) & 7;
        return (dxgiFormat with { Premultiplied = alphaMode == 2, Opaque = alphaMode == 3 }, 148);
    }

    private static void DecodeUncompressed(ReadOnlySpan<byte> data, int offset, int width, int height, Format format,
        Span<byte> pixels, int displayWidth, int displayHeight, CancellationToken token)
    {
        var channels = format.Channels;
        var packedStride = width * channels.Bytes;
        var pitch = (U32(data, 8) & PitchFlag) != 0 ? U32(data, 20) : (uint)packedStride;
        if (pitch < packedStride || (long)pitch * height > data.Length - offset)
            throw InvalidTexture();
        var alphaOnly = channels.Red == 0 && channels.Green == 0 && channels.Blue == 0 && channels.Alpha != 0;
        for (var y = 0; y < displayHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            var rowOffset = offset + Sample(y, displayHeight, height) * (int)pitch;
            for (var x = 0; x < displayWidth; x++)
            {
                var source = rowOffset + Sample(x, displayWidth, width) * channels.Bytes;
                uint value = 0;
                for (var i = 0; i < channels.Bytes; i++)
                    value |= (uint)data[source + i] << (i * 8);
                var color = new ColorRgba32(
                    Unpack(value, channels.Red, alphaOnly ? (byte)255 : (byte)0),
                    Unpack(value, channels.Green, alphaOnly ? (byte)255 : (byte)0),
                    Unpack(value, channels.Blue, alphaOnly ? (byte)255 : (byte)0),
                    Unpack(value, channels.Alpha, 255));
                WritePixel(pixels.Slice((y * displayWidth + x) * 4, 4), color, format);
            }
        }
    }

    private static byte Unpack(uint value, uint mask, byte fallback)
    {
        if (mask == 0)
            return fallback;
        var shift = BitOperations.TrailingZeroCount(mask);
        var max = mask >> shift;
        return (byte)((255UL * ((value & mask) >> shift) + max / 2) / max);
    }

    private static void WritePixel(Span<byte> pixel, ColorRgba32 color, Format format)
    {
        var alpha = format.Opaque ? (byte)255 : color.a;
        pixel[0] = Straight(color.b);
        pixel[1] = Straight(color.g);
        pixel[2] = Straight(color.r);
        pixel[3] = alpha;

        byte Straight(byte channel) => format.Premultiplied && alpha is > 0 and < 255
            ? (byte)Math.Min(255, (channel * 255 + alpha / 2) / alpha) : channel;
    }

    private static byte ToSrgb(float linear)
    {
        if (!(linear > 0))
            return 0;
        if (linear >= 1)
            return 255;
        var srgb = linear <= .0031308f ? 12.92f * linear : 1.055f * MathF.Pow(linear, 1 / 2.4f) - .055f;
        return (byte)MathF.Round(255 * srgb);
    }

    private static int Sample(int pixel, int display, int source) => pixel * source / display;

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static int Dimension(ReadOnlySpan<byte> header, int offset)
    {
        var value = U32(header, offset);
        return value is > 0 and <= 16384 ? (int)value : throw InvalidTexture();
    }

    private static InvalidDataException InvalidTexture() => new(UiText.Get("DDS 标头或纹理数据不完整。"));

    private static NotSupportedException Unsupported(string format) => new(UiText.Format("暂不支持此 DDS 像素格式（{0}）。", format));
}
