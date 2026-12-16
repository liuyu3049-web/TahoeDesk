using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.QuickLook;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace TahoeDesk.UI.QuickLook;

public partial class QuickLookWindow : Window
{
    private readonly DispatcherTimer _mediaTimer;
    private readonly DxgiBackdropSampler _sampler;
    private string? _currentPath;
    private bool _mediaPlaying;
    private bool _isDarkMode = true;
    private GlassOpacityPreset _preset = GlassOpacityPreset.Clear;
    private GlassTintStyle _tintStyle = GlassTintStyle.Clear;

    private PdfDocument? _pdfDoc;
    private uint _pdfPageIndex;
    private int _previewVersion;
    private ShellPreviewHost? _shellPreviewHost;
    private List<QuickLookContentExtractor.SpreadsheetSheetModel>? _currentSheets;
    private List<QuickLookContentExtractor.PptxSlideModel>? _currentSlides;
    private int _slideIndex;

    public QuickLookWindow(DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _sampler = sampler;
        InitializeComponent();
        ApplySettings(settings, isDarkMode);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyRoundedNativeFrame(hwnd, _isDarkMode);
        };

        _mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _mediaTimer.Tick += (_, _) => UpdateMediaProgress();
    }

    public void ApplySettings(GlassSettings settings, bool isDarkMode)
    {
        bool effectiveDark = settings.GlassTint == GlassTintStyle.Dark || isDarkMode;
        _isDarkMode = effectiveDark;
        _preset = settings.OpacityPreset;
        _tintStyle = settings.GlassTint;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            WindowInteropHelperEx.ApplyRoundedNativeFrame(hwnd, effectiveDark);
        }

        static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        var surfaceBrush = Frozen(effectiveDark ? Color.FromRgb(0x1E, 0x21, 0x2B) : Color.FromRgb(0xF3, 0xF5, 0xFA));
        Background = surfaceBrush;
        ShellCard.Background = surfaceBrush;
        Resources["QlFgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0C, 0x0E, 0x14));
        Resources["QlSubtleBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xA4, 0x14, 0x18, 0x22));
        Resources["QlPillBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
        Resources["QlViewportBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x46, 0x0B, 0x0D, 0x13) : Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
        Resources["QlSlideCardBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x88, 0x18, 0x1B, 0x24) : Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF));
    }

    public void ShowPreview(string filePath, MonitorContext monitor)
    {
        StopAndClearPreview();
        int version = Interlocked.Increment(ref _previewVersion);
        _currentPath = filePath;

        Width = Math.Min(860.0, Math.Max(600.0, monitor.WidthDip * 0.82));
        Height = Math.Min(620.0, Math.Max(440.0, monitor.HeightDip * 0.80));
        Left = (monitor.Bounds.Left / monitor.DpiScale) + (monitor.WidthDip - Width) * 0.5;
        Top = (monitor.Bounds.Top / monitor.DpiScale) + (monitor.HeightDip - Height) * 0.5;

        bool isDir = Directory.Exists(filePath);
        FileNameText.Text = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(FileNameText.Text)) FileNameText.Text = filePath;

        if (isDir)
        {
            ShowFolderPreview(filePath);
        }
        else if (File.Exists(filePath))
        {
            var fi = new FileInfo(filePath);
            string ext = fi.Extension;
            FileMetaText.Text = $"{QuickLookContentExtractor.FormatSize(fi.Length)} · 修改于 {fi.LastWriteTime:yyyy/MM/dd HH:mm}";

            if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                _ = LoadPdfAsync(filePath, version);
            }
            else if (QuickLookContentExtractor.ShellPreviewExtensions.Contains(ext)
                && ShellPreviewHost.TryResolvePreviewHandlerClsid(ext, out _))
            {
                // Show QuickLook window IMMEDIATELY (< 20 ms!) before invoking out-of-process COM preview handler:
                // - Warm COM handler: renders in ~8 ms seamlessly
                // - Cold COM handler: shows crisp loading card instantly instead of freezing Explorer for 1.3s!
                bool isWarm = _shellPreviewHost is not null && _shellPreviewHost.HasWarmHandlerForExtension(ext);
                if (!isWarm)
                {
                    LoadingFileIcon.Source = SharedIconCache.GetOrExtract(filePath, 96);
                    LoadingStatusText.Text = "正在加载原生文档预览…";
                    LoadingHost.Visibility = Visibility.Visible;
                }
                if (!IsVisible) Show();
                Activate();
                Focus();

                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (version != Volatile.Read(ref _previewVersion) || !IsVisible) return;
                    if (TryLoadShellPreview(filePath, ext))
                    {
                        LoadingHost.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        LoadingHost.Visibility = Visibility.Collapsed;
                        ShowOfficeOrGenericFallback(filePath, fi, ext);
                    }
                });
                return;
            }
            else if (TryShowNonShellFile(filePath, fi, ext))
            {
                // Handled by native rich/text/image/media viewer
            }
            else
            {
                ShowGenericInfo(filePath, fi);
            }
        }
        else
        {
            ShowGenericInfo(filePath, null);
        }

        _ = _sampler;
        if (!IsVisible) Show();
        Activate();
        Focus();
    }

    private void ShowOfficeOrGenericFallback(string filePath, FileInfo fi, string ext)
    {
        if (!TryShowNonShellFile(filePath, fi, ext))
        {
            ShowGenericInfo(filePath, fi);
        }
    }

    private bool TryShowNonShellFile(string filePath, FileInfo fi, string ext)
    {
        if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase))
        {
            if (QuickLookContentExtractor.TryExtractSpreadsheetSheets(filePath, out var sheets, out string sheetTag))
            {
                FileMetaText.Text += $" · {sheetTag}";
                ShowSpreadsheetPreview(sheets);
                return true;
            }
            if (TryLoadText(filePath, ext))
            {
                TextPreviewHost.Visibility = Visibility.Visible;
                return true;
            }
            return false;
        }
        if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase)
            && QuickLookContentExtractor.TryExtractPptxSlides(filePath, out var slides, out string pptTag))
        {
            FileMetaText.Text += $" · {pptTag}";
            ShowSlideDeckPreview(slides);
            return true;
        }
        if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
            && QuickLookContentExtractor.TryExtractDocxRichBlocks(filePath, out var blocks, out string docxTag))
        {
            FileMetaText.Text += $" · {docxTag}";
            ShowRichDocxPreview(blocks);
            return true;
        }
        if (QuickLookContentExtractor.FontExtensions.Contains(ext) && TryLoadFontSpecimen(filePath))
        {
            FontPreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (string.Equals(ext, ".rtf", StringComparison.OrdinalIgnoreCase) && TryLoadRtf(filePath))
        {
            TextPreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (QuickLookContentExtractor.ImageExtensions.Contains(ext) && (TryLoadImage(filePath) || TryLoadShellThumbnail(filePath)))
        {
            ImagePreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (QuickLookContentExtractor.OfficeXmlExtensions.Contains(ext) && QuickLookContentExtractor.TryExtractOfficeDocument(filePath, out string officeText, out string officeTag))
        {
            FileMetaText.Text += $" · {officeTag}";
            ShowTextContent(officeText, wrap: ext.Equals(".docx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".odt", StringComparison.OrdinalIgnoreCase));
            return true;
        }
        if (QuickLookContentExtractor.ArchiveExtensions.Contains(ext) && QuickLookContentExtractor.TryExtractArchiveListing(filePath, out string archiveText, out string archiveTag))
        {
            FileMetaText.Text += $" · {archiveTag}";
            ShowTextContent(archiveText, wrap: false);
            return true;
        }
        if (QuickLookContentExtractor.IsKnownTextFile(filePath) && TryLoadText(filePath, ext))
        {
            TextPreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (QuickLookContentExtractor.MediaExtensions.Contains(ext) && TryLoadMedia(filePath))
        {
            MediaPreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (QuickLookContentExtractor.ShellThumbnailExtensions.Contains(ext) && TryLoadShellThumbnail(filePath))
        {
            ImagePreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (fi.Length <= 2 * 1024 * 1024 && TrySniffAndLoadText(filePath))
        {
            TextPreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        if (TryLoadShellThumbnail(filePath))
        {
            ImagePreviewHost.Visibility = Visibility.Visible;
            return true;
        }
        return false;
    }

    public void Dismiss()
    {
        int dismissedVersion = Interlocked.Increment(ref _previewVersion);
        // Hide FIRST for 0 ms instant close (never block the UI thread for 480ms waiting on COM Unload!)
        if (IsVisible) Hide();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (dismissedVersion == Volatile.Read(ref _previewVersion) && !IsVisible)
            {
                StopAndClearPreview();
            }
        });
    }

    private void ShowFolderPreview(string dirPath)
    {
        var di = new DirectoryInfo(dirPath);
        string listing = QuickLookContentExtractor.BuildFolderListing(dirPath, out int count);
        string countStr = count >= 1000 ? "1000+ 项" : $"{count} 项";
        FileMetaText.Text = $"文件夹 · {countStr} · 修改于 {di.LastWriteTime:yyyy/MM/dd HH:mm}";
        ShowTextContent(listing, wrap: false);
    }

    private void ShowTextContent(string content, bool wrap)
    {
        TextPreviewBox.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        TextPreviewBox.Text = content;
        TextPreviewHost.ScrollToTop();
        TextPreviewHost.Visibility = Visibility.Visible;
    }

    private async Task LoadPdfAsync(string path, int version)
    {
        try
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            PdfDocument doc = await PdfDocument.LoadFromFileAsync(file);
            if (version != Volatile.Read(ref _previewVersion) || doc.PageCount == 0)
            {
                return;
            }

            _pdfDoc = doc;
            _pdfPageIndex = 0;
            FileMetaText.Text += $" · PDF 共 {doc.PageCount} 页";
            ImagePreviewHost.Visibility = Visibility.Visible;
            PdfPagerBar.Visibility = doc.PageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
            await RenderCurrentPdfPageAsync(version);
        }
        catch
        {
            if (version != Volatile.Read(ref _previewVersion)) return;
            if (TryLoadShellThumbnail(path))
            {
                ImagePreviewHost.Visibility = Visibility.Visible;
            }
            else
            {
                ShowGenericInfo(path, File.Exists(path) ? new FileInfo(path) : null);
            }
        }
    }

    private async Task RenderCurrentPdfPageAsync(int version)
    {
        var doc = _pdfDoc;
        if (doc is null || _pdfPageIndex >= doc.PageCount) return;

        try
        {
            using var page = doc.GetPage(_pdfPageIndex);
            using var stream = new InMemoryRandomAccessStream();
            var opts = new PdfPageRenderOptions
            {
                DestinationWidth = 1120
            };
            await page.RenderToStreamAsync(stream, opts);
            if (version != Volatile.Read(ref _previewVersion)) return;

            stream.Seek(0);
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            ms.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            if (version != Volatile.Read(ref _previewVersion)) return;
            ImagePreview.Source = bmp;
            PdfPageInfoText.Text = $"第 {_pdfPageIndex + 1} / {doc.PageCount} 页";
            PdfPrevBtn.IsEnabled = _pdfPageIndex > 0;
            PdfNextBtn.IsEnabled = _pdfPageIndex + 1 < doc.PageCount;
        }
        catch { }
    }

    private bool TryLoadFontSpecimen(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return false;

            var baseUri = new Uri(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, UriKind.Absolute);
            var families = Fonts.GetFontFamilies(path).ToList();
            if (families.Count == 0) return false;

            FontFamily ff = families[0];
            string familyName = ff.FamilyNames.Values.FirstOrDefault() ?? Path.GetFileNameWithoutExtension(path);
            FileMetaText.Text += $" · 字体：{familyName}";

            var fg = Resources["QlFgBrush"] as Brush ?? Brushes.White;
            var subtle = Resources["QlSubtleBrush"] as Brush ?? Brushes.Gray;
            FontPreviewPanel.Children.Clear();

            FontPreviewPanel.Children.Add(new TextBlock
            {
                Text = familyName,
                FontFamily = ff,
                FontSize = 30,
                Foreground = fg,
                Margin = new Thickness(0, 0, 0, 12),
                TextWrapping = TextWrapping.Wrap
            });

            (double Size, string Sample)[] rows =
            [
                (24, "永和九年，岁在癸丑 · AaBbCcDdEeFf"),
                (19, "山川异域，风月同天 · The quick brown fox jumps over the lazy dog."),
                (16, "0123456789  !@#$%^&*()_+-=[]{}|;:',.<>/?"),
                (14, "ABCDEFGHIJKLMNOPQRSTUVWXYZ  abcdefghijklmnopqrstuvwxyz"),
                (12.5, "正文排版示例：TahoeDesk 快速预览支持字体样本、PDF 翻页、Office 文档、压缩包与代码高亮预览。")
            ];

            foreach (var (sz, text) in rows)
            {
                FontPreviewPanel.Children.Add(new TextBlock
                {
                    Text = $"{sz:0.#} px",
                    FontSize = 10.5,
                    Foreground = subtle,
                    Margin = new Thickness(0, 8, 0, 2)
                });
                FontPreviewPanel.Children.Add(new TextBlock
                {
                    Text = text,
                    FontFamily = ff,
                    FontSize = sz,
                    Foreground = fg,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadRtf(string path)
    {
        try
        {
            var doc = new FlowDocument();
            var range = new TextRange(doc.ContentStart, doc.ContentEnd);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            range.Load(fs, DataFormats.Rtf);
            ShowTextContent(range.Text, wrap: true);
            FileMetaText.Text += " · RTF 富文本";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadImage(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 1280;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            ImagePreview.Source = bmp;
            FileMetaText.Text += $" · {bmp.PixelWidth} × {bmp.PixelHeight}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadShellThumbnail(string path)
    {
        try
        {
            var thumb = ExtractShellThumbnail(path, 1024);
            if (thumb is null) return false;
            ImagePreview.Source = thumb;
            FileMetaText.Text += $" · 缩略图预览 {thumb.PixelWidth} × {thumb.PixelHeight}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadText(string path, string ext)
    {
        try
        {
            const int maxBytes = 192 * 1024;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int toRead = (int)Math.Min(fs.Length, maxBytes);
            var buf = new byte[toRead];
            int read = fs.Read(buf, 0, toRead);
            string text = QuickLookContentExtractor.DecodeTextSmart(buf.AsSpan(0, read));

            if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                text = QuickLookContentExtractor.FormatCsvOrTsv(text, ',');
                FileMetaText.Text += " · CSV 表格";
            }
            else if (ext.Equals(".tsv", StringComparison.OrdinalIgnoreCase))
            {
                text = QuickLookContentExtractor.FormatCsvOrTsv(text, '\t');
                FileMetaText.Text += " · TSV 表格";
            }

            if (fs.Length > maxBytes)
            {
                text += "\n\n...（文件较大，仅预览前 192 KB）";
            }

            bool wrap = ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
            ShowTextContent(text, wrap);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TrySniffAndLoadText(string path)
    {
        try
        {
            const int maxBytes = 128 * 1024;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int toRead = (int)Math.Min(fs.Length, maxBytes);
            var buf = new byte[toRead];
            int read = fs.Read(buf, 0, toRead);
            if (!QuickLookContentExtractor.LooksLikePlainText(buf.AsSpan(0, read))) return false;
            string text = QuickLookContentExtractor.DecodeTextSmart(buf.AsSpan(0, read));
            if (fs.Length > maxBytes) text += "\n\n...（仅预览前 128 KB）";
            ShowTextContent(text, wrap: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadMedia(string path)
    {
        try
        {
            MediaPreviewPlayer.Source = new Uri(path, UriKind.Absolute);
            MediaPreviewPlayer.Play();
            _mediaPlaying = true;
            MediaPlayPauseBtn.Content = "暂停";
            _mediaTimer.Start();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ShowGenericInfo(string path, FileInfo? fi)
    {
        GenericInfoHost.Visibility = Visibility.Visible;
        GenericFileIcon.Source = SharedIconCache.GetOrExtract(path, 128);
        GenericTitleText.Text = FileNameText.Text;

        if (fi is not null)
        {
            string extText = string.IsNullOrWhiteSpace(fi.Extension) ? "无扩展名" : fi.Extension.ToUpperInvariant();
            GenericDetailsText.Text = $"类型：{extText}\n大小：{QuickLookContentExtractor.FormatSize(fi.Length)}\n路径：{path}";
        }
        else
        {
            GenericDetailsText.Text = path;
        }
    }

    private void StopAndClearPreview()
    {
        _mediaTimer.Stop();
        try
        {
            MediaPreviewPlayer.Stop();
            MediaPreviewPlayer.Source = null;
        }
        catch { }
        _mediaPlaying = false;
        _pdfDoc = null;
        _pdfPageIndex = 0;
        _currentSheets = null;
        _currentSlides = null;
        _slideIndex = 0;

        if (_shellPreviewHost is not null)
        {
            _shellPreviewHost.UnloadPreview(keepWarm: true);
        }
        LoadingHost.Visibility = Visibility.Collapsed;
        LoadingFileIcon.Source = null;
        ShellPreviewContainer.Visibility = Visibility.Collapsed;
        SheetDataGrid.ItemsSource = null;
        SheetTabsPanel.Children.Clear();
        SheetPreviewHost.Visibility = Visibility.Collapsed;
        RichDocPreviewHost.Document = null;
        RichDocPreviewHost.Visibility = Visibility.Collapsed;
        SlideBulletsPanel.Children.Clear();
        SlideEmbeddedImage.Source = null;
        SlidePreviewHost.Visibility = Visibility.Collapsed;

        ImagePreview.Source = null;
        TextPreviewBox.Text = string.Empty;
        FontPreviewPanel.Children.Clear();

        ImagePreviewHost.Visibility = Visibility.Collapsed;
        PdfPagerBar.Visibility = Visibility.Collapsed;
        FontPreviewHost.Visibility = Visibility.Collapsed;
        TextPreviewHost.Visibility = Visibility.Collapsed;
        MediaPreviewHost.Visibility = Visibility.Collapsed;
        GenericInfoHost.Visibility = Visibility.Collapsed;
    }

    private void UpdateMediaProgress()
    {
        if (MediaPreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            var dur = MediaPreviewPlayer.NaturalDuration.TimeSpan;
            var pos = MediaPreviewPlayer.Position;
            if (dur.TotalSeconds > 0.1)
            {
                MediaSeekSlider.Maximum = dur.TotalSeconds;
                MediaSeekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, dur.TotalSeconds);
            }
            MediaTimeText.Text = $"{pos:mm\\:ss} / {dur:mm\\:ss}";
        }
    }

    private void OnPdfPrevClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is not null && _pdfPageIndex > 0)
        {
            _pdfPageIndex--;
            _ = RenderCurrentPdfPageAsync(Volatile.Read(ref _previewVersion));
        }
    }

    private void OnPdfNextClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is not null && _pdfPageIndex + 1 < _pdfDoc.PageCount)
        {
            _pdfPageIndex++;
            _ = RenderCurrentPdfPageAsync(Volatile.Read(ref _previewVersion));
        }
    }

    private void OnMediaPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_mediaPlaying)
        {
            MediaPreviewPlayer.Pause();
            _mediaPlaying = false;
            MediaPlayPauseBtn.Content = "播放";
        }
        else
        {
            MediaPreviewPlayer.Play();
            _mediaPlaying = true;
            MediaPlayPauseBtn.Content = "暂停";
        }
    }

    private void OnMediaSeekUp(object sender, MouseButtonEventArgs e)
    {
        if (MediaPreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            MediaPreviewPlayer.Position = TimeSpan.FromSeconds(MediaSeekSlider.Value);
        }
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnOpenDefaultClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentPath))
        {
            string target = _currentPath;
            Dismiss();
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Escape)
        {
            e.Handled = true;
            Dismiss();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnOpenDefaultClick(sender, e);
        }
        else if (_pdfDoc is not null && e.Key is Key.Left or Key.PageUp)
        {
            e.Handled = true;
            OnPdfPrevClick(sender, e);
        }
        else if (_pdfDoc is not null && e.Key is Key.Right or Key.PageDown)
        {
            e.Handled = true;
            OnPdfNextClick(sender, e);
        }
        else if (_currentSlides is not null && e.Key is Key.Left or Key.PageUp)
        {
            e.Handled = true;
            OnSlidePrevClick(sender, e);
        }
        else if (_currentSlides is not null && e.Key is Key.Right or Key.PageDown)
        {
            e.Handled = true;
            OnSlideNextClick(sender, e);
        }
    }

    private bool TryLoadShellPreview(string filePath, string ext)
    {
        if (!ShellPreviewHost.TryResolvePreviewHandlerClsid(ext, out _)) return false;

        try
        {
            if (_shellPreviewHost is null)
            {
                _shellPreviewHost = new ShellPreviewHost();
                ShellPreviewContainer.Child = _shellPreviewHost;
            }

            ShellPreviewContainer.Visibility = Visibility.Visible;
            if (!IsVisible) Show();
            UpdateLayout();

            if (_shellPreviewHost.TryLoadFile(filePath))
            {
                FileMetaText.Text += " · 原生文档预览";
                return true;
            }
        }
        catch { }

        _shellPreviewHost?.UnloadPreview();
        ShellPreviewContainer.Visibility = Visibility.Collapsed;
        return false;
    }

    private void ShowSpreadsheetPreview(List<QuickLookContentExtractor.SpreadsheetSheetModel> sheets)
    {
        _currentSheets = sheets;
        SheetTabsPanel.Children.Clear();

        if (sheets.Count > 1)
        {
            SheetTabsScroll.Visibility = Visibility.Visible;
            for (int i = 0; i < sheets.Count; i++)
            {
                int idx = i;
                var btn = new Button
                {
                    Content = sheets[i].Name,
                    Padding = new Thickness(12, 4, 12, 4),
                    Margin = new Thickness(0, 0, 6, 0),
                    FontSize = 11.5,
                    Style = (Style)FindResource("RoundedGlassButtonStyle"),
                    Background = Resources["QlPillBgBrush"] as Brush,
                    Foreground = Resources["QlFgBrush"] as Brush
                };
                btn.Click += (_, _) => BindSpreadsheetSheet(idx);
                SheetTabsPanel.Children.Add(btn);
            }
        }
        else
        {
            SheetTabsScroll.Visibility = Visibility.Collapsed;
        }

        BindSpreadsheetSheet(0);
        SheetPreviewHost.Visibility = Visibility.Visible;
    }

    private void BindSpreadsheetSheet(int index)
    {
        if (_currentSheets is null || index < 0 || index >= _currentSheets.Count) return;
        var sheet = _currentSheets[index];
        var dt = new System.Data.DataTable();
        int maxCols = sheet.Rows.Count > 0 ? Math.Min(50, sheet.Rows.Max(r => r.Length)) : 1;
        if (maxCols < 1) maxCols = 1;

        bool useFirstRowAsHeader = sheet.Rows.Count > 1 && sheet.Rows[0].Any(c => !string.IsNullOrWhiteSpace(c));
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < maxCols; c++)
        {
            string raw = useFirstRowAsHeader && c < sheet.Rows[0].Length && !string.IsNullOrWhiteSpace(sheet.Rows[0][c])
                ? sheet.Rows[0][c]
                : ColumnLetter(c);
            string colName = raw;
            int suffix = 2;
            while (!usedNames.Add(colName))
            {
                colName = $"{raw} ({suffix++})";
            }
            dt.Columns.Add(colName);
        }

        int startRow = useFirstRowAsHeader ? 1 : 0;
        for (int r = startRow; r < sheet.Rows.Count; r++)
        {
            var dr = dt.NewRow();
            var src = sheet.Rows[r];
            for (int c = 0; c < maxCols; c++)
            {
                dr[c] = c < src.Length ? src[c] : string.Empty;
            }
            dt.Rows.Add(dr);
        }

        SheetDataGrid.ItemsSource = dt.DefaultView;
    }

    private static string ColumnLetter(int colIndex)
    {
        string result = string.Empty;
        int n = colIndex + 1;
        while (n > 0)
        {
            n--;
            result = (char)('A' + (n % 26)) + result;
            n /= 26;
        }
        return result;
    }

    private void ShowRichDocxPreview(List<QuickLookContentExtractor.DocxRichBlock> blocks)
    {
        var doc = new FlowDocument
        {
            FontFamily = UiTypography.MacFont,
            FontSize = 13.5,
            LineHeight = 22,
            PagePadding = new Thickness(12, 8, 12, 16)
        };

        var fg = Resources["QlFgBrush"] as Brush ?? Brushes.Black;
        var borderBrush = Resources["QlPillBgBrush"] as Brush ?? Brushes.Gray;

        foreach (var b in blocks)
        {
            if (b.TableRows is { Count: > 0 })
            {
                var table = new Table { CellSpacing = 0, BorderBrush = borderBrush, BorderThickness = new Thickness(1), Margin = new Thickness(0, 8, 0, 12) };
                int cols = b.TableRows.Max(r => r.Length);
                for (int c = 0; c < cols; c++) table.Columns.Add(new TableColumn());
                var group = new TableRowGroup();
                for (int rIdx = 0; rIdx < b.TableRows.Count; rIdx++)
                {
                    var tr = new TableRow();
                    var row = b.TableRows[rIdx];
                    for (int c = 0; c < cols; c++)
                    {
                        var cell = new TableCell(new Paragraph(new Run(c < row.Length ? row[c] : string.Empty)) { Margin = new Thickness(0) })
                        {
                            BorderBrush = borderBrush,
                            BorderThickness = new Thickness(0.5),
                            Padding = new Thickness(8, 5, 8, 5),
                            FontWeight = rIdx == 0 ? FontWeights.SemiBold : FontWeights.Normal
                        };
                        tr.Cells.Add(cell);
                    }
                    group.Rows.Add(tr);
                }
                table.RowGroups.Add(group);
                doc.Blocks.Add(table);
            }
            else if (b.IsHeading)
            {
                var p = new Paragraph(new Run(b.Text))
                {
                    FontSize = b.HeadingLevel == 1 ? 20 : b.HeadingLevel == 2 ? 16.5 : 14.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = fg,
                    Margin = new Thickness(0, 12, 0, 6)
                };
                doc.Blocks.Add(p);
            }
            else
            {
                var p = new Paragraph(new Run(b.Text))
                {
                    Foreground = fg,
                    Margin = new Thickness(0, 0, 0, 7)
                };
                doc.Blocks.Add(p);
            }
        }

        RichDocPreviewHost.Document = doc;
        RichDocPreviewHost.Visibility = Visibility.Visible;
    }

    private void ShowSlideDeckPreview(List<QuickLookContentExtractor.PptxSlideModel> slides)
    {
        _currentSlides = slides;
        _slideIndex = 0;
        SlidePagerBar.Visibility = slides.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        RenderCurrentSlide();
        SlidePreviewHost.Visibility = Visibility.Visible;
    }

    private void RenderCurrentSlide()
    {
        if (_currentSlides is null || _slideIndex < 0 || _slideIndex >= _currentSlides.Count) return;
        var slide = _currentSlides[_slideIndex];
        SlideTitleText.Text = slide.Title;
        SlideBulletsPanel.Children.Clear();
        var fg = Resources["QlFgBrush"] as Brush ?? Brushes.Black;
        var subtle = Resources["QlSubtleBrush"] as Brush ?? Brushes.Gray;

        if (slide.Bullets.Count == 0 && slide.PrimaryImageBytes is null)
        {
            SlideBulletsPanel.Children.Add(new TextBlock
            {
                Text = "（本页无额外正文）",
                FontSize = 13,
                Foreground = subtle
            });
        }
        else
        {
            foreach (var line in slide.Bullets)
            {
                SlideBulletsPanel.Children.Add(new TextBlock
                {
                    Text = $"•  {line}",
                    FontSize = 14,
                    Foreground = fg,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8),
                    LineHeight = 22
                });
            }
        }

        if (slide.PrimaryImageBytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(slide.PrimaryImageBytes, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                SlideEmbeddedImage.Source = bmp;
                SlideEmbeddedImage.Visibility = Visibility.Visible;
            }
            catch
            {
                SlideEmbeddedImage.Source = null;
                SlideEmbeddedImage.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            SlideEmbeddedImage.Source = null;
            SlideEmbeddedImage.Visibility = Visibility.Collapsed;
        }

        SlidePageInfoText.Text = $"第 {_slideIndex + 1} / {_currentSlides.Count} 页";
        SlidePrevBtn.IsEnabled = _slideIndex > 0;
        SlideNextBtn.IsEnabled = _slideIndex + 1 < _currentSlides.Count;
    }

    private void OnSlidePrevClick(object sender, RoutedEventArgs e)
    {
        if (_currentSlides is not null && _slideIndex > 0)
        {
            _slideIndex--;
            RenderCurrentSlide();
        }
    }

    private void OnSlideNextClick(object sender, RoutedEventArgs e)
    {
        if (_currentSlides is not null && _slideIndex + 1 < _currentSlides.Count)
        {
            _slideIndex++;
            RenderCurrentSlide();
        }
    }

    private static BitmapSource? ExtractShellThumbnail(string filePath, int maxSize)
    {
        Guid iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(filePath, 0, ref iid, out IShellItemImageFactory? factory) != 0 || factory is null)
        {
            return null;
        }

        nint hBitmap = 0;
        try
        {
            // SIIGBF_THUMBNAILONLY (0x08) | SIIGBF_BIGGERSIZEOK (0x01) — returns real high-res preview only (never tiny generic file icon!)
            int hr = factory.GetImage(new SIZE(maxSize, maxSize), 0x08 | 0x01, out hBitmap);
            if (hr != 0 || hBitmap == 0) return null;

            var bmp = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, nint.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != 0) DeleteObject(hBitmap);
            try { Marshal.ReleaseComObject(factory); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE(int cx, int cy)
    {
        public int cx = cx;
        public int cy = cy;
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, int flags, out nint phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        nint pbc,
        ref Guid riid,
        out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);
}
