using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Fast, exact 2D projective homography warper matching Atrium Desktop's Stage Manager
/// (22 deg Y-axis perspective tilt + 0.45 vertical keystone + smooth rounded corners + AA edges).
/// Operates directly in sRGB BGRA32 — completely eliminates WPF Viewport3D's gamma washout!
/// </summary>
public static class PerspectiveCardWarper
{
    /// <summary>
    /// Warps <paramref name="source"/> into a perspective-tilted BGRA32 <see cref="BitmapSource"/>
    /// with true sRGB colors, rounded corners, and smooth outer-edge antialiasing.
    /// </summary>
    public static BitmapSource WarpCard(
        BitmapSource source,
        int outWidth,
        int outHeight,
        double yawDegrees,
        double verticalKeystoneOffset,
        double cornerRadiusPx = 10.0)
    {
        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int sw = bgra.PixelWidth;
        int sh = bgra.PixelHeight;
        int srcStride = sw * 4;
        byte[] srcPx = new byte[srcStride * sh];
        bgra.CopyPixels(srcPx, srcStride, 0);

        // Compute the 4 projected destination corners in [0..outWidth, 0..outHeight]
        double rad = yawDegrees * Math.PI / 180.0;
        double cosY = Math.Cos(rad);
        double sinY = Math.Sin(rad);

        const double depth = 340.0;
        const double pad = 4.0;
        double hw = (outWidth - pad * 2.0) * 0.5;
        double hh = (outHeight - pad * 2.0) * 0.5;
        double cx = outWidth * 0.5;
        double cy = outHeight * 0.5;
        double oy = cy + verticalKeystoneOffset;

        (double X, double Y) ProjectCorner(double lx, double ly)
        {
            double rx = lx * cosY;
            double rz = -lx * sinY;
            double sx = cx + rx;
            double sy = cy + ly;
            double scale = depth / Math.Max(40.0, depth - rz);
            double px = cx + (sx - cx) * scale;
            double py = oy + (sy - oy) * scale;
            return (px, py);
        }

        var p0 = ProjectCorner(-hw, -hh); // TL
        var p1 = ProjectCorner(hw, -hh);  // TR
        var p2 = ProjectCorner(hw, hh);   // BR
        var p3 = ProjectCorner(-hw, hh);  // BL

        // Fit projected quad cleanly inside [pad .. outW-pad] x [pad .. outH-pad]
        double minX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
        double maxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
        double minY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
        double maxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));
        double spanX = Math.Max(1.0, maxX - minX);
        double spanY = Math.Max(1.0, maxY - minY);
        double fit = Math.Min((outWidth - pad * 2.0) / spanX, (outHeight - pad * 2.0) / spanY);
        double ox = (outWidth - spanX * fit) * 0.5 - minX * fit;
        double oyFit = (outHeight - spanY * fit) * 0.5 - minY * fit;

        double x0 = p0.X * fit + ox, y0 = p0.Y * fit + oyFit;
        double x1 = p1.X * fit + ox, y1 = p1.Y * fit + oyFit;
        double x2 = p2.X * fit + ox, y2 = p2.Y * fit + oyFit;
        double x3 = p3.X * fit + ox, y3 = p3.Y * fit + oyFit;

        // Compute inverse homography: maps destination (x, y) -> unit source UV (u, v) in [0, 1]^2
        if (!TryComputeHomography(
            x0, y0, 0, 0,
            x1, y1, 1, 0,
            x2, y2, 1, 1,
            x3, y3, 0, 1,
            out double h00, out double h01, out double h02,
            out double h10, out double h11, out double h12,
            out double h20, out double h21))
        {
            return bgra;
        }

        int dstStride = outWidth * 4;
        byte[] dstPx = new byte[dstStride * outHeight];
        double rNormX = Math.Clamp(cornerRadiusPx / Math.Max(20.0, outWidth), 0.01, 0.25);
        double rNormY = Math.Clamp(cornerRadiusPx / Math.Max(20.0, outHeight), 0.01, 0.25);
        double aaU = 1.35 / Math.Max(16.0, outWidth);
        double aaV = 1.35 / Math.Max(16.0, outHeight);

        unsafe
        {
            fixed (byte* pSrc = srcPx)
            fixed (byte* pDst = dstPx)
            {
                for (int y = 0; y < outHeight; y++)
                {
                    double py = y + 0.5;
                    byte* dRow = pDst + y * dstStride;
                    for (int x = 0; x < outWidth; x++)
                    {
                        double px = x + 0.5;
                        double w = h20 * px + h21 * py + 1.0;
                        if (Math.Abs(w) < 1e-7) continue;
                        double invW = 1.0 / w;
                        double u = (h00 * px + h01 * py + h02) * invW;
                        double v = (h10 * px + h11 * py + h12) * invW;

                        if (u < -aaU || u > 1.0 + aaU || v < -aaV || v > 1.0 + aaV) continue;

                        // Smooth rounded-rectangle coverage in UV space
                        double cov = ComputeRoundedUvCoverage(u, v, rNormX, rNormY, aaU, aaV);
                        if (cov <= 0.004) continue;

                        double fx = Math.Clamp(u, 0.0, 1.0) * (sw - 1);
                        double fy = Math.Clamp(v, 0.0, 1.0) * (sh - 1);
                        int ix0 = (int)fx;
                        int iy0 = (int)fy;
                        int ix1 = Math.Min(ix0 + 1, sw - 1);
                        int iy1 = Math.Min(iy0 + 1, sh - 1);
                        double tx = fx - ix0;
                        double ty = fy - iy0;

                        byte* s00 = pSrc + iy0 * srcStride + ix0 * 4;
                        byte* s10 = pSrc + iy0 * srcStride + ix1 * 4;
                        byte* s01 = pSrc + iy1 * srcStride + ix0 * 4;
                        byte* s11 = pSrc + iy1 * srcStride + ix1 * 4;

                        double w00 = (1.0 - tx) * (1.0 - ty);
                        double w10 = tx * (1.0 - ty);
                        double w01 = (1.0 - tx) * ty;
                        double w11 = tx * ty;

                        double b = s00[0] * w00 + s10[0] * w10 + s01[0] * w01 + s11[0] * w11;
                        double g = s00[1] * w00 + s10[1] * w10 + s01[1] * w01 + s11[1] * w11;
                        double r = s00[2] * w00 + s10[2] * w10 + s01[2] * w01 + s11[2] * w11;
                        double a = (s00[3] * w00 + s10[3] * w10 + s01[3] * w01 + s11[3] * w11) / 255.0;

                        // Subtle 1px crisp glass rim along the perimeter so dark & light windows both read cleanly
                        bool isBorder = u < 0.012 || u > 0.988 || v < 0.014 || v > 0.986;
                        if (isBorder)
                        {
                            b = b * 0.82 + 255.0 * 0.18;
                            g = g * 0.82 + 255.0 * 0.18;
                            r = r * 0.82 + 255.0 * 0.18;
                        }

                        double finalA = Math.Clamp(a * cov, 0.0, 1.0);
                        byte* dp = dRow + x * 4;
                        // Premultiplied BGRA (Pbgra32) for razor-sharp WPF compositing!
                        dp[0] = (byte)Math.Clamp(Math.Round(b * finalA), 0, 255);
                        dp[1] = (byte)Math.Clamp(Math.Round(g * finalA), 0, 255);
                        dp[2] = (byte)Math.Clamp(Math.Round(r * finalA), 0, 255);
                        dp[3] = (byte)Math.Clamp(Math.Round(255.0 * finalA), 0, 255);
                    }
                }
            }
        }

        var result = BitmapSource.Create(outWidth, outHeight, 96, 96, PixelFormats.Pbgra32, null, dstPx, dstStride);
        result.Freeze();
        return result;
    }

    private static double ComputeRoundedUvCoverage(double u, double v, double rx, double ry, double aaU, double aaV)
    {
        double dx = Math.Max(0.0, Math.Abs(u - 0.5) - (0.5 - rx));
        double dy = Math.Max(0.0, Math.Abs(v - 0.5) - (0.5 - ry));
        if (dx <= 0.0 && dy <= 0.0)
        {
            double edgeX = Math.Min(u, 1.0 - u) / aaU;
            double edgeY = Math.Min(v, 1.0 - v) / aaV;
            return Math.Clamp(Math.Min(edgeX, edgeY), 0.0, 1.0);
        }

        double nx = dx / rx;
        double ny = dy / ry;
        double dist = Math.Sqrt(nx * nx + ny * ny) - 1.0;
        double aa = Math.Max(aaU / rx, aaV / ry);
        return Math.Clamp(0.5 - dist / Math.Max(aa, 1e-4), 0.0, 1.0);
    }

    private static bool TryComputeHomography(
        double x0, double y0, double u0, double v0,
        double x1, double y1, double u1, double v1,
        double x2, double y2, double u2, double v2,
        double x3, double y3, double u3, double v3,
        out double h00, out double h01, out double h02,
        out double h10, out double h11, out double h12,
        out double h20, out double h21)
    {
        h00 = h01 = h02 = h10 = h11 = h12 = h20 = h21 = 0;

        // Solve 8x8 linear system A * h = b via Gaussian elimination with partial pivoting
        double[,] a = new double[8, 9]
        {
            { x0, y0, 1, 0,  0,  0, -x0*u0, -y0*u0, u0 },
            { 0,  0,  0, x0, y0, 1, -x0*v0, -y0*v0, v0 },
            { x1, y1, 1, 0,  0,  0, -x1*u1, -y1*u1, u1 },
            { 0,  0,  0, x1, y1, 1, -x1*v1, -y1*v1, v1 },
            { x2, y2, 1, 0,  0,  0, -x2*u2, -y2*u2, u2 },
            { 0,  0,  0, x2, y2, 1, -x2*v2, -y2*v2, v2 },
            { x3, y3, 1, 0,  0,  0, -x3*u3, -y3*u3, u3 },
            { 0,  0,  0, x3, y3, 1, -x3*v3, -y3*v3, v3 }
        };

        for (int col = 0; col < 8; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(a[col, col]);
            for (int r = col + 1; r < 8; r++)
            {
                double val = Math.Abs(a[r, col]);
                if (val > maxVal) { maxVal = val; pivot = r; }
            }
            if (maxVal < 1e-10) return false;
            if (pivot != col)
            {
                for (int c = col; c < 9; c++)
                {
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                }
            }

            double diag = a[col, col];
            for (int c = col; c < 9; c++) a[col, c] /= diag;

            for (int r = 0; r < 8; r++)
            {
                if (r == col) continue;
                double factor = a[r, col];
                if (Math.Abs(factor) < 1e-12) continue;
                for (int c = col; c < 9; c++) a[r, c] -= factor * a[col, c];
            }
        }

        h00 = a[0, 8]; h01 = a[1, 8]; h02 = a[2, 8];
        h10 = a[3, 8]; h11 = a[4, 8]; h12 = a[5, 8];
        h20 = a[6, 8]; h21 = a[7, 8];
        return true;
    }
}
