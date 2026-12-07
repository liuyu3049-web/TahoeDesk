using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Authentic macOS Stage Manager floating 3D-tilted window thumbnail card.
/// Sized strictly proportionally to the real window's dimensions (NOT uniform cards),
/// rendered with true single-vanishing-point 3D perspective tilt, optional 2nd stacked window peek,
/// crisp anti-aliased rounded corners, and a floating bottom-left macOS app icon.
/// </summary>
public partial class StageCardWindow : Window
{
    private const double PadLeftDip = 16.0;
    private const double PadRightDip = 22.0;
    private const double PadTopDip = 16.0;
    private const double PadBottomDip = 18.0;
    private const double RestYawDeg = 25.0;
    private const double HoverYawDeg = 10.0;

    private nint _selfHwnd;
    private StageAppGroup? _group;
    private bool _isDarkMode;
    private bool _isHovered;
    private double _thumbW = 120;
    private double _thumbH = 90;
    private double _verticalOffsetNorm;
    private BitmapSource? _lastFrontRaw;
    private BitmapSource? _lastBackRaw;
    private bool _lastHadBack;
    private bool _lastDarkForTexture;
    private string _lastGroupKeyForTexture = string.Empty;

    public StageCardWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(_selfHwnd);
        };

        MouseEnter += (_, _) =>
        {
            _isHovered = true;
            AnimateHoverState(hovered: true);
        };

        MouseLeave += (_, _) =>
        {
            _isHovered = false;
            AnimateHoverState(hovered: false);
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
    }

    public event Action<StageAppGroup, bool>? CardClicked;

    public void Bind(
        StageAppGroup group,
        double anchorLeftDip,
        StageCardPlacement placement,
        bool isDarkMode,
        BitmapSource? frontSnapshot,
        BitmapSource? backSnapshot)
    {
        _group = group;
        _isDarkMode = isDarkMode;

        double newW = Math.Max(36.0, placement.ThumbWidthDip);
        double newH = Math.Max(36.0, placement.ThumbHeightDip);
        bool sizeChanged = Math.Abs(newW - _thumbW) > 0.5 || Math.Abs(newH - _thumbH) > 0.5;
        bool vNormChanged = Math.Abs(placement.VerticalOffsetNorm - _verticalOffsetNorm) > 0.01;

        _thumbW = newW;
        _thumbH = newH;
        _verticalOffsetNorm = placement.VerticalOffsetNorm;

        double winW = Math.Round(_thumbW + PadLeftDip + PadRightDip);
        double winH = Math.Round(_thumbH + PadTopDip + PadBottomDip);
        Width = winW;
        Height = winH;
        Left = Math.Round(anchorLeftDip - PadLeftDip);
        Top = Math.Round(placement.TopDip - PadTopDip);

        // Position bottom-left macOS app icon overlapping the window's bottom-left corner
        IconBadgeHost.Margin = new Thickness(Math.Max(2, PadLeftDip - 10), 0, 0, Math.Max(2, PadBottomDip - 10));
        AlertDot.Visibility = group.IsFlashing ? Visibility.Visible : Visibility.Collapsed;

        BitmapSource? iconBmp = !string.IsNullOrWhiteSpace(group.ExecutablePath)
            ? SharedIconCache.GetOrExtract(group.ExecutablePath, 64)
            : null;
        AppIconImage.Source = iconBmp;
        IconBadgeHost.Visibility = iconBmp is not null ? Visibility.Visible : Visibility.Collapsed;

        string countHint = group.WindowHandles.Count > 1 ? $"（{group.WindowHandles.Count} 个窗口）" : string.Empty;
        ToolTip = $"{group.AppName}{countHint} — {group.PrimaryTitle}\n点击切换工作区 · Shift+点击并入当前台前";

        if (sizeChanged || vNormChanged || FrontCardMesh.Positions.Count == 0)
        {
            Update3DGeometryAndCamera(winW, winH);
        }

        bool hasBack = group.WindowHandles.Count > 1;
        bool needTextureUpdate =
            sizeChanged
            || !ReferenceEquals(frontSnapshot, _lastFrontRaw)
            || !ReferenceEquals(backSnapshot, _lastBackRaw)
            || hasBack != _lastHadBack
            || isDarkMode != _lastDarkForTexture
            || !string.Equals(group.GroupKey, _lastGroupKeyForTexture, StringComparison.OrdinalIgnoreCase)
            || FrontCardModel.Material is null;

        if (needTextureUpdate)
        {
            _lastFrontRaw = frontSnapshot;
            _lastBackRaw = backSnapshot;
            _lastHadBack = hasBack;
            _lastDarkForTexture = isDarkMode;
            _lastGroupKeyForTexture = group.GroupKey;

            var frontTex = RenderRoundedCardTexture(frontSnapshot, _thumbW, _thumbH, group.AppName, iconBmp, isDarkMode, isBackSheet: false);
            var frontBrush = new ImageBrush(frontTex)
            {
                Stretch = Stretch.Fill,
                ViewportUnits = BrushMappingMode.RelativeToBoundingBox
            };
            RenderOptions.SetBitmapScalingMode(frontBrush, BitmapScalingMode.HighQuality);
            frontBrush.Freeze();
            var frontMat = new EmissiveMaterial(frontBrush);
            frontMat.Freeze();
            FrontCardModel.Material = frontMat;
            FrontCardModel.BackMaterial = frontMat;

            if (hasBack)
            {
                var backTex = RenderRoundedCardTexture(backSnapshot ?? frontSnapshot, _thumbW, _thumbH, group.AppName, iconBmp, isDarkMode, isBackSheet: true);
                var backBrush = new ImageBrush(backTex)
                {
                    Stretch = Stretch.Fill,
                    ViewportUnits = BrushMappingMode.RelativeToBoundingBox
                };
                RenderOptions.SetBitmapScalingMode(backBrush, BitmapScalingMode.HighQuality);
                backBrush.Freeze();
                var backMat = new EmissiveMaterial(backBrush);
                backMat.Freeze();
                BackCardModel.Material = backMat;
                BackCardModel.BackMaterial = backMat;
                BackCardOffset.OffsetX = -Math.Clamp(_thumbW * 0.08, 6.0, 12.0);
                BackCardOffset.OffsetY = Math.Clamp(_thumbH * 0.04, 3.0, 6.0);
                BackCardOffset.OffsetZ = -18.0;
            }
            else
            {
                BackCardModel.Material = null;
                BackCardModel.BackMaterial = null;
            }
        }

        if (!IsVisible)
        {
            CardYawRotation.Angle = _isHovered ? HoverYawDeg : RestYawDeg;
            Show();
        }
    }

    public void HideCard()
    {
        _group = null;
        _isHovered = false;
        if (IsVisible) Hide();
    }

    private void Update3DGeometryAndCamera(double vpW, double vpH)
    {
        // Place quad in DIP world units so its left edge sits cleanly at PadLeftDip from window left
        double leftX = -vpW * 0.5 + PadLeftDip;
        double rightX = leftX + _thumbW;
        double topY = vpH * 0.5 - PadTopDip;
        double botY = topY - _thumbH;

        FrontCardMesh.Positions = new Point3DCollection
        {
            new Point3D(leftX, botY, 0),
            new Point3D(rightX, botY, 0),
            new Point3D(rightX, topY, 0),
            new Point3D(leftX, topY, 0)
        };

        BackCardMesh.Positions = new Point3DCollection
        {
            new Point3D(leftX, botY, 0),
            new Point3D(rightX, botY, 0),
            new Point3D(rightX, topY, 0),
            new Point3D(leftX, topY, 0)
        };

        // Pivot around the card's left edge so all cards stay crisply left-aligned along the screen edge
        CardYawTransform.CenterX = leftX;
        CardYawTransform.CenterY = (topY + botY) * 0.5;
        CardYawTransform.CenterZ = 0;

        // Exact 1:1 DIP-to-world camera distance at Z = 0 for horizontal FOV = 28°
        const double fovDeg = 28.0;
        double halfFovRad = fovDeg * Math.PI / 360.0;
        double camDist = Math.Max(260.0, vpW / (2.0 * Math.Tan(halfFovRad)));

        // Single vanishing point near monitor vertical midpoint:
        // top cards (vNorm < 0) view from below (camY < 0 -> top edge slopes down-right),
        // bottom cards (vNorm > 0) view from above (camY > 0 -> bottom edge slopes up-right)!
        double camX = _thumbW * 0.16;
        double camY = _verticalOffsetNorm * Math.Clamp(_thumbH * 1.05, 55.0, 125.0);

        StageCamera.FieldOfView = fovDeg;
        StageCamera.Position = new Point3D(camX, camY, camDist);
        StageCamera.LookDirection = new Vector3D(-camX, -camY, -camDist);
        StageCamera.UpDirection = new Vector3D(0, 1, 0);
    }

    private void AnimateHoverState(bool hovered)
    {
        if (!IsVisible) return;
        var dur = TimeSpan.FromMilliseconds(150);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        CardYawRotation.BeginAnimation(
            AxisAngleRotation3D.AngleProperty,
            new DoubleAnimation(hovered ? HoverYawDeg : RestYawDeg, dur) { EasingFunction = ease });

        HoverSlide.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(hovered ? 9.0 : 0.0, dur) { EasingFunction = ease });

        HoverScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(hovered ? 1.04 : 1.0, dur) { EasingFunction = ease });

        HoverScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(hovered ? 1.04 : 1.0, dur) { EasingFunction = ease });
    }

    private static BitmapSource RenderRoundedCardTexture(
        BitmapSource? snapshot,
        double thumbW,
        double thumbH,
        string appName,
        BitmapSource? appIcon,
        bool isDarkMode,
        bool isBackSheet)
    {
        // Render at 2x supersampling so 3D perspective mip/bilinear filtering stays razor-sharp
        int pxW = Math.Clamp((int)Math.Round(thumbW * 2.0), 72, 460);
        int pxH = Math.Clamp((int)Math.Round(thumbH * 2.0), 72, 360);
        double cornerR = Math.Clamp(Math.Min(pxW, pxH) * 0.085, 10.0, 18.0);

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen())
        {
            var rect = new Rect(0, 0, pxW, pxH);
            var clipGeo = new RectangleGeometry(rect, cornerR, cornerR);
            clipGeo.Freeze();
            dc.PushClip(clipGeo);

            if (snapshot is not null)
            {
                dc.DrawImage(snapshot, rect);
                if (isBackSheet)
                {
                    var dim = new SolidColorBrush(Color.FromArgb(0x28, 0x00, 0x00, 0x00));
                    dim.Freeze();
                    dc.DrawRectangle(dim, null, rect);
                }
            }
            else
            {
                // Sleek frosted mini-window placeholder when an already-minimized window has no snapshot yet
                var bgBrush = new LinearGradientBrush(
                    isDarkMode ? Color.FromArgb(0xEE, 0x26, 0x29, 0x34) : Color.FromArgb(0xF4, 0xF5, 0xF7, 0xFB),
                    isDarkMode ? Color.FromArgb(0xE8, 0x1A, 0x1D, 0x26) : Color.FromArgb(0xEC, 0xE6, 0xEC, 0xF6),
                    90);
                bgBrush.Freeze();
                dc.DrawRectangle(bgBrush, null, rect);

                // Subtle macOS titlebar strip + traffic lights
                double barH = Math.Clamp(pxH * 0.14, 22, 30);
                var barBrush = new SolidColorBrush(isDarkMode ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x00, 0x00, 0x00));
                barBrush.Freeze();
                dc.DrawRectangle(barBrush, null, new Rect(0, 0, pxW, barH));

                double dotY = barH * 0.5;
                double dotR = 4.2;
                DrawDot(dc, 16, dotY, dotR, Color.FromRgb(0xFF, 0x5F, 0x56));
                DrawDot(dc, 30, dotY, dotR, Color.FromRgb(0xFF, 0xBD, 0x2E));
                DrawDot(dc, 44, dotY, dotR, Color.FromRgb(0x27, 0xC9, 0x3F));

                if (appIcon is not null)
                {
                    double iconSize = Math.Clamp(Math.Min(pxW, pxH - barH) * 0.44, 34, 72);
                    double ix = (pxW - iconSize) * 0.5;
                    double iy = barH + (pxH - barH - iconSize) * 0.42;
                    dc.DrawImage(appIcon, new Rect(ix, iy, iconSize, iconSize));
                }

                if (!string.IsNullOrWhiteSpace(appName) && pxW >= 100)
                {
                    var fg = new SolidColorBrush(isDarkMode ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0x1A, 0x1C, 0x22));
                    fg.Freeze();
                    var ft = new FormattedText(
                        appName,
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                        16,
                        fg,
                        1.0)
                    {
                        MaxTextWidth = Math.Max(40, pxW - 24),
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis
                    };
                    dc.DrawText(ft, new Point((pxW - ft.Width) * 0.5, pxH - 34));
                }
            }

            // Delicate hairline macOS window edge rim
            var rimBrush = new SolidColorBrush(isDarkMode
                ? Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x36, 0x00, 0x00, 0x00));
            rimBrush.Freeze();
            var rimPen = new Pen(rimBrush, 2.0);
            rimPen.Freeze();
            dc.DrawRoundedRectangle(null, rimPen, new Rect(1, 1, pxW - 2, pxH - 2), cornerR - 1, cornerR - 1);

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void DrawDot(DrawingContext dc, double cx, double cy, double r, Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        dc.DrawEllipse(b, null, new Point(cx, cy), r, r);
    }
}
