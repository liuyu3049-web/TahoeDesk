using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TahoeDesk.Core.QuickLook;

public static class QuickLookContentExtractor
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff",
        ".wdp", ".jxr", ".heic", ".heif", ".avif", ".dds"
    };

    public static readonly HashSet<string> ShellThumbnailExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".svg", ".psd", ".ai", ".eps", ".raw", ".cr2", ".nef", ".arw", ".dng", ".orf", ".rw2",
        ".3mf", ".stl", ".glb", ".gltf", ".obj", ".fbx",
        ".doc", ".xls", ".ppt", ".wps", ".et", ".dps", ".ofd"
    };

    public static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".wmv", ".avi", ".mkv", ".webm", ".flv", ".ts", ".3gp",
        ".mp3", ".wav", ".m4a", ".flac", ".aac", ".wma", ".ogg", ".opus", ".aiff"
    };

    public static readonly HashSet<string> OfficeXmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp"
    };

    public static readonly HashSet<string> ShellPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".wps", ".et", ".dps", ".ofd", ".msg", ".vsd", ".vsdx"
    };

    public static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".jar", ".war", ".nupkg", ".apk", ".whl", ".epub", ".vsix", ".xpi",
        ".tar", ".gz", ".tgz"
    };

    public static readonly HashSet<string> FontExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ttf", ".otf", ".ttc"
    };

    public static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".rst", ".adoc",
        ".json", ".jsonc", ".jsonl", ".xml", ".xaml", ".svg", ".html", ".htm", ".xhtml",
        ".css", ".scss", ".sass", ".less", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".conf", ".env", ".properties",
        ".csv", ".tsv", ".log",
        ".cs", ".csx", ".fs", ".fsx", ".vb", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".hh",
        ".py", ".pyw", ".pyi", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".svelte", ".astro",
        ".go", ".rs", ".java", ".kt", ".kts", ".scala", ".swift", ".dart", ".rb", ".php", ".pl", ".lua", ".r", ".m", ".mm",
        ".sql", ".graphql", ".gql", ".proto", ".thrift",
        ".sh", ".bash", ".zsh", ".fish", ".ps1", ".psm1", ".psd1", ".cmd", ".bat",
        ".hlsl", ".glsl", ".wgsl", ".cmake", ".gradle", ".dockerfile", ".tex", ".bib",
        ".diff", ".patch", ".reg", ".inf", ".props", ".targets", ".csproj", ".fsproj", ".vbproj", ".sln",
        ".gitignore", ".gitattributes", ".editorconfig", ".npmrc", ".prettierrc", ".eslintrc", ".lock"
    };

    private static readonly HashSet<string> ExtensionlessTextNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Makefile", "Dockerfile", "Jenkinsfile", "Vagrantfile", "Procfile", "Gemfile", "Rakefile",
        "LICENSE", "LICENCE", "README", "CHANGELOG", "AUTHORS", "NOTICE", "COPYING", "CMakeLists.txt"
    };

    public static bool IsKnownTextFile(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (!string.IsNullOrEmpty(ext) && TextExtensions.Contains(ext)) return true;
        string name = Path.GetFileName(filePath);
        return ExtensionlessTextNames.Contains(name);
    }

    public static bool LooksLikePlainText(ReadOnlySpan<byte> sample)
    {
        if (sample.Length == 0) return true;
        // UTF-16 BOM
        if (sample.Length >= 2 && ((sample[0] == 0xFF && sample[1] == 0xFE) || (sample[0] == 0xFE && sample[1] == 0xFF)))
        {
            return true;
        }
        int controlCount = 0;
        int len = Math.Min(sample.Length, 4096);
        for (int i = 0; i < len; i++)
        {
            byte b = sample[i];
            if (b == 0) return false;
            if (b < 0x09 || (b > 0x0D && b < 0x20 && b != 0x1B)) controlCount++;
        }
        return controlCount <= Math.Max(2, len / 64);
    }

    /// <summary>
    /// Decodes UTF-8 BOM, UTF-16 LE/BE, valid UTF-8, or Windows GB18030/GBK seamlessly (zero mojibake on Chinese Windows!).
    /// </summary>
    public static string DecodeTextSmart(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return string.Empty;

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes[3..]);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes[2..]);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            string? gb = TryDecodeWindowsCodePage(bytes, 54936 /* GB18030 */)
                ?? TryDecodeWindowsCodePage(bytes, 936 /* GBK */);
            return gb ?? Encoding.UTF8.GetString(bytes);
        }
    }

    private static string? TryDecodeWindowsCodePage(ReadOnlySpan<byte> bytes, uint codePage)
    {
        if (bytes.Length == 0) return string.Empty;
        try
        {
            int byteLen = bytes.Length;
            unsafe
            {
                fixed (byte* src = bytes)
                {
                    int charsNeeded = MultiByteToWideChar(codePage, 0, src, byteLen, null, 0);
                    if (charsNeeded <= 0) return null;
                    return string.Create(charsNeeded, ((nint)src, byteLen, codePage), static (dst, state) =>
                    {
                        fixed (char* dstPtr = dst)
                        {
                            MultiByteToWideChar(state.codePage, 0, (byte*)state.Item1, state.byteLen, dstPtr, dst.Length);
                        }
                    });
                }
            }
        }
        catch
        {
            return null;
        }
    }

    public static string FormatCsvOrTsv(string raw, char delimiter, int maxRows = 120)
    {
        var rows = new List<string[]>();
        using var reader = new StringReader(raw);
        string? line;
        while ((line = reader.ReadLine()) is not null && rows.Count < maxRows)
        {
            if (line.Length == 0) continue;
            rows.Add(ParseDelimitedRow(line, delimiter));
        }
        if (rows.Count == 0) return raw;

        int cols = rows.Max(r => r.Length);
        int[] widths = new int[cols];
        foreach (var r in rows)
        {
            for (int c = 0; c < r.Length; c++)
            {
                int w = Math.Min(36, DisplayWidth(r[c]));
                if (w > widths[c]) widths[c] = w;
            }
        }

        var sb = new StringBuilder();
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            for (int c = 0; c < cols; c++)
            {
                string val = c < r.Length ? r[c] : string.Empty;
                if (val.Length > 34) val = val[..33] + "…";
                int pad = Math.Max(0, widths[c] - DisplayWidth(val));
                sb.Append(val).Append(' ', pad);
                if (c < cols - 1) sb.Append("  │  ");
            }
            sb.AppendLine();
            if (i == 0 && rows.Count > 1)
            {
                for (int c = 0; c < cols; c++)
                {
                    sb.Append('─', Math.Max(2, widths[c]));
                    if (c < cols - 1) sb.Append("──┼──");
                }
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    private static string[] ParseDelimitedRow(string line, char delimiter)
    {
        var cells = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    cur.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == delimiter && !inQuotes)
            {
                cells.Add(cur.ToString().Trim());
                cur.Clear();
            }
            else
            {
                cur.Append(ch);
            }
        }
        cells.Add(cur.ToString().Trim());
        return cells.ToArray();
    }

    public static bool TryExtractOfficeDocument(string filePath, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = string.Empty;
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            return ext switch
            {
                ".docx" => ExtractDocx(zip, out content, out summaryTag),
                ".xlsx" => ExtractXlsx(zip, out content, out summaryTag),
                ".pptx" => ExtractPptx(zip, out content, out summaryTag),
                ".odt" or ".ods" or ".odp" => ExtractOpenDocument(zip, out content, out summaryTag),
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    private static bool ExtractDocx(ZipArchive zip, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = "Word 文档";
        var entry = zip.GetEntry("word/document.xml");
        if (entry is null) return false;

        using var s = entry.Open();
        var doc = XDocument.Load(s);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var sb = new StringBuilder();
        int paragraphs = 0;
        foreach (var p in doc.Descendants(w + "p"))
        {
            var line = new StringBuilder();
            foreach (var node in p.Descendants())
            {
                if (node.Name == w + "t") line.Append(node.Value);
                else if (node.Name == w + "tab") line.Append('\t');
                else if (node.Name == w + "br") line.AppendLine();
            }
            string text = line.ToString();
            if (text.Length > 0)
            {
                sb.AppendLine(text);
                paragraphs++;
                if (sb.Length > 96_000)
                {
                    sb.AppendLine("\n...（文档较长，仅预览前 96 KB 文本）");
                    break;
                }
            }
        }
        summaryTag = $"Word 文档 · {paragraphs} 段";
        content = sb.Length > 0 ? sb.ToString() : "（空 Word 文档）";
        return true;
    }

    private static bool ExtractXlsx(ZipArchive zip, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = "Excel 表格";

        var sharedStrings = new List<string>();
        var sstEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sstEntry is not null)
        {
            using var ss = sstEntry.Open();
            var ssDoc = XDocument.Load(ss);
            foreach (var si in ssDoc.Descendants().Where(e => e.Name.LocalName == "si"))
            {
                sharedStrings.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)));
            }
        }

        var sheetNames = new List<string>();
        var wbEntry = zip.GetEntry("xl/workbook.xml");
        if (wbEntry is not null)
        {
            using var wb = wbEntry.Open();
            var wbDoc = XDocument.Load(wb);
            foreach (var sh in wbDoc.Descendants().Where(e => e.Name.LocalName == "sheet"))
            {
                string? name = sh.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(name)) sheetNames.Add(name);
            }
        }

        var sheetEntries = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractTrailingNumber(e.FullName))
            .Take(6)
            .ToList();
        if (sheetEntries.Count == 0) return false;

        var sb = new StringBuilder();
        for (int sIdx = 0; sIdx < sheetEntries.Count; sIdx++)
        {
            string title = sIdx < sheetNames.Count ? sheetNames[sIdx] : $"Sheet{sIdx + 1}";
            sb.AppendLine($"═══ 工作表：{title} ═══");
            using var stream = sheetEntries[sIdx].Open();
            var sDoc = XDocument.Load(stream);
            var rows = new List<string[]>();
            foreach (var rowEl in sDoc.Descendants().Where(e => e.Name.LocalName == "row").Take(120))
            {
                var rowCells = new List<string>();
                foreach (var c in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
                {
                    string? type = c.Attribute("t")?.Value;
                    string val = string.Empty;
                    if (string.Equals(type, "s", StringComparison.OrdinalIgnoreCase))
                    {
                        string? rawIdx = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
                        if (int.TryParse(rawIdx, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                            val = sharedStrings[idx];
                    }
                    else if (string.Equals(type, "inlineStr", StringComparison.OrdinalIgnoreCase))
                    {
                        val = string.Concat(c.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                    }
                    else
                    {
                        val = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? string.Empty;
                    }
                    rowCells.Add(val.Replace('\r', ' ').Replace('\n', ' ').Trim());
                }
                if (rowCells.Any(v => v.Length > 0))
                {
                    rows.Add(rowCells.ToArray());
                }
            }
            if (rows.Count > 0)
            {
                var tsv = string.Join("\n", rows.Select(r => string.Join("\t", r)));
                sb.AppendLine(FormatCsvOrTsv(tsv, '\t', 120));
            }
            else
            {
                sb.AppendLine("（空工作表）");
            }
            sb.AppendLine();
            if (sb.Length > 96_000) break;
        }

        summaryTag = $"Excel 工作簿 · {Math.Max(sheetNames.Count, sheetEntries.Count)} 个工作表";
        content = sb.ToString();
        return true;
    }

    private static bool ExtractPptx(ZipArchive zip, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = "PowerPoint 演示文稿";

        var slides = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractTrailingNumber(e.FullName))
            .ToList();
        if (slides.Count == 0) return false;

        var sb = new StringBuilder();
        int idx = 0;
        foreach (var slide in slides.Take(60))
        {
            idx++;
            using var s = slide.Open();
            var doc = XDocument.Load(s);
            var lines = new List<string>();
            foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                string line = string.Concat(p.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)).Trim();
                if (line.Length > 0) lines.Add(line);
            }
            sb.AppendLine($"═══ 幻灯片 {idx} / {slides.Count} ═══");
            if (lines.Count == 0) sb.AppendLine("（仅图片/图形）");
            else foreach (var l in lines) sb.AppendLine(l);
            sb.AppendLine();
            if (sb.Length > 96_000) break;
        }

        summaryTag = $"演示文稿 · {slides.Count} 页幻灯片";
        content = sb.ToString();
        return true;
    }

    private static bool ExtractOpenDocument(ZipArchive zip, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = "OpenDocument 文档";
        var entry = zip.GetEntry("content.xml");
        if (entry is null) return false;

        using var s = entry.Open();
        var doc = XDocument.Load(s);
        var sb = new StringBuilder();
        foreach (var p in doc.Descendants().Where(e => e.Name.LocalName is "p" or "h"))
        {
            string line = p.Value.Trim();
            if (line.Length > 0) sb.AppendLine(line);
            if (sb.Length > 96_000) break;
        }
        content = sb.Length > 0 ? sb.ToString() : "（空文档）";
        return true;
    }

    public static bool TryExtractArchiveListing(string filePath, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = string.Empty;
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        try
        {
            if (ext is ".tar" or ".tgz" || filePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                return ExtractTarListing(filePath, compressed: ext == ".tgz" || filePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase), out content, out summaryTag);
            }

            if (ext == ".gz")
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                byte[] buf = new byte[64 * 1024];
                int n = gz.Read(buf, 0, buf.Length);
                if (LooksLikePlainText(buf.AsSpan(0, n)))
                {
                    content = DecodeTextSmart(buf.AsSpan(0, n));
                    summaryTag = "GZip 文本预览";
                    return true;
                }
                return false;
            }

            using var zfs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(zfs, ZipArchiveMode.Read, leaveOpen: false);
            int total = zip.Entries.Count;
            long totalUncompressed = 0;
            long totalCompressed = 0;
            foreach (var e in zip.Entries)
            {
                totalUncompressed += e.Length;
                totalCompressed += e.CompressedLength;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"压缩包共 {total} 项 · 解压后 {FormatSize(totalUncompressed)}（压缩率 {(totalUncompressed > 0 ? Math.Max(0, 100 - (int)Math.Round(totalCompressed * 100.0 / totalUncompressed)) : 0)}%）");
            sb.AppendLine(new string('─', 64));

            int shown = 0;
            foreach (var e in zip.Entries.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase).Take(250))
            {
                bool isDir = e.FullName.EndsWith('/') || e.FullName.EndsWith('\\');
                string icon = isDir ? "📁" : "📄";
                string size = isDir ? "文件夹" : FormatSize(e.Length);
                sb.AppendLine($"{icon}  {e.FullName,-48}  {size,10}");
                shown++;
            }
            if (total > shown)
            {
                sb.AppendLine($"\n... 以及其余 {total - shown} 项");
            }
            summaryTag = $"压缩包 · {total} 项";
            content = sb.ToString();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ExtractTarListing(string filePath, bool compressed, out string content, out string summaryTag)
    {
        content = string.Empty;
        summaryTag = "TAR 归档";
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using Stream stream = compressed ? new GZipStream(fs, CompressionMode.Decompress) : fs;
        using var reader = new TarReader(stream);

        var sb = new StringBuilder();
        int total = 0;
        long bytes = 0;
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) is not null)
        {
            total++;
            bytes += entry.Length;
            if (total <= 250)
            {
                bool isDir = entry.EntryType == TarEntryType.Directory;
                string icon = isDir ? "📁" : "📄";
                string size = isDir ? "文件夹" : FormatSize(entry.Length);
                sb.AppendLine($"{icon}  {entry.Name,-48}  {size,10}");
            }
        }
        if (total > 250) sb.AppendLine($"\n... 以及其余 {total - 250} 项");
        summaryTag = $"TAR 归档 · {total} 项（{FormatSize(bytes)}）";
        content = $"{summaryTag}\n{new string('─', 64)}\n{sb}";
        return total > 0;
    }

    public static string BuildFolderListing(string dirPath, out int itemCount)
    {
        var di = new DirectoryInfo(dirPath);
        var entries = new List<FileSystemInfo>();
        itemCount = 0;
        try
        {
            foreach (var info in di.EnumerateFileSystemInfos())
            {
                itemCount++;
                if (entries.Count < 200) entries.Add(info);
                if (itemCount >= 1000) break;
            }
        }
        catch { }

        var sb = new StringBuilder();
        sb.AppendLine($"路径：{dirPath}");
        sb.AppendLine(new string('─', 64));

        var ordered = entries
            .OrderByDescending(e => e is DirectoryInfo)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var e in ordered)
        {
            if (e is DirectoryInfo)
            {
                sb.AppendLine($"📁  {e.Name,-42}  {"文件夹",10}  {e.LastWriteTime:yyyy/MM/dd HH:mm}");
            }
            else if (e is FileInfo fi)
            {
                sb.AppendLine($"📄  {fi.Name,-42}  {FormatSize(fi.Length),10}  {fi.LastWriteTime:yyyy/MM/dd HH:mm}");
            }
        }
        if (itemCount == 0) sb.AppendLine("（空文件夹）");
        else if (itemCount > entries.Count) sb.AppendLine($"\n... 以及其余 {(itemCount >= 1000 ? "800+" : (itemCount - entries.Count).ToString(CultureInfo.InvariantCulture))} 项");
        return sb.ToString();
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public sealed record SpreadsheetSheetModel(string Name, IReadOnlyList<string[]> Rows);

    public sealed record PptxSlideModel(int Number, string Title, IReadOnlyList<string> Bullets, byte[]? PrimaryImageBytes);

    public sealed record DocxRichBlock(bool IsHeading, int HeadingLevel, string Text, IReadOnlyList<string[]>? TableRows = null);

    public static bool TryExtractSpreadsheetSheets(string filePath, out List<SpreadsheetSheetModel> sheets, out string summaryTag)
    {
        sheets = [];
        summaryTag = "表格";
        try
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".csv" or ".tsv")
            {
                byte[] raw = File.ReadAllBytes(filePath);
                if (raw.Length > 2 * 1024 * 1024) raw = raw[..(2 * 1024 * 1024)];
                string text = DecodeTextSmart(raw);
                char delim = ext == ".tsv" ? '\t' : ',';
                var rows = new List<string[]>();
                using var reader = new StringReader(text);
                while (rows.Count < 300 && reader.ReadLine() is { } line)
                {
                    if (line.Length == 0) continue;
                    rows.Add(ParseDelimitedRow(line, delim));
                }
                if (rows.Count == 0) return false;
                sheets.Add(new SpreadsheetSheetModel(Path.GetFileNameWithoutExtension(filePath), rows));
                summaryTag = $"{ext.TrimStart('.').ToUpperInvariant()} 表格 · {rows.Count} 行";
                return true;
            }

            if (ext != ".xlsx") return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            var sharedStrings = new List<string>();
            var sstEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (sstEntry is not null)
            {
                using var ss = sstEntry.Open();
                var ssDoc = XDocument.Load(ss);
                foreach (var si in ssDoc.Descendants().Where(e => e.Name.LocalName == "si"))
                {
                    sharedStrings.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)));
                }
            }

            var sheetNames = new List<string>();
            var wbEntry = zip.GetEntry("xl/workbook.xml");
            if (wbEntry is not null)
            {
                using var wb = wbEntry.Open();
                var wbDoc = XDocument.Load(wb);
                foreach (var sh in wbDoc.Descendants().Where(e => e.Name.LocalName == "sheet"))
                {
                    string? name = sh.Attribute("name")?.Value;
                    if (!string.IsNullOrWhiteSpace(name)) sheetNames.Add(name);
                }
            }

            var sheetEntries = zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => ExtractTrailingNumber(e.FullName))
                .Take(12)
                .ToList();
            if (sheetEntries.Count == 0) return false;

            for (int sIdx = 0; sIdx < sheetEntries.Count; sIdx++)
            {
                string title = sIdx < sheetNames.Count ? sheetNames[sIdx] : $"Sheet{sIdx + 1}";
                using var stream = sheetEntries[sIdx].Open();
                var sDoc = XDocument.Load(stream);
                var rows = new List<string[]>();
                foreach (var rowEl in sDoc.Descendants().Where(e => e.Name.LocalName == "row").Take(250))
                {
                    var cellMap = new SortedDictionary<int, string>();
                    int nextCol = 0;
                    foreach (var c in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
                    {
                        string? rRef = c.Attribute("r")?.Value;
                        int colIdx = TryParseExcelColIndex(rRef, out int parsedCol) ? parsedCol : nextCol;
                        nextCol = colIdx + 1;
                        if (colIdx > 60) continue;

                        string? type = c.Attribute("t")?.Value;
                        string val;
                        if (string.Equals(type, "s", StringComparison.OrdinalIgnoreCase))
                        {
                            string? rawIdx = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
                            val = int.TryParse(rawIdx, out int idx) && idx >= 0 && idx < sharedStrings.Count ? sharedStrings[idx] : string.Empty;
                        }
                        else if (string.Equals(type, "inlineStr", StringComparison.OrdinalIgnoreCase))
                        {
                            val = string.Concat(c.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                        }
                        else
                        {
                            val = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? string.Empty;
                        }
                        cellMap[colIdx] = val.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    }

                    if (cellMap.Count > 0 && cellMap.Values.Any(v => v.Length > 0))
                    {
                        int maxCol = cellMap.Keys.Max();
                        var arr = new string[maxCol + 1];
                        for (int i = 0; i <= maxCol; i++) arr[i] = cellMap.TryGetValue(i, out string? v) ? v : string.Empty;
                        rows.Add(arr);
                    }
                }
                sheets.Add(new SpreadsheetSheetModel(title, rows));
            }

            summaryTag = $"Excel 工作簿 · {sheets.Count} 个工作表";
            return sheets.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryExtractPptxSlides(string filePath, out List<PptxSlideModel> slides, out string summaryTag)
    {
        slides = [];
        summaryTag = "演示文稿";
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            var slideEntries = zip.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => ExtractTrailingNumber(e.FullName))
                .Take(80)
                .ToList();
            if (slideEntries.Count == 0) return false;

            int num = 0;
            foreach (var entry in slideEntries)
            {
                num++;
                using var s = entry.Open();
                var doc = XDocument.Load(s);
                var lines = new List<string>();
                foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
                {
                    string line = string.Concat(p.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)).Trim();
                    if (line.Length > 0) lines.Add(line);
                }

                string title = lines.Count > 0 ? lines[0] : $"幻灯片 {num}";
                var bullets = lines.Count > 1 ? lines.Skip(1).Take(20).ToList() : new List<string>();

                // Resolve first embedded raster image on this slide via ppt/slides/_rels/slideN.xml.rels
                byte[]? imgBytes = null;
                string relsPath = $"ppt/slides/_rels/{Path.GetFileName(entry.FullName)}.rels";
                var relsEntry = zip.GetEntry(relsPath);
                if (relsEntry is not null)
                {
                    try
                    {
                        using var rs = relsEntry.Open();
                        var relsDoc = XDocument.Load(rs);
                        foreach (var rel in relsDoc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
                        {
                            string? target = rel.Attribute("Target")?.Value;
                            if (string.IsNullOrWhiteSpace(target)) continue;
                            string norm = target.Replace("../", "ppt/", StringComparison.Ordinal).TrimStart('/');
                            string imgExt = Path.GetExtension(norm).ToLowerInvariant();
                            if (imgExt is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
                            {
                                var mediaEntry = zip.GetEntry(norm);
                                if (mediaEntry is not null && mediaEntry.Length is > 512 and < 6 * 1024 * 1024)
                                {
                                    using var ms = new MemoryStream();
                                    using var mStream = mediaEntry.Open();
                                    mStream.CopyTo(ms);
                                    imgBytes = ms.ToArray();
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                }

                slides.Add(new PptxSlideModel(num, title, bullets, imgBytes));
            }

            summaryTag = $"演示文稿 · {slides.Count} 页幻灯片";
            return slides.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryExtractDocxRichBlocks(string filePath, out List<DocxRichBlock> blocks, out string summaryTag)
    {
        blocks = [];
        summaryTag = "Word 文档";
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = zip.GetEntry("word/document.xml");
            if (entry is null) return false;

            using var s = entry.Open();
            var doc = XDocument.Load(s);
            XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var body = doc.Root?.Element(w + "body");
            if (body is null) return false;

            foreach (var child in body.Elements())
            {
                if (blocks.Count >= 400) break;
                if (child.Name == w + "p")
                {
                    string style = child.Element(w + "pPr")?.Element(w + "pStyle")?.Attribute(w + "val")?.Value ?? string.Empty;
                    int hLevel = 0;
                    if (style.Contains("Heading1", StringComparison.OrdinalIgnoreCase) || style == "1" || style.Contains("Title", StringComparison.OrdinalIgnoreCase)) hLevel = 1;
                    else if (style.Contains("Heading2", StringComparison.OrdinalIgnoreCase) || style == "2") hLevel = 2;
                    else if (style.Contains("Heading", StringComparison.OrdinalIgnoreCase)) hLevel = 3;

                    var line = new StringBuilder();
                    foreach (var node in child.Descendants())
                    {
                        if (node.Name == w + "t") line.Append(node.Value);
                        else if (node.Name == w + "tab") line.Append("    ");
                        else if (node.Name == w + "br") line.AppendLine();
                    }
                    string text = line.ToString().Trim();
                    if (text.Length > 0)
                    {
                        blocks.Add(new DocxRichBlock(hLevel > 0, hLevel, text));
                    }
                }
                else if (child.Name == w + "tbl")
                {
                    var tableRows = new List<string[]>();
                    foreach (var tr in child.Elements(w + "tr").Take(40))
                    {
                        var cells = new List<string>();
                        foreach (var tc in tr.Elements(w + "tc").Take(12))
                        {
                            string cellText = string.Join(" ", tc.Descendants(w + "t").Select(t => t.Value)).Trim();
                            cells.Add(cellText);
                        }
                        if (cells.Count > 0) tableRows.Add(cells.ToArray());
                    }
                    if (tableRows.Count > 0)
                    {
                        blocks.Add(new DocxRichBlock(false, 0, string.Empty, tableRows));
                    }
                }
            }

            summaryTag = $"Word 文档 · {blocks.Count} 个内容块";
            return blocks.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseExcelColIndex(string? cellRef, out int colIndex)
    {
        colIndex = 0;
        if (string.IsNullOrEmpty(cellRef)) return false;
        int val = 0;
        int letters = 0;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                val = val * 26 + (ch - 'A' + 1);
                letters++;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                val = val * 26 + (ch - 'a' + 1);
                letters++;
            }
            else break;
        }
        if (letters == 0) return false;
        colIndex = val - 1;
        return true;
    }

    private static int ExtractTrailingNumber(string path)
    {
        var m = Regex.Match(Path.GetFileNameWithoutExtension(path), @"(\d+)$");
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : int.MaxValue;
    }

    private static int DisplayWidth(string s)
    {
        int w = 0;
        foreach (char c in s) w += c > 0x2E7F ? 2 : 1;
        return w;
    }

    [DllImport("kernel32.dll")]
    private static extern unsafe int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        byte* lpMultiByteStr,
        int cbMultiByte,
        char* lpWideCharStr,
        int cchWideChar);
}
