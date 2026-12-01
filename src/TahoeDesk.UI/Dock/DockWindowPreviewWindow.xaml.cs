using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Dock;

/// <summary>
/// Live DWM-thumbnail Dock hover window preview strip (macOS App Exposé / Atrium style).
/// Uses a non-layered Win11 Acrylic rounded window so DwmRegisterThumbnail composites live
/// 60fps zero-copy window previews directly on the GPU with zero extra VRAM or CPU capture!
/// </summary>
public partial class DockWindowPreviewWindow : Window, IDisposable
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic glass backdrop
    private const uint WM_CLOSE = 0x0010;

    private const uint DWM_TNP_RECTDESTINATION = 0x00000001;
    private const uint DWM_TNP_OPACITY = 0x00000004;
    private const uint DWM_TNP_VISIBLE = 0x00000008;
    private const uint DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    private sealed class ThumbnailSlot
    {
        public required nint TargetHwnd { get; init; }
        public required Border ThumbnailHost { get; init; }
        public nint ThumbHandle { get; set; }
    }

    private readonly List<ThumbnailSlot> _activeThumbs = [];
    private readonly DispatcherTimer _hideGraceTimer;
    private bool _isPointerInside;
    private bool _isDarkMode = true;
    private nint _selfHwnd;
    private string? _activeItemId;
    private bool _disposed;

    public DockWindowPreviewWindow()
    {
        InitializeComponent();

        _hideGraceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _hideGraceTimer.Tick += (_, _) =>
        {
            _hideGraceTimer.Stop();
            if (!_isPointerInside)
            {
                HidePreview();
            }
        };

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(_selfHwnd);
            ApplyDwmGlassChrome(_isDarkMode);
        };
    }

    public event Action<nint>? WindowSelected;
    public event Action<nint>? WindowClosed;

    public bool IsPointerInside => _isPointerInside;
    public string? ActiveItemId => IsVisible ? _activeItemId : null;

    public void ShowForWindows(
        MonitorContext monitor,
        string itemId,
        IReadOnlyList<WindowInfo> windows,
        BitmapSource? appIcon,
        double anchorCenterXDip,
        double anchorTopYDip,
        bool isDarkMode)
    {
        if (_disposed || windows.Count == 0)
        {
            HidePreview();
            return;
        }

        _hideGraceTimer.Stop();
        _activeItemId = itemId;
        _isDarkMode = isDarkMode;

        UnregisterAllThumbnails();
        CardsPanel.Children.Clear();

        var fgBrush = Freeze(isDarkMode ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        var cardBg = Freeze(isDarkMode ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        var cardHoverBg = Freeze(isDarkMode ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8A, 0xFF, 0xFF, 0xFF));
        var cardBorder = Freeze(isDarkMode ? Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
        var thumbBg = Freeze(isDarkMode ? Color.FromArgb(0x40, 0x0E, 0x10, 0x16) : Color.FromArgb(0x30, 0x00, 0x00, 0x00));
        var closeBg = Freeze(Color.FromArgb(0xD8, 0xFF, 0x3B, 0x30));

        Background = Brushes.Transparent;

        int maxCards = Math.Min(windows.Count, 5);
        for (int i = 0; i < maxCards; i++)
        {
            var win = windows[i];
            var card = BuildWindowCard(win, appIcon, fgBrush, cardBg, cardHoverBg, cardBorder, thumbBg, closeBg, i < maxCards - 1);
            CardsPanel.Children.Add(card);
        }

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        ApplyDwmGlassChrome(isDarkMode);
        UpdateLayout();

        double monLeftDip = monitor.Bounds.Left / monitor.DpiScale;
        double monRightDip = monitor.Bounds.Right / monitor.DpiScale;
        double monTopDip = monitor.Bounds.Top / monitor.DpiScale;

        void PositionAndBind()
        {
            if (!IsVisible) return;
            UpdateLayout();
            double w = ActualWidth > 10 ? ActualWidth : (maxCards * 204 + 16);
            double h = ActualHeight > 10 ? ActualHeight : 156;
            Left = Math.Round(Math.Clamp(anchorCenterXDip - w * 0.5, monLeftDip + 10, Math.Max(monLeftDip + 10, monRightDip - w - 10)));
            Top = Math.Round(Math.Max(monTopDip + 36, anchorTopYDip - h - 10));
            Opacity = 1;
            BindAllDwmThumbnails();
        }

        PositionAndBind();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, PositionAndBind);
    }

    public void ScheduleHide()
    {
        if (!IsVisible) return;
        _hideGraceTimer.Stop();
        _hideGraceTimer.Start();
    }

    public void UpdateAnchorCenterX(MonitorContext monitor, double anchorCenterXDip)
    {
        if (!IsVisible || ActualWidth < 10) return;
        double monLeftDip = monitor.Bounds.Left / monitor.DpiScale;
        double monRightDip = monitor.Bounds.Right / monitor.DpiScale;
        double targetLeft = Math.Round(Math.Clamp(anchorCenterXDip - ActualWidth * 0.5, monLeftDip + 10, Math.Max(monLeftDip + 10, monRightDip - ActualWidth - 10)));
        if (Math.Abs(Left - targetLeft) >= 1.0)
        {
            Left = targetLeft;
        }
    }

    public void CancelPendingHide()
    {
        _hideGraceTimer.Stop();
    }

    public void HidePreview()
    {
        _hideGraceTimer.Stop();
        _isPointerInside = false;
        _activeItemId = null;
        UnregisterAllThumbnails();
        if (IsVisible)
        {
            Hide();
        }
    }

    private Border BuildWindowCard(
        WindowInfo win,
        BitmapSource? appIcon,
        Brush fgBrush,
        Brush cardBg,
        Brush cardHoverBg,
        Brush cardBorder,
        Brush thumbBg,
        Brush closeBg,
        bool addRightMargin)
    {
        var closeBtn = new Button
        {
            Content = "✕",
            Width = 18,
            Height = 18,
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Background = closeBg,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Opacity = 0.0,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "关闭此窗口"
        };
        var closeTpl = new ControlTemplate(typeof(Button));
        var closeBorder = new FrameworkElementFactory(typeof(Border));
        closeBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        closeBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        var closeCp = new FrameworkElementFactory(typeof(ContentPresenter));
        closeCp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        closeCp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        closeBorder.AppendChild(closeCp);
        closeTpl.VisualTree = closeBorder;
        closeBtn.Template = closeTpl;

        nint targetHwnd = win.Hwnd;
        closeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            PostMessageW(targetHwnd, WM_CLOSE, 0, 0);
            WindowClosed?.Invoke(targetHwnd);
            HidePreview();
        };

        var header = new DockPanel { Height = 22, Margin = new Thickness(2, 0, 2, 6), LastChildFill = true };
        DockPanel.SetDock(closeBtn, System.Windows.Controls.Dock.Right);
        header.Children.Add(closeBtn);

        if (appIcon is not null)
        {
            var ico = new Image
            {
                Source = appIcon,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            RenderOptions.SetBitmapScalingMode(ico, BitmapScalingMode.HighQuality);
            DockPanel.SetDock(ico, System.Windows.Controls.Dock.Left);
            header.Children.Add(ico);
        }

        string titleText = string.IsNullOrWhiteSpace(win.Title) ? win.AppDisplayName : win.Title;
        header.Children.Add(new TextBlock
        {
            Text = titleText,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = fgBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        var thumbHost = new Border
        {
            Width = 184,
            Height = 104,
            CornerRadius = new CornerRadius(7),
            Background = thumbBg
        };

        _activeThumbs.Add(new ThumbnailSlot { TargetHwnd = targetHwnd, ThumbnailHost = thumbHost });

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(thumbHost);

        var card = new Border
        {
            Width = 198,
            Padding = new Thickness(7, 6, 7, 7),
            Margin = addRightMargin ? new Thickness(0, 0, 8, 0) : new Thickness(0),
            CornerRadius = new CornerRadius(11),
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(0.8),
            Cursor = Cursors.Hand,
            Child = stack
        };

        card.MouseEnter += (_, _) =>
        {
            card.Background = cardHoverBg;
            closeBtn.Opacity = 1.0;
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = cardBg;
            closeBtn.Opacity = 0.0;
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            WindowSelected?.Invoke(targetHwnd);
            HidePreview();
        };

        return card;
    }

    private void BindAllDwmThumbnails()
    {
        if (!IsVisible || _selfHwnd == 0 || _activeThumbs.Count == 0) return;

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return;
        double dpiX = source.CompositionTarget.TransformToDevice.M11;
        double dpiY = source.CompositionTarget.TransformToDevice.M22;

        foreach (var slot in _activeThumbs)
        {
            if (slot.TargetHwnd == 0 || !IsWindow(slot.TargetHwnd)) continue;
            nint hThumb = slot.ThumbHandle;
            if (hThumb == 0)
            {
                if (DwmRegisterThumbnail(_selfHwnd, slot.TargetHwnd, out hThumb) != 0 || hThumb == 0) continue;
                slot.ThumbHandle = hThumb;
            }

            try
            {
                Point rel = slot.ThumbnailHost.TransformToAncestor(this).Transform(new Point(0, 0));
                int boxLeft = (int)Math.Round(rel.X * dpiX) + 2;
                int boxTop = (int)Math.Round(rel.Y * dpiY) + 2;
                int boxW = Math.Max(16, (int)Math.Round(slot.ThumbnailHost.ActualWidth * dpiX) - 4);
                int boxH = Math.Max(16, (int)Math.Round(slot.ThumbnailHost.ActualHeight * dpiY) - 4);

                int dstL = boxLeft, dstT = boxTop, dstR = boxLeft + boxW, dstB = boxTop + boxH;
                if (DwmQueryThumbnailSourceSize(hThumb, out PSIZE srcSize) == 0 && srcSize.x > 0 && srcSize.y > 0)
                {
                    double scale = Math.Min((double)boxW / srcSize.x, (double)boxH / srcSize.y);
                    int fitW = Math.Max(16, (int)Math.Round(srcSize.x * scale));
                    int fitH = Math.Max(16, (int)Math.Round(srcSize.y * scale));
                    dstL = boxLeft + (boxW - fitW) / 2;
                    dstT = boxTop + (boxH - fitH) / 2;
                    dstR = dstL + fitW;
                    dstB = dstT + fitH;
                }

                var props = new DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE | DWM_TNP_SOURCECLIENTAREAONLY,
                    rcDestination = new RECT { Left = dstL, Top = dstT, Right = dstR, Bottom = dstB },
                    opacity = 255,
                    fVisible = true,
                    fSourceClientAreaOnly = false
                };
                DwmUpdateThumbnailProperties(hThumb, ref props);
            }
            catch { }
        }
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var slot in _activeThumbs)
        {
            if (slot.ThumbHandle != 0)
            {
                try { DwmUnregisterThumbnail(slot.ThumbHandle); } catch { }
                slot.ThumbHandle = 0;
            }
        }
        _activeThumbs.Clear();
    }

    private void ApplyDwmGlassChrome(bool isDark)
    {
        if (_selfHwnd == 0) return;
        try
        {
            int dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            int backdrop = DWMSBT_TRANSIENTWINDOW;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

            int borderColor = isDark ? 0x004A4644 : 0x00D8D4D0;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch { }
    }

    private void OnPreviewMouseEnter(object sender, MouseEventArgs e)
    {
        _isPointerInside = true;
        _hideGraceTimer.Stop();
    }

    private void OnPreviewMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerInside = false;
        ScheduleHide();
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hideGraceTimer.Stop();
        UnregisterAllThumbnails();
        try { Close(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PSIZE { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(nint dest, nint src, out nint thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(nint thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmQueryThumbnailSourceSize(nint thumb, out PSIZE size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(nint thumb, ref DWM_THUMBNAIL_PROPERTIES props);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
}
