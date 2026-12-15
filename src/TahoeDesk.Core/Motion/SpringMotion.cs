using System;

namespace TahoeDesk.Core.Motion;

/// <summary>
/// Closed-form analytical spring and exponential approach primitives
/// (Apple SwiftUI response/damping parameterization). Frame-rate independent:
/// a delayed frame lands at the exact same position and velocity as punctual frames.
/// </summary>
public readonly record struct SpringConfig(float Response = 0.4f, float Damping = 1.0f)
{
    /// <summary>Popups opening: quick with a subtle Apple-style overshoot.</summary>
    public static readonly SpringConfig Pop = new(0.36f, 0.62f);

    /// <summary>Status indicators, volume/level bars, and fluid sliders.</summary>
    public static readonly SpringConfig Smooth = new(0.48f, 0.77f);

    /// <summary>Stage Manager cards gliding into place.</summary>
    public static readonly SpringConfig Glide = new(0.42f, 0.86f);

    /// <summary>Critically damped fast fade/appear spring (no overshoot).</summary>
    public static readonly SpringConfig Fade = new(0.30f, 1.0f);

    /// <summary>Dock hover wave & magnification settle spring.</summary>
    public static readonly SpringConfig DockBounce = new(0.38f, 0.72f);

    /// <summary>
    /// Advances position <paramref name="x"/> and velocity <paramref name="v"/> toward
    /// <paramref name="target"/> over <paramref name="dtSeconds"/> using the exact closed-form solution.
    /// </summary>
    public void Step(ref float x, ref float v, float target, float dtSeconds)
    {
        if (dtSeconds <= 0f) return;
        float dt = Math.Min(dtSeconds, 0.1f);
        float w0 = 6.2831853f / MathF.Max(Response, 0.01f);
        float z = MathF.Max(Damping, 0f);
        float y0 = x - target;
        float v0 = v;
        float y, vy;

        if (MathF.Abs(z - 1f) < 1e-3f)
        {
            float e = MathF.Exp(-w0 * dt);
            float b = v0 + w0 * y0;
            y = e * (y0 + b * dt);
            vy = e * (v0 - w0 * dt * b);
        }
        else if (z < 1f)
        {
            float a = z * w0;
            float wd = w0 * MathF.Sqrt(1f - z * z);
            float e = MathF.Exp(-a * dt);
            float c = MathF.Cos(wd * dt);
            float s = MathF.Sin(wd * dt);
            y = e * (y0 * c + (v0 + a * y0) / wd * s);
            vy = e * (v0 * c - (a * v0 + w0 * w0 * y0) / wd * s);
        }
        else
        {
            float q = w0 * MathF.Sqrt(z * z - 1f);
            float r1 = -z * w0 + q;
            float r2 = -z * w0 - q;
            float c2 = (v0 - r1 * y0) / (r2 - r1);
            float c1 = y0 - c2;
            float e1 = MathF.Exp(r1 * dt);
            float e2 = MathF.Exp(r2 * dt);
            y = c1 * e1 + c2 * e2;
            vy = c1 * r1 * e1 + c2 * r2 * e2;
        }

        x = target + y;
        v = vy;
    }

    public static bool AtRest(float x, float v, float target, float eps = 0.002f) =>
        MathF.Abs(x - target) < eps && MathF.Abs(v) < eps * 5f;

    public static float EaseOutCubic(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        float u = 1f - t;
        return 1f - u * u * u;
    }

    public static float EaseInOutCubic(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t < 0.5f ? 4f * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 3f) * 0.5f;
    }

    public static float Approach(float current, float target, double dtMs, float ratePerSecond)
    {
        if (dtMs <= 0) return current;
        return current + (target - current) * (1f - MathF.Exp(-(float)(dtMs / 1000.0) * ratePerSecond));
    }
}

/// <summary>
/// Frame-rate-independent 0..1 hover/press follower (fast in, slightly slower out, matching macOS).
/// </summary>
public struct HoverFollow
{
    public const float HoverInRate = 20f;
    public const float HoverOutRate = 11f;

    public float Value;
    public double LastMs;
    public bool Moving;

    public float Step(bool active, double nowMs)
    {
        double dt = LastMs > 0 ? Math.Clamp(nowMs - LastMs, 0.0, 100.0) : 0.0;
        LastMs = nowMs;
        float target = active ? 1f : 0f;
        Value = SpringConfig.Approach(Value, target, dt, active ? HoverInRate : HoverOutRate);
        Moving = MathF.Abs(target - Value) >= 0.008f;
        if (!Moving) Value = target;
        return Value;
    }
}
