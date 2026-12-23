using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using System.Security.Cryptography;
using SharpCompress.Archives;
using SharpCompress.Readers;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DevWorkbench.Desktop;

internal static class StructuredFileComparison
{
    private const int MaxItems = 30_000;
    private const long MaxExpandedBytes = 24 * 1024 * 1024;
    private const int MaxCellText = 32_767;

    internal static FileComparisonRow[] Compare(FileComparisonFormat format, FileComparisonSide before,
        FileComparisonSide after, CancellationToken token)
    {
        if (format is FileComparisonFormat.Word or FileComparisonFormat.OpenDocument)
        {
            Func<ZipArchive, string[]> extract = format == FileComparisonFormat.Word ? WordParagraphs : OpenDocumentParagraphs;
            return CompareParagraphs(Read(before, extract) ?? [], Read(after, extract) ?? [], token);
        }

        Dictionary<string, string> Items(FileComparisonSide side)
        {
            if (!side.Exists) return new(StringComparer.Ordinal);
            token.ThrowIfCancellationRequested();
            return format switch
            {
                FileComparisonFormat.Pdf => PdfPages(side.Bytes, token),
                FileComparisonFormat.Compressed => CompressedEntries(side.Bytes, token),
                FileComparisonFormat.Slides => Read(side, zip => Slides(zip, token))!,
                FileComparisonFormat.Excel => Read(side, zip => ExcelCells(zip, token))!,
                FileComparisonFormat.Archive => Read(side, zip => ArchiveEntries(zip, token))!,
                _ => throw new NotSupportedException()
            };
        }
        var left = Items(before);
        var right = Items(after);
        var rows = new List<FileComparisonRow>();
        foreach (var key in left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var oldValue = left.GetValueOrDefault(key);
            var newValue = right.GetValueOrDefault(key);
            if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                rows.Add(new(key, oldValue, newValue));
        }
        return rows.ToArray();

        T? Read<T>(FileComparisonSide side, Func<ZipArchive, T> extract) where T : class
        {
            if (!side.Exists)
                return null;
            token.ThrowIfCancellationRequested();
            using var data = new MemoryStream(side.Bytes, writable: false);
            using var archive = new ZipArchive(data);
            if (archive.Entries.Count > MaxItems)
                throw new InvalidDataException();
            return extract(archive);
        }
    }

    private static Dictionary<string, string> ArchiveEntries(ZipArchive archive, CancellationToken token)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries.OrderBy(entry => entry.FullName, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var value = entry.Name.Length == 0 ? UiText.Get("目录") :
                $"{UiText.Format("{0:N0} 字节", entry.Length)} · CRC32 {entry.Crc32:X8}";
            if (!entries.TryAdd(entry.FullName, value))
                throw new InvalidDataException();
        }
        return entries;
    }

    private static Dictionary<string, string> CompressedEntries(byte[] bytes, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes, writable: false);

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        long remaining = MaxExpandedBytes;
        var buffer = new byte[64 * 1024];
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c]))
        {
            using var archive = ArchiveFactory.OpenArchive(stream);
            foreach (var entry in archive.Entries)
                Add(entry, () => entry.OpenEntryStream());
        }
        else
        {
            IReader reader;
            try { reader = ReaderFactory.OpenReader(stream); }
            catch (SharpCompress.Common.InvalidFormatException)
            {
                // A single compressed stream may not contain a TAR archive.
                using var source = new MemoryStream(bytes, writable: false);
                using Stream decoded = bytes.AsSpan().StartsWith("BZh"u8)
                    ? SharpCompress.Compressors.BZip2.BZip2Stream.Create(source,
                        SharpCompress.Compressors.CompressionMode.Decompress, decompressConcatenated: true)
                    : bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xfd, 0x37, 0x7a, 0x58, 0x5a, 0])
                        ? new SharpCompress.Compressors.Xz.XZStream(source) : throw new InvalidDataException();
                entries.Add(UiText.Get("压缩内容"), Digest(decoded));
                return entries;
            }
            using (reader)
            {
                while (reader.MoveToNextEntry())
                    Add(reader.Entry, () => reader.OpenEntryStream());
            }
        }
        return entries;

        void Add(SharpCompress.Common.IEntry entry, Func<Stream> open)
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count >= MaxItems || entry.IsEncrypted)
                throw new InvalidDataException();
            var name = string.IsNullOrEmpty(entry.Key) ? UiText.Get("压缩内容") : entry.Key;
            string value;
            if (entry.IsDirectory)
                value = UiText.Get("目录");
            else if (entry.LinkTarget is { Length: > 0 } link)
                value = "→ " + link;
            else
            {
                if (entry.Size > remaining) throw new InvalidDataException();
                using var input = open();
                value = Digest(input);
            }
            if (!entries.TryAdd(name, value)) throw new InvalidDataException();
        }

        string Digest(Stream input)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long length = 0;
            while (input.Read(buffer) is var count && count > 0)
            {
                token.ThrowIfCancellationRequested();
                remaining -= count;
                if (remaining < 0) throw new InvalidDataException();
                hash.AppendData(buffer, 0, count);
                length += count;
            }
            return $"{UiText.Format("{0:N0} 字节", length)} · SHA-256 {Convert.ToHexString(hash.GetHashAndReset())}";
        }
    }

    private static Dictionary<string, string> PdfPages(byte[] bytes, CancellationToken token)
    {
        using var pdf = PdfDocument.Open(bytes);
        if (pdf.NumberOfPages > MaxItems) throw new InvalidDataException();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        long remaining = MaxExpandedBytes;
        foreach (var page in pdf.GetPages())
        {
            token.ThrowIfCancellationRequested();
            var text = ContentOrderTextExtractor.GetText(page);
            remaining -= text.Length;
            if (remaining < 0) throw new InvalidDataException();
            result.Add(UiText.Format("第 {0} 页", page.Number), text);
        }
        return result;
    }

    private static string[] OpenDocumentParagraphs(ZipArchive archive)
    {
        XNamespace text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        XNamespace office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
        var body = new OfficePackage(archive).Read("content.xml").Root?.Element(office + "body")
            ?? throw new InvalidDataException();
        var remaining = 2 * 1024 * 1024;
        return body.Descendants().Where(node => node.Name == text + "p" || node.Name == text + "h")
            .Take(MaxItems + 1).Select(Paragraph).ToArray();

        string Paragraph(XElement paragraph)
        {
            var value = new System.Text.StringBuilder();
            foreach (var node in paragraph.DescendantNodes())
            {
                if (node is XElement space && space.Name == text + "s")
                {
                    if (!int.TryParse((string?)space.Attribute(text + "c") ?? "1", out var count)
                        || count < 1 || count > remaining) throw new InvalidDataException();
                    value.Append(' ', count);
                    remaining -= count;
                    continue;
                }
                var part = node is XText literal ? literal.Value
                    : node is XElement element && element.Name == text + "tab" ? "\t"
                    : node is XElement line && line.Name == text + "line-break" ? "\n" : "";
                if (part.Length > remaining) throw new InvalidDataException();
                value.Append(part);
                remaining -= part.Length;
            }
            return value.ToString();
        }
    }

    private static Dictionary<string, string> Slides(ZipArchive archive, CancellationToken token)
    {
        var package = new OfficePackage(archive);
        var presentation = package.Read("ppt/presentation.xml").Root ?? throw new InvalidDataException();
        var links = package.Read("ppt/_rels/presentation.xml.rels").Root ?? throw new InvalidDataException();
        var targets = links.Elements().Where(e => (string?)e.Attribute("TargetMode") != "External"
                && ((string?)e.Attribute("Type"))?.EndsWith("/slide", StringComparison.Ordinal) == true)
            .ToDictionary(e => (string?)e.Attribute("Id") ?? throw new InvalidDataException(),
                e => (string?)e.Attribute("Target") ?? throw new InvalidDataException(), StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var slide in presentation.Descendants(presentation.Name.Namespace + "sldId"))
        {
            token.ThrowIfCancellationRequested();
            var id = slide.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.Namespace != XNamespace.None)?.Value;
            if (id is null || !targets.TryGetValue(id, out var target) || ++index > MaxItems)
                throw new InvalidDataException();
            var path = target.StartsWith('/') ? target[1..] : "ppt/" + target;
            var doc = package.Read(path);
            var paragraphs = doc.Descendants().Where(e => e.Name.LocalName == "p").Select(p =>
                string.Concat(p.Descendants().Where(element => element.Name.LocalName == "t").Select(t => t.Value)));
            result.Add(UiText.Format("幻灯片 {0}", index), string.Join('\n', paragraphs));
        }
        return result;
    }

    private static string[] WordParagraphs(ZipArchive archive)
    {
        var package = new OfficePackage(archive);
        var document = package.Read("word/document.xml");
        var body = document.Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "body")
            ?? throw new InvalidDataException();
        var word = body.Name.Namespace;
        return body.Descendants(word + "p").Take(MaxItems + 1).Select(paragraph => string.Concat(paragraph
            .Descendants().Where(element => element.Ancestors(word + "p").First() == paragraph)
            .Select(element => element.Name == word + "t" ? element.Value
                : element.Name == word + "tab" ? "\t"
                : element.Name == word + "br" || element.Name == word + "cr" ? "\n" : ""))).ToArray();
    }

    private static FileComparisonRow[] CompareParagraphs(string[] before, string[] after, CancellationToken token)
    {
        if (Math.Max(before.Length, after.Length) > MaxItems)
            throw new InvalidDataException();
        var first = 0;
        var left = before.Length;
        var right = after.Length;
        while (first < Math.Min(left, right) && before[first] == after[first])
            first++;
        while (left > first && right > first && before[left - 1] == after[right - 1])
        {
            left--;
            right--;
        }
        var rows = new List<FileComparisonRow>();
        var oldStart = first;
        var newStart = first;
        var oldCount = left - first;
        var newCount = right - first;
        if (oldCount > 0 && newCount > 0 && (long)oldCount * newCount <= 1_000_000)
        {
            var matches = new int[oldCount + 1, newCount + 1];
            for (var a = oldCount - 1; a >= 0; a--)
            {
                token.ThrowIfCancellationRequested();
                for (var b = newCount - 1; b >= 0; b--)
                    matches[a, b] = before[first + a] == after[first + b]
                        ? matches[a + 1, b + 1] + 1 : Math.Max(matches[a + 1, b], matches[a, b + 1]);
            }
            for (int a = 0, b = 0; a < oldCount && b < newCount;)
            {
                if (before[first + a] == after[first + b])
                {
                    AddChangedParagraphs(first + a, first + b);
                    oldStart = first + ++a;
                    newStart = first + ++b;
                }
                else if (matches[a + 1, b] >= matches[a, b + 1])
                    a++;
                else
                    b++;
            }
        }
        AddChangedParagraphs(left, right);
        return rows.ToArray();

        void AddChangedParagraphs(int oldEnd, int newEnd)
        {
            for (int a = oldStart, b = newStart; a < oldEnd || b < newEnd; a++, b++)
            {
                token.ThrowIfCancellationRequested();
                var oldValue = a < oldEnd ? before[a] : null;
                var newValue = b < newEnd ? after[b] : null;
                if (oldValue == newValue)
                    continue;
                var position = oldValue is not null && newValue is not null && a != b
                    ? UiText.Format("段落 {0} → {1}", a + 1, b + 1)
                    : UiText.Format("段落 {0}", (newValue is null ? a : b) + 1);
                rows.Add(new(position, oldValue, newValue));
            }
        }
    }

    private static Dictionary<string, string> ExcelCells(ZipArchive archive, CancellationToken token)
    {
        var package = new OfficePackage(archive);
        var workbook = package.Read("xl/workbook.xml").Root ?? throw new InvalidDataException();
        var excel = workbook.Name.Namespace;
        var relationships = package.Read("xl/_rels/workbook.xml.rels").Root ?? throw new InvalidDataException();
        var targets = new Dictionary<string, (string Kind, string Path)>(StringComparer.Ordinal);
        foreach (var link in relationships.Elements())
        {
            var id = (string?)link.Attribute("Id");
            var kind = (string?)link.Attribute("Type");
            var target = (string?)link.Attribute("Target");
            if (id is null || kind is null || target is null || (string?)link.Attribute("TargetMode") == "External")
                continue;
            var root = new Uri("https://package.invalid/xl/workbook.xml");
            if (Uri.TryCreate(root, target, out var uri) && uri.Scheme == root.Scheme && uri.Host == root.Host
                && uri.Query.Length == 0 && uri.Fragment.Length == 0)
                targets[id] = (kind[(kind.LastIndexOf('/') + 1)..], Uri.UnescapeDataString(uri.AbsolutePath[1..]));
        }

        var stringsPart = targets.Values.FirstOrDefault(value => value.Kind == "sharedStrings").Path;
        var sharedStrings = stringsPart is null ? [] : package.Read(stringsPart)
            .Descendants(excel + "si").Select(item => ReadRichText(item, excel)).ToArray();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var sheets = workbook.Element(excel + "sheets") ?? throw new InvalidDataException();
        foreach (var sheet in sheets.Elements(excel + "sheet"))
        {
            token.ThrowIfCancellationRequested();
            var name = (string?)sheet.Attribute("name") ?? throw new InvalidDataException();
            var reference = sheet.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "id")?.Value;
            if (reference is null || !targets.TryGetValue(reference, out var target))
                throw new InvalidDataException();
            if (target.Kind != "worksheet")
                continue;
            if (values.Count >= MaxItems || !values.TryAdd($"'{name}'", UiText.Get("工作表")))
                throw new InvalidDataException();
            var data = package.Read(target.Path).Root?.Element(excel + "sheetData") ?? throw new InvalidDataException();
            foreach (var cell in data.Elements(excel + "row").Elements(excel + "c"))
            {
                token.ThrowIfCancellationRequested();
                var raw = cell.Element(excel + "v")?.Value;
                var formula = cell.Element(excel + "f");
                var type = (string?)cell.Attribute("t");
                var value = type switch
                {
                    "s" => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                        && (uint)index < (uint)sharedStrings.Length ? sharedStrings[index] : throw new InvalidDataException(),
                    "inlineStr" => ReadRichText(cell.Element(excel + "is"), excel),
                    "b" => raw == "1" ? "TRUE" : "FALSE",
                    _ => raw
                };
                if (formula is not null)
                {
                    var expression = formula.Value;
                    if ((string?)formula.Attribute("t") == "shared")
                        expression = $"[{UiText.Get("共享公式")} {(string?)formula.Attribute("si")}] {expression}";
                    value = $"={expression}" + (value is null ? "" : $"\n{value}");
                }
                if (value is null)
                    continue;
                var address = (string?)cell.Attribute("r") ?? throw new InvalidDataException();
                if (values.Count >= MaxItems || value.Length > MaxCellText || !values.TryAdd($"'{name}'!{address}", value))
                    throw new InvalidDataException();
            }
        }
        return values;
    }

    private static string ReadRichText(XElement? element, XNamespace ns) => element is null ? "" :
        string.Concat(element.Elements(ns + "t").Concat(element.Elements(ns + "r").Elements(ns + "t")).Select(text => text.Value));

    private sealed class OfficePackage(ZipArchive archive)
    {
        private long _remainingBytes = MaxExpandedBytes;

        internal XDocument Read(string path)
        {
            var entry = archive.GetEntry(path) ?? throw new InvalidDataException();
            if (entry.Length > _remainingBytes || _remainingBytes <= 0)
                throw new InvalidDataException();
            using var input = entry.Open();
            using var xml = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = _remainingBytes
            });
            var result = XDocument.Load(xml, LoadOptions.PreserveWhitespace);
            _remainingBytes -= Math.Max(entry.Length, 1);
            return result;
        }
    }
}
