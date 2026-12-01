using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// A single independent floating Stage Manager card combining real GPU macOS Tahoe Liquid Glass
/// (matching Desktop Widgets translucency 1:1) with Win11 native rounded corners (DWMWCP_ROUND)
/// and a 60fps GPU zero-copy DwmRegisterThumbnail live preview (works even for minimized windows).
/// </summary>
public partial class StageCardWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    private const uint DWM_TNP_RECTDESTINATION = 0x00000001;
    private const uint DWM_TNP_OPACITY = 0x00000004;
    private const uint DWM_TNP_VISIBLE = 0x00000008;
    private const uint DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    private nint _selfHwnd;
    private nint _thumbHandle;
    private nint _boundTargetHwnd;
    private StageAppGroup? _group;
    private bool _isDarkMode;
    private GlassOpacityPreset _preset;
    private bool _isHovered;
    private double _baseLeft;

    public StageCardWindow(DxgiBackdropSampler? sampler)
    {
        InitializeComponent();

        if (sampler is not null)
        {
            CardGlass.AttachSampler(sampler);
        }

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(_selfHwnd);
            ApplyDwmStyle();
        };

        MouseEnter += (_, _) =>
        {
            _isHovered = true;
            ApplySurfaceTint();
            ApplyDwmStyle();
            AnimateLeft(_baseLeft + 6);
        };

        MouseLeave += (_, _) =>
        {
            _isHovered = false;
            ApplySurfaceTint();
            ApplyDwmStyle();
            AnimateLeft(_baseLeft);
        };

        MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_group is not null)
            {
                bool keepCurrent = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                CardClicked?.Invoke(_group, keepCurrent);
            }
        };

        Closed += (_, _) =>
        {
            UnregisterThumbnail();
            CardGlass.Dispose();
        };
    }

    public event Action<StageAppGroup, bool>? CardClicked;

    public void Bind(StageAppGroup group, double leftDip, double topDip, bool isDarkMode, GlassOpacityPreset preset)
    {
        _group = group;
        _isDarkMode = isDarkMode;
        _preset = preset;
        _baseLeft = Math.Round(leftDip);

        CardGlass.IsDarkMode = isDarkMode;
        CardGlass.OpacityPreset = preset;

        BeginAnimation(LeftProperty, null);
        Left = _isHovered ? _baseLeft + 6 : _baseLeft;
        Top = Math.Round(topDip);

        AppNameText.Text = group.AppName;
        AppNameText.Foreground = Freeze(isDarkMode
            ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xF6, 0x0F, 0x11, 0x17));

        if (group.WindowHandles.Count > 1)
        {
            CountText.Text = group.WindowHandles.Count.ToString();
            CountPill.Visibility = Visibility.Visible;
        }
        else
        {
            CountPill.Visibility = Visibility.Collapsed;
        }

        BitmapSource? iconBmp = !string.IsNullOrWhiteSpace(group.ExecutablePath)
            ? SharedIconCache.GetOrExtract(group.ExecutablePath, 48)
            : null;
        if (iconBmp is not null)
        {
            AppIconImage.Source = iconBmp;
            AppIconImage.Visibility = Visibility.Visible;
        }
        else
        {
            AppIconImage.Source = null;
            AppIconImage.Visibility = Visibility.Collapsed;
        }

        ToolTip = $"{group.AppName} — {group.PrimaryTitle}\n点击切换工作区 · Shift+点击并入当前台前";
        ApplySurfaceTint();

        nint targetHwnd = group.WindowHandles.Count > 0 ? group.WindowHandles[0] : 0;
        if (targetHwnd != _boundTargetHwnd)
        {
            UnregisterThumbnail();
            _boundTargetHwnd = targetHwnd;
        }

        if (!IsVisible) Show();
        ApplyDwmStyle();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RefreshThumbnailPlacement);
    }

    public void HideCard()
    {
        _group = null;
        _isHovered = false;
        UnregisterThumbnail();
        if (IsVisible) Hide();
    }

    private void AnimateLeft(double targetLeft)
    {
        if (!IsVisible) return;
        var anim = new DoubleAnimation(Left, targetLeft, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(LeftProperty, anim);
    }

    private void ApplySurfaceTint()
    {
        // Subtle specular sheen & hover lift layered cleanly over real GPU LiquidGlassSurface
        var sheen = new LinearGradientBrush(
            _isHovered
                ? (_isDarkMode ? Color.FromArgb(0x34, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF))
                : (_isDarkMode ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
            Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
            90);
        sheen.Freeze();
        CardSurface.Background = sheen;

        ThumbHost.Background = Freeze(_isDarkMode
            ? Color.FromArgb(0x2E, 0x0C, 0x0E, 0x14)
            : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
    }

    private void ApplyDwmStyle()
    {
        if (_selfHwnd == 0) return;
        try
        {
            int dark = _isDarkMode ? 1 : 0;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            // COLORREF is 0x00BBGGRR: macOS luminous white glass rim (blue on hover, red on alert)
            int borderColor;
            if (_isHovered)
            {
                borderColor = 0x00FF840A; // #0A84FF macOS accent blue
            }
            else if (_group is { IsFlashing: true })
            {
                borderColor = 0x003A45FF; // #FF453A macOS alert red
            }
            else
            {
                borderColor = _isDarkMode ? 0x00787470 : 0x00FFFFFF;
            }
            DwmSetWindowAttribute(_selfHwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch { }
    }

    private void RefreshThumbnailPlacement()
    {
        if (!IsVisible || _selfHwnd == 0 || _boundTargetHwnd == 0 || !IsWindow(_boundTargetHwnd)) return;

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return;
        double dpiX = source.CompositionTarget.TransformToDevice.M11;
        double dpiY = source.CompositionTarget.TransformToDevice.M22;

        if (_thumbHandle == 0)
        {
            if (DwmRegisterThumbnail(_selfHwnd, _boundTargetHwnd, out _thumbHandle) != 0 || _thumbHandle == 0)
            {
                _thumbHandle = 0;
                return;
            }
        }

        try
        {
            Point rel = ThumbHost.TransformToAncestor(this).Transform(new Point(0, 0));
            int boxLeft = (int)Math.Round(rel.X * dpiX) + 2;
            int boxTop = (int)Math.Round(rel.Y * dpiY) + 2;
            int boxW = Math.Max(16, (int)Math.Round(ThumbHost.ActualWidth * dpiX) - 4);
            int boxH = Math.Max(16, (int)Math.Round(ThumbHost.ActualHeight * dpiY) - 4);

            int dstL = boxLeft, dstT = boxTop, dstR = boxLeft + boxW, dstB = boxTop + boxH;
            if (DwmQueryThumbnailSourceSize(_thumbHandle, out PSIZE srcSize) == 0 && srcSize.x > 0 && srcSize.y > 0)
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
            DwmUpdateThumbnailProperties(_thumbHandle, ref props);
        }
        catch { }
    }

    private void UnregisterThumbnail()
    {
        if (_thumbHandle != 0)
        {
            try { DwmUnregisterThumbnail(_thumbHandle); } catch { }
            _thumbHandle = 0;
        }
        _boundTargetHwnd = 0;
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PSIZE
    {
        public int x, y;
    }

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
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(nint dest, nint src, out nint thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(nint thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmQueryThumbnailSourceSize(nint thumb, out PSIZE size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(nint thumb, ref DWM_THUMBNAIL_PROPERTIES props);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
}
