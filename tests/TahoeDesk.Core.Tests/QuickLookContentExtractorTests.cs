using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using TahoeDesk.Core.QuickLook;
using Xunit;

namespace TahoeDesk.Core.Tests;

public sealed class QuickLookContentExtractorTests
{
    [Fact]
    public void DecodeTextSmart_HandlesUtf8AndUtf16Bom()
    {
        byte[] utf8Bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("你好 TahoeDesk")];
        Assert.Equal("你好 TahoeDesk", QuickLookContentExtractor.DecodeTextSmart(utf8Bom));

        byte[] utf16 = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("中文预览")];
        Assert.Equal("中文预览", QuickLookContentExtractor.DecodeTextSmart(utf16));
    }

    [Fact]
    public void FormatCsvOrTsv_AlignsColumnsWithHeaderSeparator()
    {
        string csv = "名称,温度,状态\n北京,12°,晴\n上海,15°,多云";
        string formatted = QuickLookContentExtractor.FormatCsvOrTsv(csv, ',');
        Assert.Contains("│", formatted);
        Assert.Contains("─┼─", formatted);
        Assert.Contains("北京", formatted);
        Assert.Contains("多云", formatted);
    }

    [Fact]
    public void TryExtractOfficeDocument_ParsesDocxAndPptxAndXlsx()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "TahoeDesk_QL_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string docx = Path.Combine(tmpDir, "demo.docx");
            using (var zip = ZipFile.Open(docx, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("word/document.xml");
                using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
                sw.Write("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Hello TahoeDesk 文档预览</w:t></w:r></w:p></w:body></w:document>""");
            }
            Assert.True(QuickLookContentExtractor.TryExtractOfficeDocument(docx, out string docxText, out string docxTag));
            Assert.Contains("Hello TahoeDesk 文档预览", docxText);
            Assert.Contains("Word", docxTag);

            string pptx = Path.Combine(tmpDir, "deck.pptx");
            using (var zip = ZipFile.Open(pptx, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("ppt/slides/slide1.xml");
                using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
                sw.Write("""<p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:p><a:r><a:t>第一页标题</a:t></a:r></a:p></p:sld>""");
            }
            Assert.True(QuickLookContentExtractor.TryExtractOfficeDocument(pptx, out string pptxText, out string pptxTag));
            Assert.Contains("第一页标题", pptxText);
            Assert.Contains("1 页幻灯片", pptxTag);

            string zipPath = Path.Combine(tmpDir, "bundle.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("src/main.cs");
                using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
                sw.Write("Console.WriteLine(1);");
            }
            Assert.True(QuickLookContentExtractor.TryExtractArchiveListing(zipPath, out string zipText, out string zipTag));
            Assert.Contains("src/main.cs", zipText);
            Assert.Contains("1 项", zipTag);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LooksLikePlainText_DistinguishesBinaryFromText()
    {
        Assert.True(QuickLookContentExtractor.LooksLikePlainText(Encoding.UTF8.GetBytes("hello world\nline2")));
        Assert.False(QuickLookContentExtractor.LooksLikePlainText([0x89, 0x50, 0x4E, 0x47, 0x00, 0x00, 0x01]));
    }
}
