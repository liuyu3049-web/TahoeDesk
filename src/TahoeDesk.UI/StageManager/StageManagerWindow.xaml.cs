using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.StageManager;
using TahoeDesk.UI.Dock;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Authentic macOS & Atrium-grade Stage Manager:
/// - Zero glass backing box: pure floating perspective window cards (22 deg Y-rotation + 0.45 vertical keystone)
/// - Exact 2D sRGB projective homography via PerspectiveCardWarper (ZERO Viewport3D gamma washout!)
/// - True per-window aspect ratios scaled inside 172x112 DIP frames
/// - Up to 3 stacked windows per group with 93% scale step & depth offset
/// - 34px external app icon with soft shadow at the outer bottom corner
/// - Smooth hover straightening (22 deg -> 6.6 deg) + +6% scale + white circular close button
/// - Click to swap stage, Shift+Click to add to stage, Drag-window-onto-card to merge groups
/// - Top/bottom progressive opacity-blur fade when scrolling > 6 groups
/// - Smart overlap avoidance without mutating Windows work area + edge-dwell auto-hide peek
/// </summary>
public partial class StageManagerWindow : Window
{
    private const double StripWidthDip = 216.0;
    private const double BoxWidthDip = 172.0;
    private const double BoxHeightDip = 112.0;
    private const double SlotGapDip = 14.0;
    private const double TiltDegrees = 22.0;
    private const double HoverTiltDegrees = 6.6;
    private const double KeystoneFactor = 0.45;
    private const double IconSizeDip = 34.0;
    private const int SwShowNoActivate = 4;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private static readonly SolidColorBrush DropRingFill = Freeze(Color.FromArgb(0x24, 0x0A, 0x84, 0xFF));
    private static readonly SolidColorBrush DropRingStroke = Freeze(Color.FromArgb(0xDA, 0x0A, 0x84, 0xFF));
    private static readonly SolidColorBrush CloseBgNormal = Freeze(Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush CloseBgHover = Freeze(Color.FromArgb(0xFF, 0xED, 0xED, 0xF0));
    private static readonly SolidColorBrush CloseGlyphBrush = Freeze(Color.FromArgb(0xE8, 0x1C, 0x1C, 0x1E));
    private static readonly DropShadowEffect CardDropShadow = CreateFrozenShadow(16, 5, 0.44);
    private static readonly DropShadowEffect IconDropShadow = CreateFrozenShadow(8, 2, 0.45);
    private static readonly DropShadowEffect CloseDropShadow = CreateFrozenShadow(6, 1, 0.24);
    private static readonly BlurEffect OverflowCardBlur = CreateFrozenBlur(1.8);

    private readonly StageGroupCoordinator _coordinator = new();
    private readonly WindowSnapshotCache<BitmapSource> _snapshots;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, long> _snapshotCapturedAtMs = new();
    private readonly DispatcherTimer _watchTimer;
    private readonly List<CardBinding> _cardBindings = [];

    private MonitorContext _monitor;
    private GlassSettings _settings;
    private bool _isDarkMode;
    private IReadOnlyList<StageWindowEntry> _lastWindows = [];
    private nint _lastForegroundHwnd;
    private int _totalGroups;
    private bool _isHiddenOffEdge;
    private bool _isPeeking;
    private long _edgeDwellStartMs;
    private long _peekLeaveStartMs;
    private long _coveredStartMs;
    private long _uncoveredStartMs;
    private bool _stableCovered;
    private nint _draggingHwnd;
    private string? _dragHoverGroupId;
    private string _lastRenderedSignature = string.Empty;
    private int _captureInFlight;
    private long _snapshotRevision;

    private sealed class CardBinding
    {
        public required string GroupId { get; init; }
        public required IReadOnlyList<StageWindowEntry> Windows { get; init; }
        public required FrameworkElement CardRoot { get; init; }
        public required Border DropHighlightRing { get; init; }
        public required Image FrontCardImage { get; init; }
        public required BitmapSource RestingBitmap { get; init; }
        public required BitmapSource HoveredBitmap { get; init; }
        public required ScaleTransform HoverScale { get; init; }
        public required Button CloseButton { get; init; }
    }

    public bool RestoreParkedOnClose { get; set; } = true;

    public StageManagerWindow(
        MonitorContext monitor,
        WindowSnapshotCache<BitmapSource> snapshotCache,
        GlassSettings settings,
        bool isDarkMode)
    {
        _monitor = monitor;
        _snapshots = snapshotCache;
        _settings = settings;
        _isDarkMode = isDarkMode;

        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
            }
        };

        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _watchTimer.Tick += (_, _) => EvaluateVisibilityAndDrag();

        Loaded += (_, _) => _watchTimer.Start();
        Closed += (_, _) =>
        {
            _watchTimer.Stop();
            if (RestoreParkedOnClose)
            {
                RestoreAllParkedWindows();
            }
        };

        ApplySettings(monitor, settings, isDarkMode);
    }

    public void ApplySettings(MonitorContext monitor, GlassSettings settings, bool isDarkMode)
    {
        _monitor = monitor;
        _settings = settings;
        _isDarkMode = isDarkMode;
        PositionToMonitor(monitor);
        _lastRenderedSignature = string.Empty;
        RebuildStripVisuals(force: true);
        EvaluateVisibilityAndDrag();
    }

    public void PositionToMonitor(MonitorContext monitor)
    {
        _monitor = monitor;
        double monLeft = monitor.Bounds.Left / monitor.DpiScale;
        double monTop = monitor.Bounds.Top / monitor.DpiScale;
        double monW = monitor.Bounds.Width / monitor.DpiScale;
        double monH = monitor.Bounds.Height / monitor.DpiScale;

        double topRoom = 34.0;
        double bottomRoom = 92.0;
        Width = StripWidthDip;
        Height = Math.Max(260.0, monH - topRoom - bottomRoom);
        Left = _settings.StageManagerOnRight ? (monLeft + monW - Width) : monLeft;
        Top = monTop + topRoom;
    }

    public void UpdateWindows(IReadOnlyList<WindowInfo> windows, nint foregroundHwnd)
    {
        if (!IsLoaded) return;

        uint ownPid = (uint)Environment.ProcessId;
        var entries = new List<StageWindowEntry>(windows.Count);
        var needCapture = new List<nint>();
        long nowMs = Environment.TickCount64;
        foreach (var w in windows)
        {
            if (w.Hwnd == 0 || w.ProcessId == ownPid) continue;
            if (string.IsNullOrWhiteSpace(w.Title) && string.IsNullOrWhiteSpace(w.ExecutablePath)) continue;

            if (!w.IsMinimized)
            {
                bool hasSnap = _snapshots.TryGet(w.Hwnd, out _);
                bool staleForeground = w.Hwnd == foregroundHwnd
                    && (!_snapshotCapturedAtMs.TryGetValue(w.Hwnd, out long lastCap) || (nowMs - lastCap) >= 5000);
                if (!hasSnap || staleForeground)
                {
                    needCapture.Add(w.Hwnd);
                }
            }

            string appKey = !string.IsNullOrWhiteSpace(w.ExecutablePath)
                ? System.IO.Path.GetFileNameWithoutExtension(w.ExecutablePath).ToLowerInvariant()
                : (w.AppDisplayName ?? string.Empty).ToLowerInvariant();

            ScreenRect bounds = w.Bounds;
            if (bounds.Width <= 60 || bounds.Height <= 60)
            {
                var (wDip, hDip) = WindowThumbnailCapturer.GetVisualWindowSizeDip(w.Hwnd, _monitor.DpiScale, _monitor.WidthDip, _monitor.HeightDip);
                bounds = new ScreenRect(0, 0, (int)Math.Round(wDip * _monitor.DpiScale), (int)Math.Round(hDip * _monitor.DpiScale));
            }

            entries.Add(new StageWindowEntry(w.Hwnd, appKey, w.Title, w.ExecutablePath, bounds, w.IsMinimized));
        }

        _lastWindows = entries;
        _lastForegroundHwnd = foregroundHwnd;
        RebuildStripVisuals(force: false);

        if (needCapture.Count > 0)
        {
            QueueBackgroundCaptures(needCapture);
        }
    }

    private void QueueBackgroundCaptures(List<nint> hwnds)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _captureInFlight, 1, 0) != 0) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            bool anyCaptured = false;
            try
            {
                foreach (var h in hwnds)
                {
                    if (!IsWindow(h) || IsIconic(h)) continue;
                    var bmp = WindowThumbnailCapturer.CaptureThumbnail(h, targetWidth: 420, targetHeight: 420);
                    if (bmp is not null)
                    {
                        _snapshots.Put(h, bmp);
                        _snapshotCapturedAtMs[h] = Environment.TickCount64;
                        anyCaptured = true;
                    }
                }
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _captureInFlight, 0);
            }

            if (anyCaptured)
            {
                System.Threading.Interlocked.Increment(ref _snapshotRevision);
                Dispatcher.InvokeAsync(() =>
                {
                    if (IsLoaded) RebuildStripVisuals(force: true);
                });
            }
        });
    }

    public void RestoreAllParkedWindows()
    {
        var toRestore = _coordinator.ParkedHwnds.ToList();
        _coordinator.Reset();
        foreach (var hwnd in toRestore)
        {
            if (IsWindow(hwnd) && IsIconic(hwnd))
            {
                ShowWindowAsync(hwnd, SwRestore);
            }
        }
    }

    private void RebuildStripVisuals(bool force)
    {
        int capacity = Math.Clamp((int)Math.Floor((Height - 24) / (BoxHeightDip + SlotGapDip)), 1, StageGroupCoordinator.MaxVisibleGroups);
        var (visibleGroups, total, hasAbove, hasBelow) = _coordinator.BuildStrip(_lastWindows, _lastForegroundHwnd, capacity);
        _totalGroups = total;

        string sig = string.Join("|", visibleGroups.Select(g => $"{g.GroupId}:{g.Windows.Count}"))
            + $"#{hasAbove}#{hasBelow}#{_settings.StageManagerOnRight}#{_settings.StageManagerCloseButton}#{_isDarkMode}#{System.Threading.Volatile.Read(ref _snapshotRevision)}";
        if (!force && string.Equals(sig, _lastRenderedSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastRenderedSignature = sig;

        CardsStack.Children.Clear();
        _cardBindings.Clear();

        if (visibleGroups.Count == 0)
        {
            return;
        }

        int count = visibleGroups.Count;
        double midIndex = (count - 1) * 0.5;
        bool onRight = _settings.StageManagerOnRight;

        for (int i = 0; i < count; i++)
        {
            var group = visibleGroups[i];
            // Vertical keystone offset: cards above center look slightly downward, cards below slightly upward (Atrium kKeystone = 0.45)
            double keystonePx = (midIndex - i) * 32.0 * KeystoneFactor;
            bool isOverflowFadeTop = hasAbove && i == 0;
            bool isOverflowFadeBottom = hasBelow && i == count - 1;

            var card = BuildPerspectiveCard(group, keystonePx, onRight, isOverflowFadeTop, isOverflowFadeBottom);
            CardsStack.Children.Add(card);
        }
    }

    private FrameworkElement BuildPerspectiveCard(
        StageGroup group,
        double keystoneOffsetPx,
        bool onRight,
        bool fadeTop,
        bool fadeBottom)
    {
        double dir = onRight ? -1.0 : 1.0;
        double restYaw = dir * TiltDegrees;
        double hoverYaw = dir * HoverTiltDegrees;
        double dpi = Math.Max(_monitor.DpiScale, 1.0);

        var hoverScale = new ScaleTransform(1.0, 1.0, BoxWidthDip * 0.5 + 12, BoxHeightDip * 0.5 + 6);
        var cardGrid = new Grid
        {
            Width = BoxWidthDip + 24,
            Height = BoxHeightDip + 12,
            Margin = new Thickness(0, SlotGapDip * 0.5, 0, SlotGapDip * 0.5),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            RenderTransform = hoverScale,
            ToolTip = string.Join(" + ", group.Windows.Select(w => string.IsNullOrWhiteSpace(w.Title) ? w.AppKey : w.Title))
        };

        var dropRing = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = DropRingFill,
            BorderBrush = DropRingStroke,
            BorderThickness = new Thickness(2),
            Margin = new Thickness(2),
            Opacity = 0,
            IsHitTestVisible = false
        };
        cardGrid.Children.Add(dropRing);

        var cardsLayer = new Grid
        {
            Width = BoxWidthDip + 16,
            Height = BoxHeightDip + 8,
            IsHitTestVisible = false,
            Effect = (fadeTop || fadeBottom) ? OverflowCardBlur : CardDropShadow
        };

        Image? frontImage = null;
        BitmapSource? frontRestBmp = null;
        BitmapSource? frontHoverBmp = null;

        int stackCount = Math.Min(group.Windows.Count, StageGroupCoordinator.MaxStackedWindowsPerGroup);
        for (int j = stackCount - 1; j >= 0; j--)
        {
            var win = group.Windows[j];
            double aspect = (win.Bounds.Width > 60 && win.Bounds.Height > 60)
                ? Math.Clamp((double)win.Bounds.Width / win.Bounds.Height, 0.45, 2.35)
                : 1.55;

            double scale = Math.Pow(0.93, j);
            double fitW, fitH;
            if (aspect >= BoxWidthDip / BoxHeightDip)
            {
                fitW = BoxWidthDip * scale;
                fitH = fitW / aspect;
            }
            else
            {
                fitH = BoxHeightDip * scale;
                fitW = fitH * aspect;
            }

            int pxW = Math.Max(48, (int)Math.Round(fitW * dpi));
            int pxH = Math.Max(36, (int)Math.Round(fitH * dpi));

            BitmapSource rawSource = GetOrBuildCardSourceBitmap(win, aspect);
            BitmapSource warpedRest = PerspectiveCardWarper.WarpCard(rawSource, pxW, pxH, restYaw, keystoneOffsetPx * dpi, cornerRadiusPx: 9.0 * dpi);

            var img = new Image
            {
                Source = warpedRest,
                Width = fitW,
                Height = fitH,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(dir * 9.0 * j, -8.0 * j, 0, 0)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            cardsLayer.Children.Add(img);

            if (j == 0)
            {
                frontImage = img;
                frontRestBmp = warpedRest;
                frontHoverBmp = PerspectiveCardWarper.WarpCard(rawSource, pxW, pxH, hoverYaw, keystoneOffsetPx * 0.4 * dpi, cornerRadiusPx: 9.0 * dpi);
            }
        }

        cardGrid.Children.Add(cardsLayer);

        // External 34px app icon(s) anchored outside the lower outer corner
        var iconStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = onRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = onRight ? new Thickness(0, 0, 6, 2) : new Thickness(6, 0, 0, 2),
            IsHitTestVisible = false
        };

        var distinctApps = group.Windows.Select(w => w.ExecutablePath).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
        if (distinctApps.Count == 0 && group.Windows.Count > 0) distinctApps.Add(string.Empty);
        for (int k = 0; k < distinctApps.Count; k++)
        {
            var bmp = !string.IsNullOrEmpty(distinctApps[k]) ? SharedIconCache.GetOrExtract(distinctApps[k], 64) : null;
            if (bmp is not null)
            {
                var img = new Image
                {
                    Source = bmp,
                    Width = IconSizeDip,
                    Height = IconSizeDip,
                    Stretch = Stretch.Uniform,
                    Margin = k == 0 ? new Thickness(0) : new Thickness(-10, 0, 0, 0),
                    Effect = IconDropShadow
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconStack.Children.Add(img);
            }
        }
        cardGrid.Children.Add(iconStack);

        // macOS white circular close button revealed on hover at top-right corner
        var closeBtn = new Button
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 10, 0),
            Opacity = 0,
            IsHitTestVisible = _settings.StageManagerCloseButton,
            Visibility = _settings.StageManagerCloseButton ? Visibility.Visible : Visibility.Collapsed,
            Cursor = Cursors.Hand,
            ToolTip = "关闭此组窗口",
            Background = CloseBgNormal,
            BorderThickness = new Thickness(0),
            Content = new TextBlock
            {
                Text = "✕",
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = CloseGlyphBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            Effect = CloseDropShadow
        };
        var closeTemplate = new ControlTemplate(typeof(Button));
        var circleFactory = new FrameworkElementFactory(typeof(Border));
        circleFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        circleFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        circleFactory.AppendChild(presenterFactory);
        closeTemplate.VisualTree = circleFactory;
        closeBtn.Template = closeTemplate;
        closeBtn.MouseEnter += (_, _) => closeBtn.Background = CloseBgHover;
        closeBtn.MouseLeave += (_, _) => closeBtn.Background = CloseBgNormal;
        closeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            CloseGroupWindows(group);
        };
        cardGrid.Children.Add(closeBtn);

        if (fadeTop || fadeBottom)
        {
            cardGrid.OpacityMask = new LinearGradientBrush(
                fadeTop ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0xFF, 0, 0, 0),
                fadeBottom ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0xFF, 0, 0, 0),
                90);
        }

        if (frontImage is not null && frontRestBmp is not null && frontHoverBmp is not null)
        {
            var binding = new CardBinding
            {
                GroupId = group.GroupId,
                Windows = group.Windows,
                CardRoot = cardGrid,
                DropHighlightRing = dropRing,
                FrontCardImage = frontImage,
                RestingBitmap = frontRestBmp,
                HoveredBitmap = frontHoverBmp,
                HoverScale = hoverScale,
                CloseButton = closeBtn
            };
            _cardBindings.Add(binding);

            cardGrid.MouseEnter += (_, _) => AnimateCardHover(binding, hovered: true);
            cardGrid.MouseLeave += (_, _) => AnimateCardHover(binding, hovered: false);
        }

        cardGrid.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            bool shiftAdd = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            ActivateStageGroup(group.GroupId, addToStage: shiftAdd);
        };

        return cardGrid;
    }

    private BitmapSource GetOrBuildCardSourceBitmap(StageWindowEntry win, double aspect)
    {
        if (_snapshots.TryGet(win.Hwnd, out var cached) && cached is not null)
        {
            return cached;
        }
        if (!IsIconic(win.Hwnd))
        {
            var live = CaptureSnapshotSafe(win.Hwnd);
            if (live is not null) return live;
        }

        // True-color macOS placeholder panel rendered cleanly into RenderTargetBitmap (ZERO washout!)
        int rw = 320;
        int rh = Math.Clamp((int)Math.Round(rw / Math.Max(0.45, aspect)), 160, 420);

        var bg = new LinearGradientBrush(
            _isDarkMode ? Color.FromRgb(0x28, 0x2C, 0x38) : Color.FromRgb(0xEC, 0xF0, 0xF7),
            _isDarkMode ? Color.FromRgb(0x1B, 0x1E, 0x28) : Color.FromRgb(0xDA, 0xE1, 0xEE),
            90);

        var panel = new Grid { Width = rw, Height = rh, Background = bg };
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleBar = new Border
        {
            Background = Freeze(_isDarkMode ? Color.FromArgb(0x52, 0x00, 0x00, 0x00) : Color.FromArgb(0x22, 0x00, 0x00, 0x00)),
            Padding = new Thickness(12, 0, 12, 0)
        };
        var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        dots.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = Freeze(Color.FromRgb(0xFF, 0x5F, 0x56)), Margin = new Thickness(0, 0, 6, 0) });
        dots.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = Freeze(Color.FromRgb(0xFF, 0xBD, 0x2E)), Margin = new Thickness(0, 0, 6, 0) });
        dots.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = Freeze(Color.FromRgb(0x27, 0xC9, 0x3F)) });
        titleBar.Child = dots;
        Grid.SetRow(titleBar, 0);
        panel.Children.Add(titleBar);

        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(18, 4, 18, 10) };
        var iconBmp = !string.IsNullOrWhiteSpace(win.ExecutablePath) ? SharedIconCache.GetOrExtract(win.ExecutablePath, 96) : null;
        if (iconBmp is not null)
        {
            var iconImg = new Image { Source = iconBmp, Width = 64, Height = 64, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            center.Children.Add(iconImg);
        }
        string label = !string.IsNullOrWhiteSpace(win.Title) ? win.Title : win.AppKey;
        center.Children.Add(new TextBlock
        {
            Text = label,
            FontFamily = UiTypography.MacFont,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Freeze(_isDarkMode ? Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE8, 0x16, 0x18, 0x20)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = rw - 40,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        Grid.SetRow(center, 1);
        panel.Children.Add(center);

        panel.Measure(new Size(rw, rh));
        panel.Arrange(new Rect(0, 0, rw, rh));
        panel.UpdateLayout();

        var rtb = new RenderTargetBitmap(rw, rh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(panel);
        rtb.Freeze();
        return rtb;
    }

    private BitmapSource? CaptureSnapshotSafe(nint hwnd)
    {
        try
        {
            var bmp = WindowThumbnailCapturer.CaptureThumbnail(hwnd, targetWidth: 420, targetHeight: 420);
            if (bmp is not null)
            {
                _snapshots.Put(hwnd, bmp);
                _snapshotCapturedAtMs[hwnd] = Environment.TickCount64;
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void AnimateCardHover(CardBinding card, bool hovered)
    {
        var dur = TimeSpan.FromMilliseconds(hovered ? 160 : 200);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        card.FrontCardImage.Source = hovered ? card.HoveredBitmap : card.RestingBitmap;
        double targetScale = hovered ? 1.06 : 1.0;
        card.HoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = ease });
        card.HoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = ease });

        if (_settings.StageManagerCloseButton)
        {
            card.CloseButton.BeginAnimation(OpacityProperty, new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(130)));
        }
    }

    private void ActivateStageGroup(string groupId, bool addToStage)
    {
        foreach (var w in _lastWindows)
        {
            if (!IsIconic(w.Hwnd) && w.Bounds.Width > 80 && w.Bounds.Height > 80)
            {
                CaptureSnapshotSafe(w.Hwnd);
            }
        }

        var (toActivate, toPark) = _coordinator.SwitchToGroup(groupId, _lastWindows, addToStage);

        foreach (var h in toPark)
        {
            if (IsWindow(h) && !IsIconic(h))
            {
                ShowWindowAsync(h, SwMinimize);
            }
        }

        ScreenRect stripZone = GetStripZonePx();
        foreach (var h in toActivate)
        {
            if (!IsWindow(h)) continue;
            if (IsIconic(h))
            {
                ShowWindowAsync(h, SwRestore);
            }
            else
            {
                ShowWindowAsync(h, SwShowNoActivate);
            }

            if (_settings.StageManagerAvoidOverlap && !_settings.StageManagerAutoHide && !IsZoomed(h))
            {
                if (GetWindowRect(h, out var wr))
                {
                    var frame = new ScreenRect(wr.Left, wr.Top, wr.Right, wr.Bottom);
                    var nudged = StageGroupCoordinator.ComputeBesideRect(frame, stripZone, _monitor.WorkArea, _settings.StageManagerOnRight);
                    if (nudged is { } nr)
                    {
                        SetWindowPos(h, 0, nr.Left, nr.Top, nr.Width, nr.Height, SwpNoZOrder | SwpNoActivate);
                    }
                }
            }
        }

        if (toActivate.Count > 0)
        {
            SetForegroundWindow(toActivate[0]);
            _lastForegroundHwnd = toActivate[0];
        }

        RebuildStripVisuals(force: true);
    }

    private void CloseGroupWindows(StageGroup group)
    {
        const uint WmClose = 0x0010;
        foreach (var w in group.Windows)
        {
            if (IsWindow(w.Hwnd))
            {
                PostMessageW(w.Hwnd, WmClose, 0, 0);
            }
        }
    }

    private void OnStripMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int capacity = Math.Clamp((int)Math.Floor((Height - 24) / (BoxHeightDip + SlotGapDip)), 1, StageGroupCoordinator.MaxVisibleGroups);
        _coordinator.StepScroll(e.Delta, _totalGroups, capacity);
        RebuildStripVisuals(force: true);
        e.Handled = true;
    }

    private void EvaluateVisibilityAndDrag()
    {
        if (!IsLoaded) return;

        bool lmbDown = (GetAsyncKeyState(0x01 /* VK_LBUTTON */) & 0x8000) != 0;
        if (_settings.StageManagerDragMerge && GetCursorPos(out var pt))
        {
            if (lmbDown)
            {
                nint fg = GetForegroundWindow();
                if (_draggingHwnd == 0 && fg != 0 && fg != new WindowInteropHelper(this).Handle && IsWindowVisible(fg) && !IsZoomed(fg))
                {
                    if (GetWindowRect(fg, out var wr) && pt.X >= wr.Left && pt.X <= wr.Right && pt.Y >= wr.Top && pt.Y <= wr.Top + 46)
                    {
                        _draggingHwnd = fg;
                    }
                }

                if (_draggingHwnd != 0)
                {
                    UpdateDragHoverCard(pt);
                }
            }
            else if (_draggingHwnd != 0)
            {
                if (!string.IsNullOrEmpty(_dragHoverGroupId))
                {
                    CaptureSnapshotSafe(_draggingHwnd);
                    if (_coordinator.MergeWindowIntoGroup(_draggingHwnd, _dragHoverGroupId))
                    {
                        _coordinator.MarkParked(_draggingHwnd);
                        ShowWindowAsync(_draggingHwnd, SwMinimize);
                        RebuildStripVisuals(force: true);
                    }
                }
                ClearDragHover();
                _draggingHwnd = 0;
            }
        }

        long nowTick = Environment.TickCount64;
        bool rawCovered = IsStripCoveredByAnyVisibleWindow();
        if (rawCovered)
        {
            _uncoveredStartMs = 0;
            if (!_stableCovered)
            {
                if (_coveredStartMs == 0) _coveredStartMs = nowTick;
                if ((nowTick - _coveredStartMs) >= 120) _stableCovered = true;
            }
        }
        else
        {
            _coveredStartMs = 0;
            if (_stableCovered)
            {
                // Brief 240ms unhide settle prevents single-frame flashes during app transitions
                if (_uncoveredStartMs == 0) _uncoveredStartMs = nowTick;
                if ((nowTick - _uncoveredStartMs) >= 240) _stableCovered = false;
            }
        }
        bool covered = _stableCovered;

        bool shouldHide = _cardBindings.Count == 0 || _settings.StageManagerAutoHide || covered;
        if (_draggingHwnd != 0)
        {
            shouldHide = false;
        }

        if (shouldHide && _cardBindings.Count > 0 && GetCursorPos(out var cur))
        {
            long now = nowTick;
            var zone = GetStripZonePx();
            bool withinStripY = cur.Y >= zone.Top && cur.Y <= zone.Bottom;
            bool atEdge = withinStripY && (_settings.StageManagerOnRight
                ? cur.X >= _monitor.Bounds.Right - 4
                : cur.X <= _monitor.Bounds.Left + 4);
            bool inZone = cur.X >= zone.Left && cur.X <= zone.Right && cur.Y >= zone.Top && cur.Y <= zone.Bottom;

            if (atEdge)
            {
                if (_edgeDwellStartMs == 0) _edgeDwellStartMs = now;
                if (now - _edgeDwellStartMs >= 180)
                {
                    _isPeeking = true;
                    _peekLeaveStartMs = 0;
                }
            }
            else
            {
                _edgeDwellStartMs = 0;
            }

            if (_isPeeking)
            {
                if (inZone || atEdge) _peekLeaveStartMs = 0;
                else
                {
                    if (_peekLeaveStartMs == 0) _peekLeaveStartMs = now;
                    if (now - _peekLeaveStartMs >= 320) _isPeeking = false;
                }
            }

            if (_isPeeking) shouldHide = false;
        }
        else
        {
            _isPeeking = false;
            _edgeDwellStartMs = 0;
        }

        SetStripHidden(shouldHide);
    }

    private void UpdateDragHoverCard(POINT screenPt)
    {
        string? hitGroup = null;
        foreach (var card in _cardBindings)
        {
            try
            {
                var tl = card.CardRoot.PointToScreen(new Point(0, 0));
                var br = card.CardRoot.PointToScreen(new Point(card.CardRoot.ActualWidth, card.CardRoot.ActualHeight));
                bool hit = screenPt.X >= tl.X && screenPt.X <= br.X && screenPt.Y >= tl.Y && screenPt.Y <= br.Y;
                if (hit) hitGroup = card.GroupId;
                card.DropHighlightRing.Opacity = hit ? 1.0 : 0.0;
            }
            catch { }
        }
        _dragHoverGroupId = hitGroup;
    }

    private void ClearDragHover()
    {
        _dragHoverGroupId = null;
        foreach (var card in _cardBindings)
        {
            card.DropHighlightRing.Opacity = 0.0;
        }
    }

    private static readonly HashSet<string> NonCoveringShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "ApplicationManager_DesktopShellWindow",
        "Windows.UI.Core.CoreWindow",
        "ForegroundStaging",
        "XamlExplorerHostIslandWindow"
    };

    /// <summary>
    /// Simple, rock-solid geometric rule:
    /// Returns true if ANY real visible top-level window on this monitor overlaps the Stage Manager strip zone
    /// (completely independent of GetForegroundWindow focus hops or sub-tab child switches like 中建通 / lxwp!).
    /// Returns false when the strip area has zero overlapping windows so Stage Manager stays steadily visible.
    /// </summary>
    private bool IsStripCoveredByAnyVisibleWindow()
    {
        var zone = GetStripZonePx();
        uint ownPid = (uint)Environment.ProcessId;
        nint selfHwnd = new WindowInteropHelper(this).Handle;
        bool foundCovering = false;
        var clsBuf = new System.Text.StringBuilder(64);

        EnumWindows((h, lParam) =>
        {
            if (h == 0 || h == selfHwnd || h == _draggingHwnd) return true;
            if (!IsWindowVisible(h) || IsIconic(h)) return true;

            _ = GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == ownPid) return true;

            // Ignore invisible DWM-cloaked UWP/virtual-desktop background windows
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            // Ignore Windows Desktop (Progman / WorkerW) and system shell chrome
            clsBuf.Clear();
            int clsLen = GetClassNameW(h, clsBuf, clsBuf.Capacity);
            if (clsLen > 0 && NonCoveringShellClasses.Contains(clsBuf.ToString()))
            {
                return true;
            }

            // Use exact DWM visible frame bounds (excludes Win11 invisible 7px drop-shadow margins)
            RECT wr;
            if (DwmGetWindowAttributeRect(h, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out wr, Marshal.SizeOf<RECT>()) != 0)
            {
                if (!GetWindowRect(h, out wr)) return true;
            }

            int w = wr.Right - wr.Left;
            int ht = wr.Bottom - wr.Top;
            if (w < 80 || ht < 60) return true;

            // Ignore small floating toolbars/tooltips/IME popups, while STILL respecting large app windows
            // that happen to carry WS_EX_TOOLWINDOW (such as 中建通 Qt5/lxwp embedded browser windows!).
            nint exStyle = GetWindowLongPtrW(h, -20 /* GWL_EXSTYLE */);
            if ((exStyle & 0x00000080 /* WS_EX_TOOLWINDOW */) != 0 && (w < 320 || ht < 220))
            {
                return true;
            }

            int overlapW = Math.Min(wr.Right, zone.Right) - Math.Max(wr.Left, zone.Left);
            int overlapH = Math.Min(wr.Bottom, zone.Bottom) - Math.Max(wr.Top, zone.Top);
            if (overlapW >= 12 && overlapH >= 12)
            {
                foundCovering = true;
                return false; // Early exit on first covering window (< 0.1 ms!)
            }

            return true;
        }, nint.Zero);

        return foundCovering;
    }

    private ScreenRect GetStripZonePx()
    {
        int l = (int)Math.Round(Left * _monitor.DpiScale);
        int t = (int)Math.Round(Top * _monitor.DpiScale);
        int r = (int)Math.Round((Left + Width) * _monitor.DpiScale);
        int b = (int)Math.Round((Top + Height) * _monitor.DpiScale);
        return new ScreenRect(l, t, r, b);
    }

    private void SetStripHidden(bool hidden)
    {
        if (_isHiddenOffEdge == hidden) return;
        _isHiddenOffEdge = hidden;
        double targetX = hidden ? (_settings.StageManagerOnRight ? StripWidthDip + 24 : -(StripWidthDip + 24)) : 0.0;
        var anim = new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(hidden ? 210 : 320))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        StripSlideTransform.BeginAnimation(TranslateTransform.XProperty, anim);
        IsHitTestVisible = !hidden;
    }

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static DropShadowEffect CreateFrozenShadow(double blur, double depth, double opacity)
    {
        var fx = new DropShadowEffect { BlurRadius = blur, ShadowDepth = depth, Opacity = opacity, Color = Colors.Black, Direction = 270 };
        fx.Freeze();
        return fx;
    }
    private static BlurEffect CreateFrozenBlur(double radius)
    {
        var fx = new BlurEffect { Radius = radius };
        fx.Freeze();
        return fx;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeRect(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
}
