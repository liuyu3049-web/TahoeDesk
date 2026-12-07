using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.QuickLook;

public partial class QuickLookWindow : Window
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff"
    };

    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".yaml", ".yml", ".csv", ".log", ".ini", ".cfg", ".conf",
        ".cs", ".cpp", ".c", ".h", ".hpp", ".py", ".js", ".ts", ".tsx", ".jsx", ".html", ".css",
        ".hlsl", ".ps1", ".cmd", ".bat", ".sh", ".sql", ".xaml", ".csproj", ".sln", ".gitignore"
    };

    private static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".wmv", ".avi", ".mkv", ".mp3", ".wav", ".m4a", ".flac", ".aac", ".wma"
    };

    private readonly DispatcherTimer _mediaTimer;
    private nint _selfHwnd;
    private bool _isDarkMode = true;
    private GlassOpacityPreset _opacityPreset = GlassOpacityPreset.Clear;
    private GlassTintStyle _tintStyle = GlassTintStyle.Clear;
    private string? _currentPath;
    private bool _mediaPlaying;

    public QuickLookWindow(DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _ = sampler;
        InitializeComponent();
        ApplySettings(settings, isDarkMode);

        _mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _mediaTimer.Tick += (_, _) => UpdateMediaProgress();

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(_selfHwnd, _isDarkMode, _opacityPreset, _tintStyle);
        };
    }

    public void ApplySettings(GlassSettings settings, bool isDarkMode)
    {
        bool effectiveDark = settings.GlassTint == GlassTintStyle.Dark || isDarkMode;
        _isDarkMode = effectiveDark;
        _opacityPreset = settings.OpacityPreset;
        _tintStyle = settings.GlassTint;
        RootBackdropGrid.Background = WindowInteropHelperEx.BuildAcrylicTintBrush(isDarkMode, _opacityPreset, _tintStyle);
        WindowInteropHelperEx.ApplyNativeAcrylicGlass(_selfHwnd, effectiveDark, _opacityPreset, _tintStyle);

        static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        Resources["QlFgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        Resources["QlSubtleBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xA4, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8E, 0x12, 0x13, 0x18));
        Resources["QlPillBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
        Resources["QlViewportBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x46, 0x0B, 0x0D, 0x13) : Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
    }

    public void ShowPreview(string filePath, MonitorContext monitor)
    {
        StopAndClearPreview();
        _currentPath = filePath;

        Left = (monitor.Bounds.Left / monitor.DpiScale) + (monitor.WidthDip - Width) * 0.5;
        Top = (monitor.Bounds.Top / monitor.DpiScale) + (monitor.HeightDip - Height) * 0.5;

        bool isDir = Directory.Exists(filePath);
        FileNameText.Text = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(FileNameText.Text)) FileNameText.Text = filePath;

        if (isDir)
        {
            ShowGenericInfo(filePath, isDirectory: true);
        }
        else
        {
            var fi = new FileInfo(filePath);
            string ext = fi.Extension;
            FileMetaText.Text = $"{FormatSize(fi.Length)} · 修改于 {fi.LastWriteTime:yyyy/MM/dd HH:mm}";

            if (ImageExts.Contains(ext) && TryLoadImage(filePath))
            {
                ImagePreview.Visibility = Visibility.Visible;
            }
            else if (TextExts.Contains(ext) && TryLoadText(filePath))
            {
                TextPreviewHost.Visibility = Visibility.Visible;
            }
            else if (MediaExts.Contains(ext) && TryLoadMedia(filePath))
            {
                MediaPreviewHost.Visibility = Visibility.Visible;
            }
            else
            {
                ShowGenericInfo(filePath, isDirectory: false, fi);
            }
        }

        if (!IsVisible) Show();
        Activate();
        Focus();
    }

    public void Dismiss()
    {
        StopAndClearPreview();
        if (IsVisible) Hide();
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

    private bool TryLoadText(string path)
    {
        try
        {
            const int maxBytes = 128 * 1024;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int toRead = (int)Math.Min(fs.Length, maxBytes);
            var buf = new byte[toRead];
            int read = fs.Read(buf, 0, toRead);
            string text = Encoding.UTF8.GetString(buf, 0, read);
            if (fs.Length > maxBytes)
            {
                text += "\n\n...（文件较大，仅预览前 128 KB）";
            }
            TextPreviewBox.Text = text;
            TextPreviewHost.ScrollToTop();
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

    private void ShowGenericInfo(string path, bool isDirectory, FileInfo? fi = null)
    {
        GenericInfoHost.Visibility = Visibility.Visible;
        GenericFileIcon.Source = SharedIconCache.GetOrExtract(path, 128);
        GenericTitleText.Text = FileNameText.Text;

        if (isDirectory)
        {
            var di = new DirectoryInfo(path);
            int itemCount = 0;
            try { itemCount = di.EnumerateFileSystemInfos().GetEnumerator() is { } e ? CountUpTo(di, 500) : 0; } catch { }
            string countStr = itemCount >= 500 ? "500+ 项" : $"{itemCount} 项";
            FileMetaText.Text = $"文件夹 · {countStr} · 修改于 {di.LastWriteTime:yyyy/MM/dd HH:mm}";
            GenericDetailsText.Text = path;
        }
        else if (fi is not null)
        {
            GenericDetailsText.Text = $"类型：{fi.Extension.ToUpperInvariant()}\n大小：{FormatSize(fi.Length)}\n路径：{path}";
        }
    }

    private static int CountUpTo(DirectoryInfo di, int cap)
    {
        int n = 0;
        foreach (var _ in di.EnumerateFileSystemInfos())
        {
            if (++n >= cap) break;
        }
        return n;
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
        ImagePreview.Source = null;
        TextPreviewBox.Text = string.Empty;
        ImagePreview.Visibility = Visibility.Collapsed;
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
        else if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            OnOpenDefaultClick(sender, e);
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.00} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }
}
