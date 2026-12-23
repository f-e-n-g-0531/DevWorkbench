using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal enum FileComparisonFormat { Binary, DetectText, Archive, Compressed, Word, Excel, Slides, OpenDocument, Pdf }

internal sealed record FileComparisonRow(string Item, string? Before, string? After)
{
    public string Status => UiText.Get(Before is null ? "新增" : After is null ? "已删除" : "修改");
    public string BeforeText => Before ?? "—";
    public string AfterText => After ?? "—";
}

internal sealed record FileComparisonSide(long Length, string? Hash, byte[] Bytes, string? Error = null)
{
    internal bool Exists => Hash is not null;
    internal string? SizeText => Exists ? UiText.Format("{0:N0} 字节", Length) : Error;
}

internal sealed record FileComparison(FileComparisonFormat Format, FileComparisonSide Before, FileComparisonSide After,
    FileComparisonRow[] Rows, string Notice, VcsPatch? TextPreview = null);

internal static class VcsFileComparison
{
    private const int HexPreviewBytes = 4096;
    private const int StructuredPreviewBytes = 16 * 1024 * 1024;

    internal static bool CanCompareFileContents(VcsChange file) =>
        !file.IsDirectory && !file.IsSubmodule && file.Area != ChangeArea.Conflict;

    internal static FileComparisonFormat? KnownFileComparisonFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".zip" or ".zipx" or ".jar" or ".war" or ".ear" or ".aar" or ".apk" or ".aab" or ".ipa"
            or ".whl" or ".nupkg" or ".snupkg" or ".vsix" or ".epub" or ".xpi" or ".kmz" or ".cbz"
            or ".msix" or ".appx" or ".xps" or ".oxps" => FileComparisonFormat.Archive,
        ".rar" or ".7z" or ".tar" or ".gz" or ".tgz" or ".bz2" or ".tbz2" or ".xz" or ".txz"
            or ".cbr" or ".unitypackage" or ".zst" or ".tzst" or ".lz" or ".tarz" or ".arj" or ".arc" => FileComparisonFormat.Compressed,
        ".docx" or ".docm" or ".dotx" or ".dotm" => FileComparisonFormat.Word,
        ".xlsx" or ".xlsm" or ".xltx" or ".xltm" => FileComparisonFormat.Excel,
        ".pptx" or ".pptm" or ".ppsx" or ".ppsm" or ".potx" or ".potm" => FileComparisonFormat.Slides,
        ".odt" or ".ods" or ".odp" or ".odg" or ".ott" or ".ots" or ".otp" => FileComparisonFormat.OpenDocument,
        ".pdf" => FileComparisonFormat.Pdf,
        ".doc" or ".xls" or ".ppt"
            or ".mp3" or ".wav" or ".flac" or ".ogg" or ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm"
            or ".exe" or ".dll" or ".pdb" or ".so" or ".assetbundle" or ".bin" => FileComparisonFormat.Binary,
        _ => null
    };

    internal static (HistoryFileVersion? Before, HistoryFileVersion? After, bool Working) ComparisonSources(
        VcsRepository repository, VcsChange file, (HistoryFileVersion? Before, HistoryFileVersion? After) history, bool toWorkingTree)
    {
        var (before, after) = history;
        if (file.Area != ChangeArea.History)
        {
            if (file.Status is not ("A" or "?"))
                before = new(repository.Kind == RepositoryKind.Svn ? "BASE" : file.Area == ChangeArea.Staged ? "HEAD" : "",
                    file.OldPath ?? file.Path);
            if (repository.Kind == RepositoryKind.Git && file.Area == ChangeArea.Staged && file.Status != "D")
                after = new("", file.Path);
        }
        return (before, after, file.Status != "D" && (toWorkingTree || file.Area is ChangeArea.Working or ChangeArea.Untracked));
    }

    internal static async Task<FileComparison> ReadFileComparisonAsync(VcsRepository repository, VcsChange file,
        (HistoryFileVersion? Before, HistoryFileVersion? After) history, bool toWorkingTree,
        FileComparisonFormat format, FileComparison? previous, CancellationToken token,
        DiffEncoding encoding = DiffEncoding.Auto, DiffOptions? options = null)
    {
        var (from, to, working) = ComparisonSources(repository, file, history, toWorkingTree);
        var limit = format switch
        {
            FileComparisonFormat.Binary => HexPreviewBytes,
            FileComparisonFormat.DetectText => DecodedTextComparison.Limit,
            _ => StructuredPreviewBytes
        };
        var before = await ReadSideAsync(from, false);
        var after = await ReadSideAsync(to, working);
        if (previous is not null && Matches(before, previous.Before) && Matches(after, previous.After))
            return previous;

        if (before.Error is not null || after.Error is not null)
            return new(FileComparisonFormat.Binary, WithoutBytes(before), WithoutBytes(after), [],
                UiText.Get("读取不完整，无法判断差异。"));
        if (before.Exists && before.Hash == after.Hash)
            return new(format == FileComparisonFormat.DetectText ? FileComparisonFormat.Binary : format,
                WithoutBytes(before), WithoutBytes(after), [], UiText.Get("两侧文件内容完全相同。"));
        if (format == FileComparisonFormat.DetectText)
        {
            var text = DecodedTextComparison.Compare(before, after, encoding, options ?? DiffOptions.Default, token);
            return text is null ? HexComparison(before, after, "") :
                new(format, WithoutBytes(before), WithoutBytes(after), [], "", text);
        }
        if (format != FileComparisonFormat.Binary && Math.Max(before.Length, after.Length) <= StructuredPreviewBytes)
        {
            try
            {
                var rows = StructuredFileComparison.Compare(format, before, after, token);
                return new(format, WithoutBytes(before), WithoutBytes(after), rows, rows.Length == 0
                    ? UiText.Get("文件字节有变化，当前视图中的内容相同。") : "");
            }
            // Parsers expose different exception types for malformed and password-protected documents.
            catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
            {
                return HexComparison(before, after, UiText.Get("无法解析文件结构，已切换到十六进制对比。"));
            }
        }
        return HexComparison(before, after, format == FileComparisonFormat.Binary ? "" :
            UiText.Get("文件超过 16 MiB 的结构预览上限，已切换到十六进制对比。"));

        static bool Matches(FileComparisonSide first, FileComparisonSide second) =>
            first.Hash == second.Hash && first.Error == second.Error;

        async Task<FileComparisonSide> ReadSideAsync(HistoryFileVersion? version, bool local)
        {
            if (!local && version is null)
                return new(0, null, []);
            try
            {
                using var target = new ComparisonStream(limit);
                if (local)
                {
                    await using var input = WorkingFileAccess.OpenWorkingPreview(repository, file.Path);
                    await input.CopyToAsync(target, token);
                }
                else
                    await VcsHistoryFiles.ExportHistoryFileAsync(repository, version!, target, token);
                return target.Complete();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or Win32Exception or System.Xml.XmlException)
            {
                return new(0, null, [], error.Message);
            }
        }
    }

    private static FileComparison HexComparison(FileComparisonSide before, FileComparisonSide after, string notice)
    {
        var left = before.Bytes.AsSpan(0, Math.Min(HexPreviewBytes, before.Bytes.Length));
        var right = after.Bytes.AsSpan(0, Math.Min(HexPreviewBytes, after.Bytes.Length));
        var rows = new List<FileComparisonRow>();
        for (var offset = 0; offset < Math.Max(left.Length, right.Length); offset += 16)
        {
            var oldRow = offset < left.Length ? left.Slice(offset, Math.Min(16, left.Length - offset)) : [];
            var newRow = offset < right.Length ? right.Slice(offset, Math.Min(16, right.Length - offset)) : [];
            if (!oldRow.SequenceEqual(newRow))
                rows.Add(new(offset.ToString("X8", CultureInfo.InvariantCulture), HexLine(oldRow), HexLine(newRow)));
        }
        var range = Math.Max(before.Length, after.Length) <= HexPreviewBytes ? UiText.Get("按字节偏移比较。")
            : rows.Count == 0 ? UiText.Get("前 4 KiB 相同。SHA-256 按完整文件计算。")
            : UiText.Get("按字节偏移比较前 4 KiB。SHA-256 按完整文件计算。");
        return new(FileComparisonFormat.Binary, WithoutBytes(before), WithoutBytes(after), rows.ToArray(),
            string.Join(" ", new[] { notice, range }.Where(message => message.Length != 0)));
    }

    private static string? HexLine(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return null;
        return BitConverter.ToString(bytes.ToArray()).Replace('-', ' ');
    }

    private static FileComparisonSide WithoutBytes(FileComparisonSide side) => side with { Bytes = [] };

    private sealed class ComparisonStream(int limit) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly MemoryStream _prefix = new();
        private long _length;

        internal FileComparisonSide Complete() => new(_length, Convert.ToHexString(_hash.GetHashAndReset()), _prefix.ToArray());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            _length += buffer.Length;
            _prefix.Write(buffer[..Math.Min(buffer.Length, limit - (int)_prefix.Length)]);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
                _prefix.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
