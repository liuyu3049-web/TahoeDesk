using TahoeDesk.Core.Config;

namespace TahoeDesk.Core.Glass;

public readonly record struct GlassRenderParams(
    float CornerRadiusPx,
    float RefractionBandPx,
    float RefractionStrength,
    float BlurRadius,
    float TintAlpha,
    float SpecularStrength,
    bool IsDarkMode,
    float CustomTintR = 0f,
    float CustomTintG = 0f,
    float CustomTintB = 0f,
    float CustomTintWeight = 0f,
    float Dispersion = 0.22f,
    float VibrancyBoost = 1.0f)
{
    public static GlassRenderParams FromPreset(
        GlassOpacityPreset preset,
        bool isDarkMode,
        float cornerRadiusPx,
        bool isOverlayCard = false)
    {
        if (isOverlayCard)
        {
            // Liquid (Clear) vs Balanced vs Frosted presets calibrated after macOS Tahoe / Atrium DESIGN.md:
            // Liquid: crisp circular lens refraction + RGB chromatic dispersion + specular rim + vibrancy.
            // Frosted: deeper blur, gentle refraction, low dispersion, zero muddy inner rim on bright backgrounds.
            return preset switch
            {
                GlassOpacityPreset.Clear => new GlassRenderParams(
                    CornerRadiusPx: cornerRadiusPx,
                    RefractionBandPx: 18f,
                    RefractionStrength: 0.0042f,
                    BlurRadius: 16f,
                    TintAlpha: isDarkMode ? 0.56f : 0.54f,
                    SpecularStrength: isDarkMode ? 0.56f : 0.70f,
                    IsDarkMode: isDarkMode,
                    Dispersion: 0.24f,
                    VibrancyBoost: 1.15f),

                GlassOpacityPreset.Balanced => new GlassRenderParams(
                    CornerRadiusPx: cornerRadiusPx,
                    RefractionBandPx: 14f,
                    RefractionStrength: 0.0028f,
                    BlurRadius: 21f,
                    TintAlpha: isDarkMode ? 0.62f : 0.64f,
                    SpecularStrength: isDarkMode ? 0.42f : 0.54f,
                    IsDarkMode: isDarkMode,
                    Dispersion: 0.12f,
                    VibrancyBoost: 1.0f),

                _ => new GlassRenderParams(
                    CornerRadiusPx: cornerRadiusPx,
                    RefractionBandPx: 10f,
                    RefractionStrength: 0.0014f,
                    BlurRadius: 26f,
                    TintAlpha: isDarkMode ? 0.74f : 0.78f,
                    SpecularStrength: isDarkMode ? 0.28f : 0.40f,
                    IsDarkMode: isDarkMode,
                    Dispersion: 0.04f,
                    VibrancyBoost: 0.85f)
            };
        }

        // Dock & Desktop Widget Liquid / Frosted Glass presets
        // Keep Clear mode genuinely transparent & luminous so Dock never turns opaque milky-white over bright clouds
        // and Glass Widgets never turn dark charcoal like Dusk!
        return preset switch
        {
            GlassOpacityPreset.Clear => new GlassRenderParams(
                CornerRadiusPx: cornerRadiusPx,
                RefractionBandPx: 22f,
                RefractionStrength: 0.0058f,
                BlurRadius: 14f,
                TintAlpha: isDarkMode ? 0.10f : 0.11f,
                SpecularStrength: isDarkMode ? 0.68f : 0.78f,
                IsDarkMode: isDarkMode,
                Dispersion: 0.30f,
                VibrancyBoost: 1.22f),

            GlassOpacityPreset.Balanced => new GlassRenderParams(
                CornerRadiusPx: cornerRadiusPx,
                RefractionBandPx: 15f,
                RefractionStrength: 0.0038f,
                BlurRadius: 19f,
                TintAlpha: isDarkMode ? 0.24f : 0.26f,
                SpecularStrength: isDarkMode ? 0.48f : 0.60f,
                IsDarkMode: isDarkMode,
                Dispersion: 0.14f,
                VibrancyBoost: 1.02f),

            _ => new GlassRenderParams(
                CornerRadiusPx: cornerRadiusPx,
                RefractionBandPx: 10f,
                RefractionStrength: 0.0018f,
                BlurRadius: 25f,
                TintAlpha: isDarkMode ? 0.42f : 0.46f,
                SpecularStrength: isDarkMode ? 0.34f : 0.46f,
                IsDarkMode: isDarkMode,
                Dispersion: 0.04f,
                VibrancyBoost: 0.88f)
        };
    }
}
