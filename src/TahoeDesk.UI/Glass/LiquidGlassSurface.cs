using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Glass;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.UI.Glass;

public enum GlassBackdropSampleMode
{
    Direct = 0,
    DockBackdrop = 1,
    WidgetLeftHalf = 2,
    WidgetRightHalf = 3,
    DockFlanksOnly = 4
}

public sealed class LiquidGlassSurface : FrameworkElement, IDisposable
{
    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShadowPaddingProperty =
        DependencyProperty.Register(nameof(ShadowPadding), typeof(double), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OpacityPresetProperty =
        DependencyProperty.Register(nameof(OpacityPreset), typeof(GlassOpacityPreset), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(GlassOpacityPreset.Clear, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsDarkModeProperty =
        DependencyProperty.Register(nameof(IsDarkMode), typeof(bool), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiquidGlassSurface surface)
        {
            surface.SyncRenderingHook();
        }
    }

    public static readonly DependencyProperty IsOverlayCardProperty =
        DependencyProperty.Register(nameof(IsOverlayCard), typeof(bool), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ActiveBoxWidthProperty =
        DependencyProperty.Register(nameof(ActiveBoxWidth), typeof(double), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(0.0));

    public static readonly DependencyProperty IsClippedBackdropProperty =
        DependencyProperty.Register(nameof(IsClippedBackdrop), typeof(bool), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BackdropSampleModeProperty =
        DependencyProperty.Register(nameof(BackdropSampleMode), typeof(GlassBackdropSampleMode), typeof(LiquidGlassSurface),
            new FrameworkPropertyMetadata(GlassBackdropSampleMode.Direct, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly SolidColorBrush DarkOverlayFill;
    private static readonly SolidColorBrush LightOverlayFill;
    private static readonly SolidColorBrush DarkBarFill;
    private static readonly SolidColorBrush LightBarFill;
    private static readonly Pen DarkFallbackBorder;
    private static readonly Pen LightFallbackBorder;

    static LiquidGlassSurface()
    {
        DarkOverlayFill = new SolidColorBrush(Color.FromArgb(204, 28, 30, 38));
        LightOverlayFill = new SolidColorBrush(Color.FromArgb(218, 246, 248, 253));
        DarkBarFill = new SolidColorBrush(Color.FromArgb(186, 24, 28, 38));
        LightBarFill = new SolidColorBrush(Color.FromArgb(214, 236, 240, 246));
        DarkOverlayFill.Freeze();
        LightOverlayFill.Freeze();
        DarkBarFill.Freeze();
        LightBarFill.Freeze();

        var darkGrad = new LinearGradientBrush(Color.FromArgb(110, 255, 255, 255), Color.FromArgb(30, 255, 255, 255), new Point(0, 0), new Point(1, 1));
        var lightGrad = new LinearGradientBrush(Color.FromArgb(190, 255, 255, 255), Color.FromArgb(30, 255, 255, 255), new Point(0, 0), new Point(1, 1));
        darkGrad.Freeze();
        lightGrad.Freeze();

        DarkFallbackBorder = new Pen(darkGrad, 1.0);
        LightFallbackBorder = new Pen(lightGrad, 1.0);
        DarkFallbackBorder.Freeze();
        LightFallbackBorder.Freeze();
    }

    private static int _surfaceStaggerCounter;
    private static GlassTintStyle _globalTintStyle = GlassTintStyle.Clear;
    private static Color _globalAccentColor = Color.FromRgb(0x4A, 0x80, 0xD8);
    private static double _globalOverlayOpacity = 0.88;
    private static bool _globalRemoteDesktopSafe;
    private static int _globalTintVersion;
    private static event Action? GlobalTintChanged;
    private static event Action? GlobalDeviceResetRequested;

    public static void BroadcastDeviceReset()
    {
        GlobalDeviceResetRequested?.Invoke();
    }

    public static void ConfigureGlobalTint(GlassTintStyle style, Color wallpaperAccent)
    {
        if (_globalTintStyle == style && _globalAccentColor == wallpaperAccent) return;
        _globalTintStyle = style;
        _globalAccentColor = wallpaperAccent;
        System.Threading.Interlocked.Increment(ref _globalTintVersion);
        GlobalTintChanged?.Invoke();
    }

    public static void ConfigureGlobalOverlayOpacity(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.45, 1.0);
        if (Math.Abs(clamped - _globalOverlayOpacity) < 0.004) return;
        _globalOverlayOpacity = clamped;
        System.Threading.Interlocked.Increment(ref _globalTintVersion);
        GlobalTintChanged?.Invoke();
    }

    public static void ConfigureGlobalRemoteDesktopSafe(bool remoteDesktopSafe)
    {
        if (_globalRemoteDesktopSafe == remoteDesktopSafe) return;
        _globalRemoteDesktopSafe = remoteDesktopSafe;
        System.Threading.Interlocked.Increment(ref _globalTintVersion);
        GlobalTintChanged?.Invoke();
    }

    // Interactive press ripple & hover wave state (parks at 0 Hz once finished!)
    private double _rippleCenterXDip;
    private double _rippleCenterYDip;
    private long _rippleStartMs = -10000;
    private const double RippleDurationMs = 420.0;
    private System.Numerics.Vector4 _waveDip; // x=centerX, y=halfW, z=liftH

    public void TriggerRipple(double xDip, double yDip)
    {
        _rippleCenterXDip = xDip;
        _rippleCenterYDip = yDip;
        _rippleStartMs = _throttleClock.ElapsedMilliseconds;
        _frozenStableFrames = 0;
        _lastRenderMs = -200;
        SyncRenderingHook();
    }

    public void SetHoverWave(double centerXDip, double halfWidthDip, double liftHeightDip)
    {
        var next = liftHeightDip > 0.05
            ? new System.Numerics.Vector4((float)centerXDip, (float)Math.Max(halfWidthDip, 10.0), (float)liftHeightDip, 0f)
            : System.Numerics.Vector4.Zero;
        if (System.Numerics.Vector4.DistanceSquared(_waveDip, next) < 0.04f) return;
        _waveDip = next;
        _frozenStableFrames = 0;
        _lastRenderMs = -200;
        SyncRenderingHook();
    }

    private readonly D3DImage _d3dImage = new();
    private readonly System.Diagnostics.Stopwatch _throttleClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly long _staggerOffsetMs;
    private System.Windows.Threading.DispatcherTimer? _liveDxgiTimer;
    private DxgiBackdropSampler? _attachedSampler;
    private LiquidGlassRenderer? _renderer;
    private nint _boundSurfacePtr;
    private bool _hasValidFrame;
    private bool _isHooked;
    private long _lastRenderMs = -200;
    private long _firstMissMs;
    private GlassOpacityPreset _frozenPreset;
    private bool _frozenDarkMode;
    private int _frozenTintVersion;
    private int _frozenLeftPx;
    private int _frozenTopPx;
    private int _frozenWidthPx;
    private int _frozenHeightPx;
    private int _frozenStableFrames;
    private int _boundWidthPx;
    private int _boundHeightPx;
    private long _frontBufferLostMs;
    private const long MinBackdropRefreshIntervalMs = 100; // ~10 Hz smooth blurred backdrop cap when live DXGI is active
    private const long TransientMissGraceMs = 4000; // Keep last valid glass frame across brief DXGI/display transitions

    public LiquidGlassSurface()
    {
        _staggerOffsetMs = (System.Threading.Interlocked.Increment(ref _surfaceStaggerCounter) % 4) * 17L;
        IsHitTestVisible = false;
        _d3dImage.IsFrontBufferAvailableChanged += OnFrontBufferAvailableChanged;
        Loaded += (_, _) =>
        {
            GlobalTintChanged += OnExternalBackdropInvalidated;
            GlobalDeviceResetRequested += OnDeviceResetRequested;
            SyncRenderingHook();
        };
        SizeChanged += (_, _) => SyncRenderingHook();
        Unloaded += (_, _) =>
        {
            GlobalTintChanged -= OnExternalBackdropInvalidated;
            GlobalDeviceResetRequested -= OnDeviceResetRequested;
            UnhookRendering();
            StopLiveDxgiTimer();
            DetachBackBuffer();
            _renderer?.ReleaseRenderTargets();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _frozenStableFrames = 0;
                _lastRenderMs = -200;
            }
            SyncRenderingHook();
            if (!IsVisible)
            {
                StopLiveDxgiTimer();
                if (IsOverlayCard)
                {
                    // Release VRAM immediately when popup/card closes (0 bytes GPU memory when idle!)
                    DetachBackBuffer();
                    _renderer?.ReleaseRenderTargets();
                }
            }
        };
    }

    private void OnFrontBufferAvailableChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_d3dImage.IsFrontBufferAvailable)
        {
            // Critical WPF D3DImage guardrail: immediately release backbuffer when monitor/GPU resets
            // so WPF's render thread NEVER throws UCEERR_RENDERTHREADFAILURE (0x88980406)!
            _frontBufferLostMs = _throttleClock.ElapsedMilliseconds;
            DxgiBackdropSampler.LogDiag("D3DImage IsFrontBufferAvailable -> false");
            UnhookRendering();
            DetachBackBuffer();
            _renderer?.ReleaseRenderTargets();
            InvalidateVisual();
            if (!IsOverlayCard && IsLoaded && IsVisible)
            {
                // Keep a gentle heartbeat timer alive so the Dock self-heals even if Windows/RDP/RustDesk
                // skips firing a subsequent IsFrontBufferAvailableChanged(true) notification!
                EnsureLiveDxgiTimerRunning();
            }
            else
            {
                StopLiveDxgiTimer();
            }
        }
        else
        {
            _frontBufferLostMs = 0;
            DxgiBackdropSampler.LogDiag("D3DImage IsFrontBufferAvailable -> true");
            _attachedSampler?.EnsureDevicesHealthyOrRecover(force: false);
            _frozenStableFrames = 0;
            _lastRenderMs = -200;
            SyncRenderingHook();
        }
    }

    private void OnDeviceResetRequested()
    {
        if (Dispatcher.CheckAccess())
        {
            UnhookRendering();
            StopLiveDxgiTimer();
            DetachBackBuffer();
            _renderer?.ReleaseRenderTargets();
            InvalidateVisual();
            if (IsLoaded && IsVisible)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    if (IsLoaded && IsVisible)
                    {
                        _frozenStableFrames = 0;
                        _lastRenderMs = -200;
                        SyncRenderingHook();
                    }
                });
            }
        }
        else
        {
            Dispatcher.BeginInvoke(OnDeviceResetRequested);
        }
    }

    private void OnExternalBackdropInvalidated()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _frozenStableFrames = 0;
            _lastRenderMs = -200;
            SyncRenderingHook();
        });
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double ShadowPadding
    {
        get => (double)GetValue(ShadowPaddingProperty);
        set => SetValue(ShadowPaddingProperty, value);
    }

    public GlassOpacityPreset OpacityPreset
    {
        get => (GlassOpacityPreset)GetValue(OpacityPresetProperty);
        set => SetValue(OpacityPresetProperty, value);
    }

    public bool IsDarkMode
    {
        get => (bool)GetValue(IsDarkModeProperty);
        set => SetValue(IsDarkModeProperty, value);
    }

    public bool IsOverlayCard
    {
        get => (bool)GetValue(IsOverlayCardProperty);
        set => SetValue(IsOverlayCardProperty, value);
    }

    public double ActiveBoxWidth
    {
        get => (double)GetValue(ActiveBoxWidthProperty);
        set => SetValue(ActiveBoxWidthProperty, value);
    }

    public bool IsClippedBackdrop
    {
        get => (bool)GetValue(IsClippedBackdropProperty);
        set => SetValue(IsClippedBackdropProperty, value);
    }

    public GlassBackdropSampleMode BackdropSampleMode
    {
        get => (GlassBackdropSampleMode)GetValue(BackdropSampleModeProperty);
        set => SetValue(BackdropSampleModeProperty, value);
    }

    /// <summary>
    /// Current vertical auto-hide slide offset (in DIPs) reported by DockWindow:
    /// 0 = resting visible, >= 80 = completely off-screen hidden, in-between = actively sliding across bottom edge.
    /// </summary>
    public double DockSlideOffsetDip { get; set; }

    /// <summary>
    /// True while DockWindow is actively transitioning between hidden and visible.
    /// </summary>
    public bool IsDockSliding { get; set; }

    private long _lastDockSlideMs = -10_000;

    public void NotifyMoved()
    {
        _frozenStableFrames = 0;
        _lastRenderMs = -200;
        SyncRenderingHook();
    }

    public void AttachSampler(DxgiBackdropSampler sampler)
    {
        if (ReferenceEquals(_attachedSampler, sampler) && _renderer is not null)
        {
            SyncRenderingHook();
            return;
        }

        if (_attachedSampler is not null)
        {
            _attachedSampler.WallpaperOrModeChanged -= OnExternalBackdropInvalidated;
        }

        DetachBackBuffer();
        _renderer?.Dispose();
        _attachedSampler = sampler;
        _attachedSampler.WallpaperOrModeChanged += OnExternalBackdropInvalidated;
        _renderer = new LiquidGlassRenderer(sampler);
        SyncRenderingHook();
    }

    private void SyncRenderingHook()
    {
        bool shouldHook = IsLoaded && IsVisible && _renderer is not null;
        if (shouldHook && !_isHooked)
        {
            _isHooked = true;
            _frozenStableFrames = 0;
            _lastRenderMs = -200;
            CompositionTarget.Rendering += OnRendering;
        }
        else if (!shouldHook && _isHooked)
        {
            UnhookRendering();
        }
    }

    private void UnhookRendering()
    {
        if (_isHooked)
        {
            _isHooked = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void EnsureLiveDxgiTimerRunning()
    {
        if (!IsLoaded || !IsVisible || _renderer is null) return;
        if (_liveDxgiTimer is null)
        {
            _liveDxgiTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(110)
            };
            _liveDxgiTimer.Tick += (_, _) =>
            {
                if (!IsVisible || _renderer is null)
                {
                    StopLiveDxgiTimer();
                    return;
                }
                RenderOneFrame();
                // NEVER stop the recovery timer while !_hasValidFrame (prevents permanent fallback lock!)
                if (_hasValidFrame && _renderer.IsUsingStaticWallpaper)
                {
                    StopLiveDxgiTimer();
                }
            };
        }
        if (!_liveDxgiTimer.IsEnabled)
        {
            _liveDxgiTimer.Start();
        }
    }

    private void StopLiveDxgiTimer()
    {
        if (_liveDxgiTimer is { IsEnabled: true })
        {
            _liveDxgiTimer.Stop();
        }
    }

    private void DetachBackBuffer()
    {
        if (_boundSurfacePtr != 0 || _hasValidFrame)
        {
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, nint.Zero);
            }
            catch { }
            finally
            {
                _d3dImage.Unlock();
            }

            _boundSurfacePtr = 0;
            _boundWidthPx = 0;
            _boundHeightPx = 0;
            _hasValidFrame = false;
            _frozenStableFrames = 0;
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        RenderOneFrame();
    }

    private void RenderOneFrame()
    {
        if (!IsVisible || _renderer is null || ActualWidth < 4 || ActualHeight < 4) return;
        if (!_d3dImage.IsFrontBufferAvailable)
        {
            // Allow 1.5s grace during GPU TDR / lock screen; if front buffer stays unavailable longer
            // (e.g. RDP / RustDesk / GameViewer virtual display), proceed using SetBackBuffer's software fallback!
            if (_frontBufferLostMs == 0) _frontBufferLostMs = _throttleClock.ElapsedMilliseconds;
            if ((_throttleClock.ElapsedMilliseconds - _frontBufferLostMs) < 1500) return;
        }
        else
        {
            _frontBufferLostMs = 0;
        }

        long nowMs = _throttleClock.ElapsedMilliseconds + _staggerOffsetMs;
        if (_hasValidFrame && !_renderer.IsUsingStaticWallpaper && (nowMs - _lastRenderMs) < MinBackdropRefreshIntervalMs)
        {
            return;
        }

        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return;

        var dpiMatrix = source.CompositionTarget.TransformToDevice;
        Point topLeftPx = PointToScreen(new Point(0, 0));
        int widthPx = Math.Max(4, (int)Math.Round(ActualWidth * dpiMatrix.M11));
        int heightPx = Math.Max(4, (int)Math.Round(ActualHeight * dpiMatrix.M22));

        int leftPx = (int)Math.Round(topLeftPx.X);
        int topPx = (int)Math.Round(topLeftPx.Y);

        // For DockBackdrop: always sample using the Dock's true RESTING screen Y (subtracting SlideTransform.Y)
        // so that (1) hidden off-screen Docks still map to the exact right monitor and pre-render the clean
        // unobstructed background BEFORE emerging, and (2) while the Dock is actively crossing the bottom screen
        // edge (or within 260ms of landing while DXGI flushes), we simply hold the already-clean pre-slide glass
        // frame — ZERO rainbow stripes, ZERO horizontal scanline, and ZERO gray-to-white color jump!
        int effectiveSampleMode = (int)BackdropSampleMode;
        if (BackdropSampleMode == GlassBackdropSampleMode.DockBackdrop)
        {
            long elapsedMs = _throttleClock.ElapsedMilliseconds;
            bool crossingBottomEdge = IsDockSliding || (DockSlideOffsetDip > 0.25 && DockSlideOffsetDip < 80.0);
            if (crossingBottomEdge)
            {
                _lastDockSlideMs = elapsedMs;
            }

            if (DockSlideOffsetDip > 0.25)
            {
                topPx -= (int)Math.Round(DockSlideOffsetDip * dpiMatrix.M22);
            }

            bool inHoldWindow = crossingBottomEdge || (elapsedMs - _lastDockSlideMs) < 260;
            if (inHoldWindow)
            {
                if (_hasValidFrame && _boundWidthPx == widthPx && _boundHeightPx == heightPx)
                {
                    return;
                }
                effectiveSampleMode = (int)GlassBackdropSampleMode.DockFlanksOnly;
            }
        }

        // Compute interactive press ripple & hover wave (stay alive at display Hz only while ripple/wave active!)
        long elapsedRipple = _throttleClock.ElapsedMilliseconds - _rippleStartMs;
        bool rippleActive = elapsedRipple >= 0 && elapsedRipple < RippleDurationMs;
        System.Numerics.Vector4 ripplePx = System.Numerics.Vector4.Zero;
        if (rippleActive)
        {
            float t = (float)(elapsedRipple / RippleDurationMs);
            float eased = 1f - (1f - t) * (1f - t);
            float maxR = (float)(Math.Max(ActualWidth, ActualHeight) * 0.48 * dpiMatrix.M11);
            ripplePx = new System.Numerics.Vector4(
                (float)(_rippleCenterXDip * dpiMatrix.M11),
                (float)(_rippleCenterYDip * dpiMatrix.M22),
                MathF.Max(14f, eased * maxR),
                (1f - t) * (1f - t) * 0.92f);
        }
        bool waveActive = _waveDip.Z > 0.05f;
        System.Numerics.Vector4 wavePx = waveActive
            ? new System.Numerics.Vector4(
                _waveDip.X * (float)dpiMatrix.M11,
                _waveDip.Y * (float)dpiMatrix.M11,
                _waveDip.Z * (float)dpiMatrix.M22,
                0f)
            : System.Numerics.Vector4.Zero;

        // Both Overlay Cards AND static-wallpaper surfaces (e.g. Dock on standard Windows wallpaper)
        // unhook CompositionTarget.Rendering for 0 Hz idle CPU once their screen geometry & effects settle!
        int currentTintVer = System.Threading.Volatile.Read(ref _globalTintVersion);
        bool canParkAtZeroHz = !rippleActive && !waveActive && (IsOverlayCard || _renderer.IsUsingStaticWallpaper);
        if (canParkAtZeroHz && _hasValidFrame
            && _frozenLeftPx == leftPx && _frozenTopPx == topPx
            && _frozenWidthPx == widthPx && _frozenHeightPx == heightPx
            && _frozenPreset == OpacityPreset && _frozenDarkMode == IsDarkMode
            && _frozenTintVersion == currentTintVer)
        {
            if (++_frozenStableFrames >= 2)
            {
                UnhookRendering();
                StopLiveDxgiTimer();
            }
            return;
        }

        var rectPx = new ScreenRect(
            leftPx,
            topPx,
            leftPx + widthPx,
            topPx + heightPx);

        float radiusPx = (float)(CornerRadius * dpiMatrix.M11);
        float shadowPadPx = IsClippedBackdrop ? -1f : (float)(ShadowPadding * dpiMatrix.M11);
        float activeBoxWidthPx = ActiveBoxWidth > 1.0 ? (float)(ActiveBoxWidth * dpiMatrix.M11) : 0f;
        bool effectiveDark = _globalTintStyle == GlassTintStyle.Dark || IsDarkMode;
        var renderParams = GlassRenderParams.FromPreset(OpacityPreset, effectiveDark, radiusPx, IsOverlayCard);
        if (IsOverlayCard)
        {
            // Scale overlay TintAlpha with user's WindowOpacity slider (0.45..1.0) so Popups show
            // genuine blurred Liquid Glass translucency while keeping text razor-crisp.
            float sliderScale = (float)Math.Clamp((_globalOverlayOpacity - 0.35) / 0.65, 0.30, 1.15);
            float overlayFactor = OpacityPreset switch
            {
                GlassOpacityPreset.Clear => effectiveDark ? 0.62f : 0.56f,
                GlassOpacityPreset.Balanced => effectiveDark ? 0.76f : 0.72f,
                _ => effectiveDark ? 0.88f : 0.86f
            };
            renderParams = renderParams with
            {
                TintAlpha = Math.Clamp(renderParams.TintAlpha * overlayFactor * sliderScale, 0.14f, 0.82f)
            };
        }
        if (_globalTintStyle == GlassTintStyle.Tinted)
        {
            var ac = _globalAccentColor;
            renderParams = renderParams with
            {
                CustomTintR = ac.R / 255f,
                CustomTintG = ac.G / 255f,
                CustomTintB = ac.B / 255f,
                CustomTintWeight = IsOverlayCard ? 0.12f : 0.28f
            };
        }
        else if (_globalTintStyle == GlassTintStyle.Dark)
        {
            renderParams = renderParams with
            {
                TintAlpha = MathF.Min(0.88f, renderParams.TintAlpha + (IsOverlayCard ? 0.08f : 0.14f)),
                CustomTintR = 0.05f,
                CustomTintG = 0.06f,
                CustomTintB = 0.09f,
                CustomTintWeight = 0.55f
            };
        }

        if (_renderer.RenderSurface(rectPx, renderParams, shadowPadPx, activeBoxWidthPx, DetachBackBuffer, out bool frameUpdated, effectiveSampleMode, preferCachedFrame: IsOverlayCard, waveParams: wavePx, rippleParams: ripplePx, remoteDesktopSafe: _globalRemoteDesktopSafe)
            && _renderer.SharedD3D9SurfacePtr != 0)
        {
            _lastRenderMs = nowMs;
            _firstMissMs = 0;
            bool wasValid = _hasValidFrame;
            if (IsOverlayCard || _renderer.IsUsingStaticWallpaper)
            {
                _frozenLeftPx = leftPx;
                _frozenTopPx = topPx;
                _frozenWidthPx = widthPx;
                _frozenHeightPx = heightPx;
                _frozenPreset = OpacityPreset;
                _frozenDarkMode = IsDarkMode;
                _frozenTintVersion = currentTintVer;
                _frozenStableFrames = 0;
            }
            else
            {
                // Live DXGI mode (Wallpaper Engine): drop 60-240Hz CompositionTarget.Rendering and tick at ~9Hz!
                UnhookRendering();
                EnsureLiveDxgiTimerRunning();
            }

            nint ptr = _renderer.SharedD3D9SurfacePtr;
            if (frameUpdated || _boundSurfacePtr != ptr || !_hasValidFrame)
            {
                bool bindFailed = false;
                _d3dImage.Lock();
                try
                {
                    if (_boundSurfacePtr != ptr)
                    {
                        _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, ptr, enableSoftwareFallback: true);
                        _boundSurfacePtr = ptr;
                    }
                    if (_d3dImage.PixelWidth > 0 && _d3dImage.PixelHeight > 0)
                    {
                        _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _d3dImage.PixelWidth, _d3dImage.PixelHeight));
                        _boundWidthPx = widthPx;
                        _boundHeightPx = heightPx;
                        _hasValidFrame = true;
                    }
                    else
                    {
                        bindFailed = true;
                    }
                }
                catch (Exception ex)
                {
                    DxgiBackdropSampler.LogDiag($"D3DImage.SetBackBuffer failed: {ex.GetType().Name}: {ex.Message}");
                    bindFailed = true;
                }
                finally
                {
                    _d3dImage.Unlock();
                }

                if (bindFailed)
                {
                    _boundSurfacePtr = 0;
                    _boundWidthPx = 0;
                    _boundHeightPx = 0;
                    _hasValidFrame = false;
                    _renderer.ReleaseRenderTargets();
                    _attachedSampler?.EnsureDevicesHealthyOrRecover(force: true);
                    if (!IsOverlayCard) EnsureLiveDxgiTimerRunning();
                    return;
                }

                // AddDirtyRect already invalidates the D3DImage in milcore; only call InvalidateVisual on first valid frame!
                if (!wasValid)
                {
                    InvalidateVisual();
                }
            }
        }
        else if (_hasValidFrame)
        {
            // Retain the last valid Liquid Glass frame across transient DXGI timeouts/AccessLost
            // so the Dock NEVER flashes to a gray fallback rectangle!
            if (_firstMissMs == 0)
            {
                _firstMissMs = nowMs;
            }
            else if ((nowMs - _firstMissMs) >= TransientMissGraceMs)
            {
                DetachBackBuffer();
                InvalidateVisual();
                if (!IsOverlayCard)
                {
                    UnhookRendering();
                    EnsureLiveDxgiTimerRunning();
                }
            }
        }
        else if (!IsOverlayCard)
        {
            // Keep polling gently via timer so Dock self-heals automatically once GPU/DXGI recovers!
            UnhookRendering();
            EnsureLiveDxgiTimerRunning();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 2 || ActualHeight < 2) return;

        var fullRect = new Rect(0, 0, ActualWidth, ActualHeight);
        if (_hasValidFrame && _d3dImage.PixelWidth > 0)
        {
            dc.DrawImage(_d3dImage, fullRect);
            return;
        }

        if (IsClippedBackdrop)
        {
            var barFill = IsDarkMode ? DarkBarFill : LightBarFill;
            dc.DrawRectangle(barFill, null, fullRect);
            return;
        }

        double pad = Math.Min(ShadowPadding, Math.Min(ActualWidth, ActualHeight) * 0.25);
        var inner = new Rect(pad, pad, Math.Max(1, ActualWidth - pad * 2), Math.Max(1, ActualHeight - pad * 2));
        var fill = IsOverlayCard
            ? (IsDarkMode ? DarkOverlayFill : LightOverlayFill)
            : (IsDarkMode ? DarkBarFill : LightBarFill);
        var border = IsDarkMode ? DarkFallbackBorder : LightFallbackBorder;

        dc.DrawRoundedRectangle(fill, border, inner, CornerRadius, CornerRadius);
    }

    public void Dispose()
    {
        _d3dImage.IsFrontBufferAvailableChanged -= OnFrontBufferAvailableChanged;
        GlobalTintChanged -= OnExternalBackdropInvalidated;
        GlobalDeviceResetRequested -= OnDeviceResetRequested;
        if (_attachedSampler is not null)
        {
            _attachedSampler.WallpaperOrModeChanged -= OnExternalBackdropInvalidated;
        }
        UnhookRendering();
        StopLiveDxgiTimer();
        DetachBackBuffer();
        _renderer?.Dispose();
        _renderer = null;
        _attachedSampler = null;
    }
}
