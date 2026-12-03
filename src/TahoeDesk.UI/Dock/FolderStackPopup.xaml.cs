using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Dock;

/// <summary>
/// Authentic macOS Dock Curved Fan Stack for Downloads and pinned folders.
/// Items fan upward in a graceful arc directly above the Dock icon with tilted frosted filename pills,
/// crisp real Shell file icons, spring pop-out stagger animation, and a top Finder-style Open-in-Explorer action.
/// </summary>
public partial class FolderStackPopup : Popup
{
    private const double CanvasWidthDip = 380.0;
    private const double BaseIconCenterXDip = 304.0;
    private const double RowWidthDip = 296.0;
    private const double RowHeightDip = 40.0;
    private const double StepYDip = 45.0;

    private static readonly SolidColorBrush HoverBlueBrush = Freeze(Color.FromArgb(0xEE, 0x0A, 0x84, 0xFF));
    private static readonly SolidColorBrush HoverWhiteText = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly DropShadowEffect IconShadow = CreateFrozenIconShadow();

    private readonly OutsideClickDismissHook _dismissHook;
    private string _currentFolderPath = string.Empty;
    private bool _isDarkMode = true;

    public FolderStackPopup()
    {
        InitializeComponent();
        _dismissHook = new OutsideClickDismissHook(
            CollectOpenHwnds,
            () => Dispatcher.BeginInvoke(() => IsOpen = false));

        Opened += (_, _) => _dismissHook.Start();
        Closed += (_, _) =>
        {
            _dismissHook.Stop();
            FanCanvas.Children.Clear();
        };
    }

    public nint OwnerAnchorHwnd { get; set; }

    private IEnumerable<nint> CollectOpenHwnds()
    {
        if (OwnerAnchorHwnd != 0) yield return OwnerAnchorHwnd;
        if (Child is not null && PresentationSource.FromVisual(Child) is HwndSource src && src.Handle != 0)
        {
            yield return src.Handle;
        }
    }

    public void ConfigureVisuals(DxgiBackdropSampler? sampler, GlassOpacityPreset preset, bool isDarkMode)
    {
        _ = sampler;
        _ = preset;
        _isDarkMode = isDarkMode;
    }

    public void ShowForFolder(UIElement anchor, string title, string folderPath)
    {
        if (IsOpen && string.Equals(_currentFolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
        {
            IsOpen = false;
            return;
        }

        _currentFolderPath = folderPath;
        FanCanvas.Children.Clear();

        var scanned = FolderStackScanner.Scan(folderPath, maxItems: 9);
        int totalRows = Math.Max(1, scanned.Count) + 1; // files (or empty hint) + top "在资源管理器中打开"
        double canvasHeight = totalRows * StepYDip + 46.0;
        FanCanvas.Width = CanvasWidthDip;
        FanCanvas.Height = canvasHeight;

        var rows = new List<(string Label, UIElement Icon, Action? OnClick)>(totalRows);
        if (scanned.Count == 0)
        {
            rows.Add(($"{title} 为空", BuildEmptyPlaceholderIcon(), null));
        }
        else
        {
            // Newest file sits at index 0 (closest to Dock icon), older files fan upward like macOS!
            foreach (var item in scanned)
            {
                string path = item.FullPath;
                rows.Add((item.Name, BuildFileIcon(item), () => LaunchTarget(path)));
            }
        }

        // Topmost fan item: Finder-style circular arrow "在资源管理器中打开"
        string folderTarget = folderPath;
        rows.Add(("在资源管理器中打开", BuildOpenInExplorerIcon(), () => LaunchTarget(folderTarget)));

        var pillBg = Freeze(_isDarkMode ? Color.FromArgb(0xDC, 0x24, 0x27, 0x30) : Color.FromArgb(0xE0, 0xEC, 0xED, 0xE8));
        var pillBorder = Freeze(_isDarkMode ? Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF));
        var pillFg = Freeze(_isDarkMode ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF2, 0x16, 0x18, 0x1E));

        int count = rows.Count;
        for (int i = 0; i < count; i++)
        {
            var (label, iconVisual, onClick) = rows[i];
            double t = count > 1 ? (double)i / (count - 1) : 0.0;

            // Graceful rightward arc + progressive clockwise tilt matching genuine macOS Fan Stack!
            double arcOffsetX = 32.0 * t * t;
            double iconCenterX = BaseIconCenterXDip + arcOffsetX;
            double iconCenterY = canvasHeight - 28.0 - i * StepYDip;
            double fanAngleDeg = 1.6 + 11.4 * t;

            var rowVisual = BuildFanRow(label, iconVisual, onClick, pillBg, pillBorder, pillFg, fanAngleDeg, i);

            // Row's right-side icon center sits at x = RowWidthDip - 20, y = RowHeightDip * 0.5
            Canvas.SetLeft(rowVisual, iconCenterX - (RowWidthDip - 20.0));
            Canvas.SetTop(rowVisual, iconCenterY - RowHeightDip * 0.5);
            FanCanvas.Children.Add(rowVisual);
        }

        double anchorW = anchor is FrameworkElement fe && fe.ActualWidth > 4 ? fe.ActualWidth : 52.0;
        PlacementTarget = anchor;
        HorizontalOffset = Math.Round(-(BaseIconCenterXDip - anchorW * 0.5));
        VerticalOffset = -6;
        IsOpen = true;
    }

    private Grid BuildFanRow(
        string label,
        UIElement iconVisual,
        Action? onClick,
        Brush pillBg,
        Brush pillBorder,
        Brush pillFg,
        double fanAngleDeg,
        int index)
    {
        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = pillFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 224,
            VerticalAlignment = VerticalAlignment.Center
        };

        var pill = new Border
        {
            Background = pillBg,
            BorderBrush = pillBorder,
            BorderThickness = new Thickness(0.8),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 3.5, 10, 3.5),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 10, 0),
            Child = labelText
        };

        var iconScale = new ScaleTransform(1.0, 1.0, 18, 18);
        var iconContainer = new Grid
        {
            Width = 38,
            Height = 38,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            RenderTransform = iconScale,
            Children = { iconVisual }
        };

        var rowGrid = new Grid
        {
            Width = RowWidthDip,
            Height = RowHeightDip,
            Background = Brushes.Transparent,
            Cursor = onClick is not null ? Cursors.Hand : Cursors.Arrow,
            ToolTip = label
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        Grid.SetColumn(pill, 0);
        Grid.SetColumn(iconContainer, 1);
        rowGrid.Children.Add(pill);
        rowGrid.Children.Add(iconContainer);

        // Pivot around the right-side icon center so pill and icon tilt harmoniously along the fan arc!
        var fanRotate = new RotateTransform(fanAngleDeg, RowWidthDip - 20.0, RowHeightDip * 0.5);
        var popScale = new ScaleTransform(0.72, 0.72, RowWidthDip - 20.0, RowHeightDip * 0.5);
        var popSlide = new TranslateTransform(0, 28);
        var group = new TransformGroup();
        group.Children.Add(popScale);
        group.Children.Add(fanRotate);
        group.Children.Add(popSlide);
        rowGrid.RenderTransform = group;
        rowGrid.Opacity = 0;

        // Crisp macOS spring fan-out animation staggered from bottom to top
        var delay = TimeSpan.FromMilliseconds(index * 16);
        var dur = TimeSpan.FromMilliseconds(210);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        popSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(28, 0, dur) { BeginTime = delay, EasingFunction = ease });
        popScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.72, 1.0, dur) { BeginTime = delay, EasingFunction = ease });
        popScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.72, 1.0, dur) { BeginTime = delay, EasingFunction = ease });
        rowGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { BeginTime = delay, EasingFunction = ease });

        if (onClick is not null)
        {
            rowGrid.MouseEnter += (_, _) =>
            {
                pill.Background = HoverBlueBrush;
                labelText.Foreground = HoverWhiteText;
                var hoverEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.14, TimeSpan.FromMilliseconds(110)) { EasingFunction = hoverEase });
                iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.14, TimeSpan.FromMilliseconds(110)) { EasingFunction = hoverEase });
            };
            rowGrid.MouseLeave += (_, _) =>
            {
                pill.Background = pillBg;
                labelText.Foreground = pillFg;
                var hoverEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(110)) { EasingFunction = hoverEase });
                iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(110)) { EasingFunction = hoverEase });
            };
            rowGrid.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                IsOpen = false;
                onClick();
            };
        }

        return rowGrid;
    }

    private UIElement BuildFileIcon(FolderStackItem item)
    {
        var bmp = SharedIconCache.GetOrExtract(item.FullPath, 64);
        if (bmp is not null)
        {
            var img = new Image
            {
                Source = bmp,
                Width = 34,
                Height = 34,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Effect = IconShadow
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        return new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(7),
            Background = Freeze(item.IsDirectory ? Color.FromRgb(0x38, 0xB6, 0xFF) : Color.FromArgb(0xE8, 0xF2, 0xF4, 0xF8)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Effect = IconShadow
        };
    }

    private static UIElement BuildOpenInExplorerIcon()
    {
        var arrow = new Path
        {
            Data = Geometry.Parse("M8,21 C8.5,14.5 12.5,11 18,11 L18,7.5 L25,13.5 L18,19.5 L18,15.6 C13.8,15.6 10.6,17.2 8.8,21 Z"),
            Fill = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF)),
            Width = 17,
            Height = 14,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        return new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = Freeze(Color.FromArgb(0xD8, 0x36, 0x3A, 0x42)),
            BorderBrush = Freeze(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Effect = IconShadow,
            Child = arrow
        };
    }

    private static UIElement BuildEmptyPlaceholderIcon()
    {
        return new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            Background = Freeze(Color.FromArgb(0xAA, 0x6E, 0x74, 0x80)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "∅",
                FontSize = 15,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static DropShadowEffect CreateFrozenIconShadow()
    {
        var fx = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 7,
            ShadowDepth = 2,
            Opacity = 0.42
        };
        fx.Freeze();
        return fx;
    }

    private static void LaunchTarget(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }
}
