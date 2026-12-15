using System;

namespace TahoeDesk.Core.Glass;

/// <summary>
/// Analytical G3 continuous corner geometry matching Apple squircles and Atrium's corner_profile:
/// implicit curve f(x) + f(y) = 1 where f(t) = t^4 / (a + (1 - a) * t^2)
/// guarantees zero curvature and zero curvature derivative (k = dk/ds = 0) at every straight-edge join.
/// </summary>
public static class ContinuousCornerProfile
{
    /// <summary>
    /// Computes the corner reach (how far along each edge the smooth transition starts, up to 1.6*r)
    /// and shape factor <c>a</c> for a rectangle with half-extents (<paramref name="halfW"/>, <paramref name="halfH"/>)
    /// and nominal corner radius <paramref name="radius"/>.
    /// </summary>
    public static (float Reach, float ShapeA) Compute(float halfW, float halfH, float radius)
    {
        float minHalf = MathF.Min(halfW, halfH);
        float r = Math.Clamp(radius, 0f, minHalf);
        float reach = MathF.Min(r * 1.6f, minHalf);
        if (reach <= 1e-6f) return (0f, 0.02f);

        float v = 1f - 0.2928932188134525f * r / reach;
        float v2 = v * v;
        float a = (MathF.Abs(halfW - halfH) < 1e-5f && MathF.Abs(r - halfW) < 1e-5f)
            ? 0f
            : MathF.Max(0.02f, (2f * v2 * v2 - v2) / MathF.Max(1f - v2, 1e-6f));
        return (reach, a);
    }

    /// <summary>
    /// Evaluates the quarter-corner curve point (x, y) in [0, 1]^2 along parameter u in [0, 1].
    /// </summary>
    public static (double X, double Y) EvaluateUnitCorner(double a, double theta)
    {
        double c = Math.Cos(theta);
        double s = Math.Sin(theta);
        // Solve f(r*c) + f(r*s) = 1 for radius r via 3 Newton steps (converges to < 1e-7)
        double n = 1.0;
        for (int i = 0; i < 3; i++)
        {
            double vx = c * n;
            double vy = s * n;
            double vx2 = vx * vx;
            double vy2 = vy * vy;
            double denX = a + (1.0 - a) * vx2;
            double denY = a + (1.0 - a) * vy2;
            double fx = vx2 * vx2 / denX;
            double fy = vy2 * vy2 / denY;
            double dfx = 2.0 * vx * vx2 * (2.0 * a + (1.0 - a) * vx2) / (denX * denX);
            double dfy = 2.0 * vy * vy2 * (2.0 * a + (1.0 - a) * vy2) / (denY * denY);
            double denom = dfx * c + dfy * s;
            if (Math.Abs(denom) < 1e-12) break;
            n -= (fx + fy - 1.0) / denom;
        }
        return (c * n, s * n);
    }
}
