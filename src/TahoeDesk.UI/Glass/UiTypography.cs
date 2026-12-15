using System.Windows;
using System.Windows.Media;

namespace TahoeDesk.UI.Glass;

/// <summary>
/// Provides Windows 11 native TrueType UI typography (SF Pro / Segoe UI Variable Text / Microsoft YaHei UI)
/// for WPF form controls under Ideal + Grayscale + Animated (228-level smooth AA with slim native weight),
/// while MenuBar renders MiSans directly via native Direct2D + DirectWrite (DirectWriteTextRenderer).
/// </summary>
public static class UiTypography
{
    public static FontFamily MacFont { get; } =
        new("SF Pro Text, SF Pro Display, PingFang SC, Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI");

    public static void InitializeApplicationTypography(Application app)
    {
        app.Resources["MacUiFont"] = MacFont;
    }
}
