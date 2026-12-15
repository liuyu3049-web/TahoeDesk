using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Shelf;

public partial class FileShelfWindow : Window
{
    private sealed record ShelfItem(string DisplayName, string Payload, bool IsFile);

    private readonly List<ShelfItem> _items = [];
    private readonly DxgiBackdropSampler _sampler;
    private nint _selfHwnd;
    private Point _dragStartPoint;
    private bool _dragAllArmed;
    private ShelfItem? _dragSingleItem;
    private bool _isDarkMode = true;
    private GlassOpacityPreset _preset = GlassOpacityPreset.Clear;
    private GlassTintStyle _tintStyle = GlassTintStyle.Clear;

    public FileShelfWindow(DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _sampler = sampler;
        InitializeComponent();
        ApplySettings(settings, isDarkMode);

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(_selfHwnd);
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(_selfHwnd, _isDarkMode, _preset, _tintStyle);
        };
    }

    public void ApplySettings(GlassSettings settings, bool isDarkMode)
    {
        bool effectiveDark = settings.GlassTint == GlassTintStyle.Dark || isDarkMode;
        _isDarkMode = effectiveDark;
        _preset = settings.OpacityPreset;
        _tintStyle = settings.GlassTint;
        if (_selfHwnd != 0)
        {
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(_selfHwnd, effectiveDark, _preset, _tintStyle);
        }
        ShellCard.Background = WindowInteropHelperEx.BuildAcrylicTintBrush(effectiveDark, _preset, _tintStyle);

        static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        Resources["ShelfFgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0C, 0x0E, 0x14));
        Resources["ShelfSubtleBrush"] = Frozen(effectiveDark ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xA4, 0x14, 0x18, 0x22));
        Resources["ShelfPillBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
        Resources["ShelfDropBgBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        Resources["ShelfBorderBrush"] = Frozen(effectiveDark ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0x00, 0x00, 0x00));
    }

    public void SummonNearPoint(int screenPxX, int screenPxY, MonitorContext monitor)
    {
        _ = _sampler;
        double scale = Math.Max(0.5, monitor.DpiScale);
        double monL = monitor.Bounds.Left / scale;
        double monT = monitor.Bounds.Top / scale;
        double monR = monitor.Bounds.Right / scale;
        double monB = monitor.Bounds.Bottom / scale;

        double targetL = (screenPxX / scale) - Width * 0.5;
        double targetT = (screenPxY / scale) - 60;
        Left = Math.Clamp(targetL, monL + 14, Math.Max(monL + 14, monR - Width - 14));
        Top = Math.Clamp(targetT, monT + 38, Math.Max(monT + 38, monB - 240));

        if (!IsVisible) Show();
        WindowInteropHelperEx.EnsureTopmost(_selfHwnd != 0 ? _selfHwnd : new WindowInteropHelper(this).Handle);
    }

    public void ToggleOnMonitor(MonitorContext monitor)
    {
        if (IsVisible)
        {
            Hide();
            return;
        }

        double scale = Math.Max(0.5, monitor.DpiScale);
        Left = (monitor.Bounds.Right / scale) - Width - 20;
        Top = (monitor.Bounds.Top / scale) + Math.Max(90, monitor.HeightDip * 0.28);
        Show();
        WindowInteropHelperEx.EnsureTopmost(_selfHwnd != 0 ? _selfHwnd : new WindowInteropHelper(this).Handle);
    }

    public void AddExternalFiles(IEnumerable<string> paths)
    {
        bool changed = false;
        foreach (string p in paths)
        {
            if (string.IsNullOrWhiteSpace(p) || (!File.Exists(p) && !Directory.Exists(p))) continue;
            if (_items.Any(i => i.IsFile && string.Equals(i.Payload, p, StringComparison.OrdinalIgnoreCase))) continue;
            string name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) name = p;
            _items.Add(new ShelfItem(name, p, IsFile: true));
            changed = true;
        }
        if (changed) RebuildList();
    }

    private void OnShelfDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnShelfDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            AddExternalFiles(files);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.UnicodeText) && e.Data.GetData(DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
        {
            string trimmed = text.Trim();
            string label = trimmed.Replace("\r\n", " ").Replace('\n', ' ');
            if (label.Length > 34) label = label[..34] + "…";
            _items.Add(new ShelfItem($"“{label}”", trimmed, IsFile: false));
            RebuildList();
        }
    }

    private void RebuildList()
    {
        ItemsListPanel.Children.Clear();

        if (_items.Count == 0)
        {
            EmptyDropZone.Visibility = Visibility.Visible;
            ItemsScroll.Visibility = Visibility.Collapsed;
            FooterActions.Visibility = Visibility.Collapsed;
            CountBadge.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyDropZone.Visibility = Visibility.Collapsed;
        ItemsScroll.Visibility = Visibility.Visible;
        FooterActions.Visibility = Visibility.Visible;
        CountBadge.Visibility = Visibility.Visible;
        CountText.Text = _items.Count.ToString();

        var fg = Resources["ShelfFgBrush"] as Brush ?? Brushes.White;
        var pillBg = Resources["ShelfDropBgBrush"] as Brush ?? Brushes.Transparent;

        foreach (var item in _items)
        {
            var captured = item;
            var dock = new DockPanel { LastChildFill = true };

            var rmBtn = new Button
            {
                Content = "×",
                Style = Application.Current.TryFindResource("RoundedGlassButtonStyle") as Style,
                Width = 20,
                Height = 20,
                FontSize = 11,
                Background = Brushes.Transparent,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center
            };
            rmBtn.Click += (_, _) =>
            {
                _items.Remove(captured);
                RebuildList();
            };
            DockPanel.SetDock(rmBtn, System.Windows.Controls.Dock.Right);
            dock.Children.Add(rmBtn);

            UIElement iconEl;
            if (item.IsFile && SharedIconCache.GetOrExtract(item.Payload, 48) is { } bmp)
            {
                iconEl = new Image { Source = bmp, Width = 20, Height = 20, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 8, 0) };
            }
            else
            {
                iconEl = new TextBlock { Text = "📝", FontSize = 14, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            }
            DockPanel.SetDock(iconEl, System.Windows.Controls.Dock.Left);
            dock.Children.Add(iconEl);

            var title = new TextBlock
            {
                Text = item.DisplayName,
                FontSize = 12,
                Foreground = fg,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            dock.Children.Add(title);

            var row = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = pillBg,
                Padding = new Thickness(8, 6, 6, 6),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = Cursors.Hand,
                ToolTip = "按住可直接拖出到其它窗口",
                Child = dock
            };

            row.PreviewMouseLeftButtonDown += (_, args) =>
            {
                _dragStartPoint = args.GetPosition(this);
                _dragSingleItem = captured;
            };
            row.PreviewMouseMove += (_, args) =>
            {
                if (_dragSingleItem is null || args.LeftButton != MouseButtonState.Pressed) return;
                var delta = args.GetPosition(this) - _dragStartPoint;
                if (Math.Abs(delta.X) > 6 || Math.Abs(delta.Y) > 6)
                {
                    var target = _dragSingleItem;
                    _dragSingleItem = null;
                    StartDragOut([target]);
                }
            };

            ItemsListPanel.Children.Add(row);
        }
    }

    private void OnDragAllMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(this);
        _dragAllArmed = true;
    }

    private void OnDragAllMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragAllArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(this) - _dragStartPoint;
        if (Math.Abs(delta.X) > 5 || Math.Abs(delta.Y) > 5)
        {
            _dragAllArmed = false;
            StartDragOut(_items.ToList());
        }
    }

    private void StartDragOut(IReadOnlyList<ShelfItem> itemsToDrag)
    {
        if (itemsToDrag.Count == 0) return;

        var data = new DataObject();
        var files = itemsToDrag.Where(i => i.IsFile && (File.Exists(i.Payload) || Directory.Exists(i.Payload))).Select(i => i.Payload).ToArray();
        if (files.Length > 0)
        {
            var sc = new StringCollection();
            sc.AddRange(files);
            data.SetFileDropList(sc);
        }
        else
        {
            string joined = string.Join(Environment.NewLine, itemsToDrag.Select(i => i.Payload));
            data.SetText(joined);
        }

        try
        {
            DragDrop.DoDragDrop(this, data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch { }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _items.Clear();
        RebuildList();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Hide();
}
