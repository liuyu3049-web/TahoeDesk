using System;
using TahoeDesk.Core.Motion;

namespace TahoeDesk.Core.Glass;

/// <summary>
/// Dual-threshold luminance hysteresis and per-region adaptive ink classifier.
/// Prevents flicker near mid-gray backgrounds (switches to dark ink above 0.50,
/// returns to light ink below 0.42) with smooth 450 ms EaseOut fade transitions.
/// </summary>
public static class AdaptiveInkClassifier
{
    public const float DarkInkAbove = 0.50f;
    public const float LightInkBelow = 0.42f;
    public const double TransitionDurationMs = 450.0;

    /// <summary>
    /// Computes perceptual Rec.709 luminance in [0, 1] from 8-bit sRGB channels.
    /// </summary>
    public static float Luminance(byte r, byte g, byte b) =>
        (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255f;

    /// <summary>
    /// Computes the effective luminance shown through a tinted glass surface.
    /// </summary>
    public static float GlassEffectiveLuminance(float backdropLuma, float tintLuma, float tintMix)
    {
        float mix = Math.Clamp(tintMix, 0f, 1f);
        return backdropLuma * (1f - mix) + tintLuma * mix;
    }

    /// <summary>
    /// Applies dual-threshold hysteresis to decide whether dark ink should be used on a region.
    /// </summary>
    public static bool NextDarkInk(bool wasDarkInk, float effectiveLuma)
    {
        if (!wasDarkInk && effectiveLuma > DarkInkAbove) return true;
        if (wasDarkInk && effectiveLuma < LightInkBelow) return false;
        return wasDarkInk;
    }
}

/// <summary>
/// Smooth 450 ms EaseOut transition between light ink (0.0) and dark ink (1.0).
/// </summary>
public struct AdaptiveInkFade
{
    public bool Initialized;
    public float From;
    public float Target;
    public double StartMs;

    public void SetTarget(float target, double nowMs, bool snap = false)
    {
        if (!Initialized || snap)
        {
            Initialized = true;
            From = Target = target;
            StartMs = nowMs;
            return;
        }
        if (MathF.Abs(Target - target) < 0.001f) return;
        From = ValueAt(nowMs);
        Target = target;
        StartMs = nowMs;
    }

    public readonly float ValueAt(double nowMs)
    {
        if (!Initialized) return Target;
        double elapsed = nowMs - StartMs;
        if (elapsed >= AdaptiveInkClassifier.TransitionDurationMs) return Target;
        float t = (float)Math.Clamp(elapsed / AdaptiveInkClassifier.TransitionDurationMs, 0.0, 1.0);
        return From + (Target - From) * SpringConfig.EaseOutCubic(t);
    }

    public readonly bool IsMoving(double nowMs) =>
        Initialized && MathF.Abs(From - Target) > 0.001f && (nowMs - StartMs) < AdaptiveInkClassifier.TransitionDurationMs;
}
