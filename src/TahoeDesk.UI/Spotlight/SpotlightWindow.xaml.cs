using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Search;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Spotlight;

public partial class SpotlightWindow : Window
{
    private readonly SpotlightSearchEngine _engine = new();
    private ClipboardHistoryStore? _clipboardStore;
    private ClipboardWatcher? _clipboardWatcher;

    private IReadOnlyList<InstalledAppEntry> _apps = [];
    private IReadOnlyList<IndexedFileEntry> _files = [];
    private IReadOnlyList<SpotlightResult> _results = [];
    private readonly List<Border> _rowVisuals = [];
    private SpotlightFilterMode _filterMode = SpotlightFilterMode.All;
    private nint _previousForegroundHwnd;
    private nint _selfHwnd;
    private int _selectedIndex;
    private bool _isDarkMode = true;
    private GlassOpacityPreset _opacityPreset = GlassOpacityPreset.Clear;
    private GlassTintStyle _tintStyle = GlassTintStyle.Clear;

    public SpotlightWindow(DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _ = sampler;
        InitializeComponent();
        ApplySettings(settings, isDarkMode);

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(_selfHwnd, _isDarkMode, _opacityPreset, _tintStyle);
        };
    }

    public event Action<string>? SystemCommandRequested;
    public event Action<nint, ClipboardEntry>? ClipboardPasteRequested;

    public void AttachClipboard(ClipboardHistoryStore store, ClipboardWatcher watcher)
    {
        _clipboardStore = store;
        _clipboardWatcher = watcher;
    }

    public void UpdateIndex(IReadOnlyList<InstalledAppEntry> apps, IReadOnlyList<IndexedFileEntry> files)
    {
        _apps = apps;
        _files = files;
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

        Resources["SpotFgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        Resources["SpotSubtleBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xA4, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x90, 0x12, 0x13, 0x18));
        Resources["SpotDividerBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x22, 0x00, 0x00, 0x00));
        Resources["SpotBadgeBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x00, 0x00, 0x00));
        Resources["SpotSelectedBrush"] = Frozen(Color.FromArgb(0xE8, 0x0A, 0x84, 0xFF));
    }

    private void HideAndReleaseVisuals()
    {
        Hide();
        ResultsListPanel.Children.Clear();
        _rowVisuals.Clear();
        _results = [];
    }

    public void ToggleOnMonitor(MonitorContext monitor, SpotlightFilterMode initialFilter = SpotlightFilterMode.All, nint previousForegroundHwnd = 0)
    {
        if (IsVisible && _filterMode == initialFilter)
        {
            HideAndReleaseVisuals();
            return;
        }

        _previousForegroundHwnd = previousForegroundHwnd != 0 ? previousForegroundHwnd : WindowTracker.GetCurrentForegroundHwnd();
        _filterMode = initialFilter;
        Left = (monitor.Bounds.Left / monitor.DpiScale) + (monitor.WidthDip - Width) * 0.5;
        Top = (monitor.Bounds.Top / monitor.DpiScale) + Math.Max(72, monitor.HeightDip * 0.20);

        QueryBox.Text = string.Empty;
        PlaceholderText.Visibility = Visibility.Visible;
        UpdateFilterPillVisuals();
        RefreshSearchResults();

        Show();
        WindowInteropHelperEx.ApplyNativeAcrylicGlass(_selfHwnd, _isDarkMode, _opacityPreset, _tintStyle);
        Activate();
        QueryBox.Focus();
    }

    private void SetFilter(SpotlightFilterMode mode)
    {
        _filterMode = mode;
        UpdateFilterPillVisuals();
        RefreshSearchResults();
        QueryBox.Focus();
    }

    private void OnFilterAllClick(object sender, MouseButtonEventArgs e) => SetFilter(SpotlightFilterMode.All);
    private void OnFilterAppsClick(object sender, MouseButtonEventArgs e) => SetFilter(SpotlightFilterMode.Apps);
    private void OnFilterClipClick(object sender, MouseButtonEventArgs e) => SetFilter(SpotlightFilterMode.Clipboard);

    private void UpdateFilterPillVisuals()
    {
        var activeBg = Resources["SpotSelectedBrush"] as Brush ?? Brushes.DodgerBlue;
        var idleBg = Resources["SpotBadgeBgBrush"] as Brush ?? Brushes.Transparent;
        var subtleFg = Resources["SpotSubtleBrush"] as Brush ?? Brushes.Gray;

        void StylePill(Border b, bool active)
        {
            b.Background = active ? activeBg : idleBg;
            if (b.Child is TextBlock tb)
            {
                tb.Foreground = active ? Brushes.White : subtleFg;
            }
        }

        StylePill(FilterAllPill, _filterMode == SpotlightFilterMode.All);
        StylePill(FilterAppsPill, _filterMode == SpotlightFilterMode.Apps);
        StylePill(FilterClipPill, _filterMode == SpotlightFilterMode.Clipboard);
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible) HideAndReleaseVisuals();
    }

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(QueryBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RefreshSearchResults();
    }

    private void RefreshSearchResults()
    {
        string q = QueryBox.Text;
        if (string.IsNullOrWhiteSpace(q) && _filterMode is SpotlightFilterMode.All or SpotlightFilterMode.Apps)
        {
            ResultsPane.Visibility = Visibility.Collapsed;
            _results = [];
            _rowVisuals.Clear();
            return;
        }

        var clipItems = _clipboardStore?.GetSnapshot();
        _results = _engine.Search(q, _apps, _files, maxResults: 14, clipboardItems: clipItems, filter: _filterMode);
        _selectedIndex = 0;
        RenderResults();
    }

    private void RenderResults()
    {
        ResultsListPanel.Children.Clear();
        _rowVisuals.Clear();

        if (_results.Count == 0)
        {
            ResultsPane.Visibility = Visibility.Collapsed;
            return;
        }

        ResultsPane.Visibility = Visibility.Visible;

        for (int i = 0; i < _results.Count; i++)
        {
            int idx = i;
            var item = _results[i];
            var row = BuildResultRow(item, idx);
            _rowVisuals.Add(row);
            ResultsListPanel.Children.Add(row);
        }

        UpdateSelectionVisuals();
    }

    private Border BuildResultRow(SpotlightResult item, int index)
    {
        var dock = new DockPanel { LastChildFill = true };
        var icon = BuildResultIcon(item, size: 22);
        DockPanel.SetDock(icon, System.Windows.Controls.Dock.Left);
        dock.Children.Add(icon);

        var kindTag = new TextBlock
        {
            Text = KindLabel(item.Kind),
            FontSize = 10.5,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = Resources["SpotSubtleBrush"] as Brush ?? Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0)
        };
        DockPanel.SetDock(kindTag, System.Windows.Controls.Dock.Right);
        dock.Children.Add(kindTag);

        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 13.5,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = Resources["SpotFgBrush"] as Brush ?? Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        dock.Children.Add(title);

        var row = new Border
        {
            Height = 36,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 1, 0, 1),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Tag = (title, kindTag),
            Child = dock
        };

        row.MouseEnter += (_, _) =>
        {
            _selectedIndex = index;
            UpdateSelectionVisuals();
        };
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _selectedIndex = index;
            ExecuteSelected(revealInExplorer: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
        };

        return row;
    }

    private void UpdateSelectionVisuals()
    {
        var selBrush = Resources["SpotSelectedBrush"] as Brush ?? Brushes.DodgerBlue;
        var fgBrush = Resources["SpotFgBrush"] as Brush ?? Brushes.White;
        var subBrush = Resources["SpotSubtleBrush"] as Brush ?? Brushes.Gray;

        for (int i = 0; i < _rowVisuals.Count; i++)
        {
            bool selected = i == _selectedIndex;
            var row = _rowVisuals[i];
            row.Background = selected ? selBrush : Brushes.Transparent;
            if (row.Tag is ValueTuple<TextBlock, TextBlock> texts)
            {
                texts.Item1.Foreground = selected ? Brushes.White : fgBrush;
                texts.Item2.Foreground = selected ? new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)) : subBrush;
            }
        }

        if (_selectedIndex >= 0 && _selectedIndex < _results.Count)
        {
            var cur = _results[_selectedIndex];
            if (cur.Kind == SpotlightResultKind.Clipboard && _clipboardStore?.FindById(cur.Payload) is { } clip)
            {
                if (clip.Kind == ClipboardEntryKind.Image && clip.ImagePngBytes is { Length: > 0 } png)
                {
                    PreviewIconHost.Content = BuildClipboardImagePreview(png);
                    PreviewTitle.FontSize = 15;
                    PreviewTitle.Text = clip.PreviewTitle;
                    PreviewSubtitle.Text = $"捕获于 {clip.CapturedAt:HH:mm:ss}";
                }
                else
                {
                    PreviewIconHost.Content = BuildResultIcon(cur, size: 42);
                    PreviewTitle.FontSize = 13.5;
                    string snippet = clip.FullText ?? clip.PreviewTitle;
                    PreviewTitle.Text = snippet.Length > 220 ? snippet[..220] + "…" : snippet;
                    PreviewSubtitle.Text = $"{(clip.FullText?.Length ?? 0)} 个字符 · {clip.CapturedAt:HH:mm:ss}";
                }
                PreviewHint.Text = "Enter 复制并自动粘贴到上一个窗口";
            }
            else
            {
                bool isCalc = cur.Kind == SpotlightResultKind.Calculator;
                PreviewIconHost.Content = BuildResultIcon(cur, size: isCalc ? 48 : 64);
                PreviewTitle.FontSize = isCalc ? 30 : 20;
                PreviewTitle.Text = cur.Title;
                PreviewSubtitle.Text = cur.Subtitle;
                PreviewHint.Text = cur.Kind switch
                {
                    SpotlightResultKind.Calculator => "Enter 复制结果到剪贴板",
                    SpotlightResultKind.SystemCommand => "Enter 立即执行系统命令",
                    SpotlightResultKind.WebSearch => "Enter 使用默认浏览器搜索",
                    _ => "Enter 打开 · Ctrl+Enter 在资源管理器中显示"
                };
            }
        }
    }

    private static UIElement BuildClipboardImagePreview(byte[] pngBytes)
    {
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            return new Border
            {
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                MaxWidth = 240,
                MaxHeight = 148,
                Child = new Image { Source = bmp, Stretch = Stretch.Uniform }
            };
        }
        catch
        {
            return new TextBlock { Text = "🖼", FontSize = 40 };
        }
    }

    private UIElement BuildResultIcon(SpotlightResult item, double size)
    {
        if (item.Kind == SpotlightResultKind.WebSearch)
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size * 0.24),
                Background = new LinearGradientBrush(Color.FromRgb(0x32, 0xAD, 0xE6), Color.FromRgb(0x0A, 0x84, 0xFF), 90),
                Child = new TextBlock
                {
                    Text = "⌕",
                    FontSize = size * 0.56,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        if (item.Kind == SpotlightResultKind.Calculator)
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size * 0.24),
                Background = new LinearGradientBrush(Color.FromRgb(0xFF, 0x9F, 0x0A), Color.FromRgb(0xFF, 0x6B, 0x00), 90),
                Child = new TextBlock
                {
                    Text = "=",
                    FontSize = size * 0.54,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        if (item.Kind == SpotlightResultKind.Clipboard)
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size * 0.24),
                Background = new LinearGradientBrush(Color.FromRgb(0x30, 0xD1, 0x58), Color.FromRgb(0x0A, 0x84, 0xFF), 90),
                Child = new TextBlock
                {
                    Text = "📋",
                    FontSize = size * 0.48,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        if (item.Kind == SpotlightResultKind.SystemCommand)
        {
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(size * 0.24),
                Background = new LinearGradientBrush(Color.FromRgb(0x5E, 0x5C, 0xE6), Color.FromRgb(0x0A, 0x84, 0xFF), 90),
                Child = new TextBlock
                {
                    Text = "⌘",
                    FontSize = size * 0.50,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        string? path = item.IconPath ?? item.Payload;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var bmp = SharedIconCache.GetOrExtract(path, 96);
            if (bmp is not null)
            {
                var img = new Image
                {
                    Source = bmp,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
                return img;
            }
        }

        return new Ellipse
        {
            Width = size * 0.85,
            Height = size * 0.85,
            Fill = new SolidColorBrush(_isDarkMode ? Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x44, 0x00, 0x00, 0x00))
        };
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (e.Key == Key.D1) { SetFilter(SpotlightFilterMode.All); e.Handled = true; return; }
            if (e.Key == Key.D2) { SetFilter(SpotlightFilterMode.Apps); e.Handled = true; return; }
            if (e.Key == Key.D3) { SetFilter(SpotlightFilterMode.Clipboard); e.Handled = true; return; }
        }

        if (_results.Count == 0) return;

        if (e.Key == Key.Down)
        {
            _selectedIndex = (_selectedIndex + 1) % _results.Count;
            UpdateSelectionVisuals();
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            _selectedIndex = (_selectedIndex - 1 + _results.Count) % _results.Count;
            UpdateSelectionVisuals();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Return)
        {
            ExecuteSelected(revealInExplorer: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
            e.Handled = true;
        }
    }

    private void ExecuteSelected(bool revealInExplorer)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count) return;
        var item = _results[_selectedIndex];
        Hide();

        switch (item.Kind)
        {
            case SpotlightResultKind.Calculator:
                try
                {
                    _clipboardWatcher?.SuppressBriefly();
                    Clipboard.SetDataObject(item.Payload, true);
                }
                catch { }
                return;
            case SpotlightResultKind.Clipboard:
                if (_clipboardStore?.FindById(item.Payload) is { } clip)
                {
                    _clipboardWatcher?.SuppressBriefly(1000);
                    ClipboardPasteRequested?.Invoke(_previousForegroundHwnd, clip);
                }
                return;
            case SpotlightResultKind.SystemCommand:
                SystemCommandRequested?.Invoke(item.Payload);
                return;
            case SpotlightResultKind.WebSearch:
                try
                {
                    string url = $"https://www.bing.com/search?q={Uri.EscapeDataString(item.Payload)}";
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch { }
                return;
            case SpotlightResultKind.Application:
            case SpotlightResultKind.File:
                try
                {
                    if (revealInExplorer && (File.Exists(item.Payload) || Directory.Exists(item.Payload)))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Payload}\"") { UseShellExecute = true });
                    }
                    else if (item.Payload.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", item.Payload) { UseShellExecute = true });
                    }
                    else
                    {
                        string? workDir = System.IO.Path.GetDirectoryName(item.Payload);
                        Process.Start(new ProcessStartInfo(item.Payload)
                        {
                            UseShellExecute = true,
                            WorkingDirectory = !string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir) ? workDir : string.Empty
                        });
                    }
                }
                catch { }
                return;
        }
    }

    private static string KindLabel(SpotlightResultKind kind) => kind switch
    {
        SpotlightResultKind.Calculator => "计算",
        SpotlightResultKind.Clipboard => "剪贴板",
        SpotlightResultKind.Application => "应用",
        SpotlightResultKind.SystemCommand => "命令",
        SpotlightResultKind.File => "文件",
        SpotlightResultKind.WebSearch => "网页",
        _ => string.Empty
    };
}
