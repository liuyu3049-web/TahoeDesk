Texture2D SourceTex : register(t0);
SamplerState LinearClamp : register(s0);

cbuffer GlassConstants : register(b0)
{
    float4 SurfaceRectNorm;   // x=left/dw, y=top/dh, z=width/dw, w=height/dh
    float2 PixelSize;         // surface pixel width, height
    float2 DesktopSize;       // desktop output pixel width, height
    float CornerRadius;       // analytical G3 continuous corner radius in px
    float ShadowPadding;      // transparent outer margin in px for soft drop shadow (<0 = flat backdrop mode)
    float RefractionBand;     // edge circular-lens refraction rim thickness in px
    float RefractionStrength; // optical refraction magnitude
    float BlurRadius;         // Gaussian spread in px
    float TintAlpha;          // glass tint opacity
    float SpecularStrength;   // rim highlight & vibrancy intensity
    float IsDarkMode;         // 1.0 = dark, 0.0 = light
    float ActiveBoxWidthPx;   // >0 = GPU-animated capsule width inside fixed full-width surface
    float SampleMode;         // 0 = direct behind, 1 = flank reflect (Dock), 2/3 = split widget flanks
    float Dispersion;         // RGB chromatic dispersion factor along refraction offset
    float VibrancyBoost;      // macOS vibrancy saturation/brightness multiplier
    float4 CustomTint;        // rgb = adaptive wallpaper / dusk tint color, a = blend weight
    float4 WaveParams;        // x = hover wave centerX (px), y = halfWidth (px), z = upward lift (px), w = unused
    float4 RippleParams;      // x = ripple centerX (px), y = centerY (px), z = ringRadius (px), w = strength (0..1)
};

struct VSOut
{
    float4 Pos : SV_Position;
    float2 UV  : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.UV = uv;
    o.Pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

// 9-tap hardware-bilinear Gaussian offsets & weights (fast, banding-free)
static const float BlurOffsets[5] = { 0.0, 1.384615, 3.230769, 5.153846, 7.0 };
static const float BlurWeights[5] = { 0.204164, 0.304005, 0.093913, 0.033800, 0.011000 };

// Analytical G3 continuous corner profile (zero curvature & zero curvature-derivative at straight joins: k = dk/ds = 0)
float2 cornerProfile(float2 b, float r)
{
    r = clamp(r, 0.0, min(b.x, b.y));
    float reach = min(r * 1.6, min(b.x, b.y));
    float v = 1.0 - 0.2928932188134525 * r / max(reach, 1e-6);
    float v2 = v * v;
    float a = (abs(b.x - b.y) < 1e-4 && abs(r - b.x) < 1e-4)
        ? 0.0
        : max(0.02, (2.0 * v2 * v2 - v2) / max(1.0 - v2, 1e-6));
    return float2(reach, a);
}

float cornerEdge(float2 q, float2 profile)
{
    float r = profile.x;
    float a = profile.y;
    if (r <= 0.0 || min(q.x, q.y) <= 0.0)
        return max(q.x, q.y) - r;
    float2 v = q / r;
    float2 v2 = v * v;
    float2 den = a + (1.0 - a) * v2;
    float2 derivative = 2.0 * v * v2 * (2.0 * a + (1.0 - a) * v2) / (den * den);
    return (dot(v2 * v2 / den, 1.0) - 1.0) * r / max(length(derivative), 1e-6);
}

float sdCorner(float2 q, float r, float a)
{
    if (min(q.x, q.y) <= 0.0)
        return max(q.x, q.y) - r;
    if (r <= 0.0)
        return length(q);
    float n = length(q);
    float2 v = float2(0.0, 0.0);
    float2 derivative = float2(1.0, 0.0);
    [unroll]
    for (int i = 0; i < 2; ++i)
    {
        v = q / max(n, 1e-6);
        float2 v2 = v * v;
        float2 den = a + (1.0 - a) * v2;
        float2 f = v2 * v2 / den;
        derivative = 2.0 * v * v2 * (2.0 * a + (1.0 - a) * v2) / (den * den);
        n *= 1.0 + (f.x + f.y - 1.0) / max(dot(v, derivative), 1e-6);
    }
    return (n - r) * dot(v, derivative) / max(length(derivative), 1e-6);
}

float sdG3RoundRect(float2 p, float2 halfSize, float radius, bool exactEdge)
{
    if (radius <= 0.5)
    {
        float2 q0 = abs(p) - halfSize;
        return length(max(q0, 0.0)) + min(max(q0.x, q0.y), 0.0);
    }
    float2 profile = cornerProfile(halfSize, radius);
    float2 q = abs(p) - halfSize + profile.x;
    return exactEdge ? cornerEdge(q, profile) : sdCorner(q, profile.x, profile.y);
}

// Applies optional C3 Dock hover wave bump (stretches top of capsule smoothly upward while keeping bottom edge anchored)
float2 ApplyWaveWarp(float2 p, float2 center, float2 halfBox)
{
    if (WaveParams.z > 0.05)
    {
        float pxX = p.x + center.x;
        float x = (pxX - WaveParams.x) / max(WaveParams.y, 1.0);
        float w = saturate(1.0 - x * x);
        float lift = WaveParams.z * w * w * w * w;
        float shapeBottom = halfBox.y;
        float height = max(halfBox.y * 2.0, 1.0);
        p.y = shapeBottom - (shapeBottom - p.y) * height / (height + lift);
    }
    return p;
}

// Pass 1 (Half-Resolution): Horizontal Gaussian blur from desktop/wallpaper texture
float4 PSBlurH(VSOut inp) : SV_Target
{
    float2 desktopUV = SurfaceRectNorm.xy + inp.UV * SurfaceRectNorm.zw;
    float scaleX = (BlurRadius / 7.0) / max(DesktopSize.x, 1.0);

    if (SampleMode > 0.5)
    {
        float marginX = 10.0 / max(DesktopSize.x, 1.0);
        float leftX;
        float rightX;
        float t;
        if (SampleMode > 3.5)
        {
            // DockFlanksOnly (SampleMode == 4): fallback if no pre-slide frame exists yet;
            // horizontally blurred across 32px around leftX/rightX at fixed bottom band so a single dark
            // status-bar glyph can never tint half the Dock gray.
            leftX = saturate(SurfaceRectNorm.x - marginX);
            rightX = saturate(SurfaceRectNorm.x + SurfaceRectNorm.z + marginX);
            t = smoothstep(0.0, 1.0, inp.UV.x);
            float deskH = max(DesktopSize.y, 1.0);
            float deskW = max(DesktopSize.x, 1.0);
            float yBot = saturate(1.0 - 5.0 / deskH);
            float dxF = 8.0 / deskW;
            float3 colL = SourceTex.Sample(LinearClamp, float2(leftX, yBot)).rgb * 0.34
                        + (SourceTex.Sample(LinearClamp, float2(saturate(leftX - dxF), yBot)).rgb +
                           SourceTex.Sample(LinearClamp, float2(saturate(leftX + dxF), yBot)).rgb) * 0.23
                        + (SourceTex.Sample(LinearClamp, float2(saturate(leftX - dxF * 2.0), yBot)).rgb +
                           SourceTex.Sample(LinearClamp, float2(saturate(leftX + dxF * 2.0), yBot)).rgb) * 0.10;
            float3 colR = SourceTex.Sample(LinearClamp, float2(rightX, yBot)).rgb * 0.34
                        + (SourceTex.Sample(LinearClamp, float2(saturate(rightX - dxF), yBot)).rgb +
                           SourceTex.Sample(LinearClamp, float2(saturate(rightX + dxF), yBot)).rgb) * 0.23
                        + (SourceTex.Sample(LinearClamp, float2(saturate(rightX - dxF * 2.0), yBot)).rgb +
                           SourceTex.Sample(LinearClamp, float2(saturate(rightX + dxF * 2.0), yBot)).rgb) * 0.10;
            return float4(lerp(colL, colR, t), 1.0);
        }
        else if (SampleMode > 2.5)
        {
            leftX = saturate(SurfaceRectNorm.x - SurfaceRectNorm.z - marginX * 2.2);
            rightX = saturate(SurfaceRectNorm.x + SurfaceRectNorm.z + marginX);
            t = 0.5 + smoothstep(0.0, 1.0, inp.UV.x) * 0.5;
        }
        else if (SampleMode > 1.5)
        {
            leftX = saturate(SurfaceRectNorm.x - marginX);
            rightX = saturate(SurfaceRectNorm.x + SurfaceRectNorm.z * 2.0 + marginX * 2.2);
            t = smoothstep(0.0, 1.0, inp.UV.x) * 0.5;
        }
        else
        {
            // DockBackdrop (SampleMode == 1): sample the unobstructed X-aligned strip strictly BELOW the Dock
            // capsule (the 6-8px gap between the capsule bottom and screen bottom) blended with left/right
            // flanks at the exact same bottom band. Only blends colBelow when a real >=4px clear gap exists below
            // the capsule (so sliding animations can NEVER self-capture the Dock's own icons!).
            leftX = saturate(SurfaceRectNorm.x - marginX);
            rightX = saturate(SurfaceRectNorm.x + SurfaceRectNorm.z + marginX);
            t = smoothstep(0.0, 1.0, inp.UV.x);

            float deskH = max(DesktopSize.y, 1.0);
            float capsuleBottomPx = (SurfaceRectNorm.y + SurfaceRectNorm.w) * deskH;
            float gapBelowPx = deskH - capsuleBottomPx;
            float belowWeight = smoothstep(4.0, 5.5, gapBelowPx) * 0.78;

            float yBot1 = saturate(1.0 - 4.5 / deskH);
            float yBot2 = saturate(1.0 - 11.0 / deskH);
            float3 colL = SourceTex.Sample(LinearClamp, float2(leftX, yBot1)).rgb * 0.65
                        + SourceTex.Sample(LinearClamp, float2(leftX, yBot2)).rgb * 0.35;
            float3 colR = SourceTex.Sample(LinearClamp, float2(rightX, yBot1)).rgb * 0.65
                        + SourceTex.Sample(LinearClamp, float2(rightX, yBot2)).rgb * 0.35;
            float3 colFlanks = lerp(colL, colR, t);

            if (belowWeight <= 0.001)
            {
                return float4(colFlanks, 1.0);
            }

            float belowY = min(1.0 - 3.5 / deskH, (capsuleBottomPx + min(gapBelowPx * 0.42, 2.5)) / deskH);
            float ux = saturate(desktopUV.x);
            float deskW = max(DesktopSize.x, 1.0);
            // Zero-gap bilinear Gaussian across 89 contiguous pixels ([-44px..+44px], 2px bilinear pair stride, sigma = 22px):
            // Every single source pixel is covered with ZERO skipped pixels, completely eliminating any banding/stripes
            // even across a 1px dark window border between desktop wallpaper and a bright white app!
            float3 colBelow = SourceTex.Sample(LinearClamp, float2(ux, belowY)).rgb;
            float wSum = 1.0;
            [unroll]
            for (int k = 1; k <= 22; k++)
            {
                float pxOff = k * 2.0 - 0.5;
                float w = exp(-(pxOff * pxOff) / (2.0 * 22.0 * 22.0)) * 2.0;
                float uOff = pxOff / deskW;
                colBelow += (SourceTex.Sample(LinearClamp, float2(saturate(ux - uOff), belowY)).rgb +
                             SourceTex.Sample(LinearClamp, float2(saturate(ux + uOff), belowY)).rgb) * w;
                wSum += 2.0 * w;
            }
            colBelow /= wSum;

            return float4(lerp(colFlanks, colBelow, belowWeight), 1.0);
        }
        float y = saturate(desktopUV.y);
        float dy1 = 0.016;
        float dy2 = 0.036;
        float dy3 = 0.062;
        float3 colL =
            SourceTex.Sample(LinearClamp, float2(leftX, y)).rgb * 0.24 +
            (SourceTex.Sample(LinearClamp, float2(leftX, saturate(y - dy1))).rgb + SourceTex.Sample(LinearClamp, float2(leftX, saturate(y + dy1))).rgb) * 0.18 +
            (SourceTex.Sample(LinearClamp, float2(leftX, saturate(y - dy2))).rgb + SourceTex.Sample(LinearClamp, float2(leftX, saturate(y + dy2))).rgb) * 0.12 +
            (SourceTex.Sample(LinearClamp, float2(leftX, saturate(y - dy3))).rgb + SourceTex.Sample(LinearClamp, float2(leftX, saturate(y + dy3))).rgb) * 0.08;
        float3 colR =
            SourceTex.Sample(LinearClamp, float2(rightX, y)).rgb * 0.24 +
            (SourceTex.Sample(LinearClamp, float2(rightX, saturate(y - dy1))).rgb + SourceTex.Sample(LinearClamp, float2(rightX, saturate(y + dy1))).rgb) * 0.18 +
            (SourceTex.Sample(LinearClamp, float2(rightX, saturate(y - dy2))).rgb + SourceTex.Sample(LinearClamp, float2(rightX, saturate(y + dy2))).rgb) * 0.12 +
            (SourceTex.Sample(LinearClamp, float2(rightX, saturate(y - dy3))).rgb + SourceTex.Sample(LinearClamp, float2(rightX, saturate(y + dy3))).rgb) * 0.08;
        float3 colL2 = SourceTex.Sample(LinearClamp, float2(saturate(leftX - 0.03), y)).rgb;
        float3 colR2 = SourceTex.Sample(LinearClamp, float2(saturate(rightX + 0.03), y)).rgb;
        float3 blended = lerp(lerp(colL2, colL, 0.78), lerp(colR, colR2, 0.22), t);
        return float4(blended, 1.0);
    }

    float3 sum = SourceTex.Sample(LinearClamp, saturate(desktopUV)).rgb * BlurWeights[0];
    float weightSum = BlurWeights[0];

    [unroll]
    for (int i = 1; i < 5; i++)
    {
        float w = BlurWeights[i];
        float2 off = float2(BlurOffsets[i] * scaleX, 0.0);
        sum += SourceTex.Sample(LinearClamp, saturate(desktopUV + off)).rgb * w;
        sum += SourceTex.Sample(LinearClamp, saturate(desktopUV - off)).rgb * w;
        weightSum += 2.0 * w;
    }

    return float4(sum / weightSum, 1.0);
}

float3 SampleVerticalGaussian(float2 localUV, float scaleY)
{
    float3 sum = SourceTex.Sample(LinearClamp, saturate(localUV)).rgb * BlurWeights[0];
    float weightSum = BlurWeights[0];

    [unroll]
    for (int i = 1; i < 5; i++)
    {
        float w = BlurWeights[i];
        float2 off = float2(0.0, BlurOffsets[i] * scaleY);
        sum += SourceTex.Sample(LinearClamp, saturate(localUV + off)).rgb * w;
        sum += SourceTex.Sample(LinearClamp, saturate(localUV - off)).rgb * w;
        weightSum += 2.0 * w;
    }

    return sum / weightSum;
}

float3 SampleDispersedBackdrop(float2 baseUV, float2 uvOffset, float scaleY, float disp)
{
    if (disp <= 0.005 || length(uvOffset) <= 1e-5)
    {
        return SampleVerticalGaussian(baseUV + uvOffset, scaleY);
    }
    float r = SampleVerticalGaussian(baseUV + uvOffset * (1.0 + disp), scaleY).r;
    float g = SampleVerticalGaussian(baseUV + uvOffset, scaleY).g;
    float b = SampleVerticalGaussian(baseUV + uvOffset * (1.0 - disp), scaleY).b;
    return float3(r, g, b);
}

// Pass 2 (Full-Resolution): Analytical G3 Squircle + Circular Lens Refraction + RGB Dispersion + Vibrancy + Specular Rim + Ripple
float4 PSComposite(VSOut inp) : SV_Target
{
    float2 px = inp.UV * PixelSize;
    float2 center = PixelSize * 0.5;
    float scaleY = (BlurRadius / 7.0) / max(PixelSize.y, 1.0);

    // Fast flat blurred-backdrop mode (ShadowPadding < 0): full-rect blurred & vibrant glass for WPF-clipped Dock capsule
    if (ShadowPadding < -0.5)
    {
        // Subtle vertical optical lens refraction near top & bottom capsule edges (gives genuine curved-glass depth even over bright clouds!)
        float edgeY = abs(inp.UV.y - 0.5) * 2.0; // 0 at center, 1 at top/bottom edge
        float lensBand = saturate((edgeY - 0.55) / 0.45);
        float2 uvOff = float2(0.0, sign(inp.UV.y - 0.5) * lensBand * lensBand * 0.018);
        float ring = 0.0;
        if (RippleParams.w > 0.001)
        {
            float2 dv = px - RippleParams.xy;
            float dl = length(dv);
            float rw = max(RippleParams.z * 0.30, 8.0);
            float rx = (dl - RippleParams.z) / rw;
            ring = exp(-rx * rx) * RippleParams.w;
            float2 rdir = dl > 1e-3 ? dv / dl : float2(0.0, 0.0);
            uvOff += (rdir * ring * 9.0) / max(PixelSize, 1.0);
        }

        float3 blurredFlat = SampleDispersedBackdrop(inp.UV, uvOff, scaleY, Dispersion * 0.55);
        float lumaFlat = dot(blurredFlat, float3(0.2126, 0.7152, 0.0722));
        blurredFlat = lerp(lumaFlat.xxx, blurredFlat, 1.0 + 0.22 * SpecularStrength * VibrancyBoost) * (1.0 + 0.04 * SpecularStrength * VibrancyBoost);
        float3 tintFlat = IsDarkMode > 0.5 ? float3(0.11, 0.12, 0.15) : float3(0.97, 0.98, 1.00);
        if (CustomTint.a > 0.001)
        {
            tintFlat = lerp(tintFlat, CustomTint.rgb, saturate(CustomTint.a));
        }
        float3 colFlat = lerp(blurredFlat, tintFlat, TintAlpha);
        // Prevent Dock from turning pure #FFFFFF over bright white maximized pages (e.g. ChatGPT white logo becoming invisible),
        // while keeping desktop clouds (luma <= 0.88) 100% bright crystal glass!
        if (IsDarkMode <= 0.5)
        {
            float whitePageMask = smoothstep(0.89, 0.98, lumaFlat);
            colFlat = lerp(colFlat, float3(0.78, 0.81, 0.86), whitePageMask * 0.40);
        }
        float topSheen = (1.0 - smoothstep(0.0, 0.30, inp.UV.y)) * 0.055 * SpecularStrength;
        colFlat += topSheen + ring * 0.10 * (0.4 + SpecularStrength);
        return float4(saturate(colFlat), 1.0);
    }

    float halfW = ActiveBoxWidthPx > 1.0
        ? min(ActiveBoxWidthPx * 0.5, max(PixelSize.x * 0.5 - ShadowPadding, 1.0))
        : max(PixelSize.x * 0.5 - ShadowPadding, 1.0);
    float halfH = max(PixelSize.y * 0.5 - ShadowPadding, 1.0);
    float2 halfBox = float2(halfW, halfH);
    float2 pRaw = px - center;

    // Early out completely outside shadow region (+ wave room)
    if (abs(pRaw.x) > halfW + ShadowPadding + 2.0 || abs(pRaw.y) > halfH + ShadowPadding + WaveParams.z + 2.0)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float2 p = ApplyWaveWarp(pRaw, center, halfBox);
    float d = sdG3RoundRect(p, halfBox, CornerRadius, false);

    // Smooth drop shadow fading cleanly to 0 before ShadowPadding boundary
    float shadowAlpha = 0.0;
    if (d >= 0.0 && ShadowPadding > 0.5)
    {
        float ds = sdG3RoundRect(p - float2(0.0, ShadowPadding * 0.18), halfBox, CornerRadius, false);
        float edgeFade = 1.0 - smoothstep(ShadowPadding * 0.50, max(ShadowPadding - 0.5, 1.0), d);
        float dist = (max(ds, 0.0) * 0.75 + d * 0.25) / max(ShadowPadding * 0.34, 1.0);
        float shadowStrength = IsDarkMode > 0.5 ? 0.34 : 0.20;
        shadowAlpha = shadowStrength * exp(-dist * (0.85 + 0.30 * dist)) * edgeFade;
    }

    // Analytical edge AA via exact implicit edge equation near outline
    float edgeDistance = sdG3RoundRect(p, halfBox, CornerRadius, true);
    float aa = max(fwidth(edgeDistance), 1e-3);
    float coverage = d < -2.0 ? 1.0 : saturate(0.5 - edgeDistance / aa);
    if (coverage <= 0.001)
    {
        return float4(0.0, 0.0, 0.0, shadowAlpha);
    }

    float2 grad = float2(0.0, -1.0);
    float depth = max(-d, 0.0);
    float2 uvOff = float2(0.0, 0.0);

    if (CornerRadius > 0.5)
    {
        float e = 1.0;
        float2 g = float2(
            sdG3RoundRect(p + float2(e, 0.0), halfBox, CornerRadius, false) - sdG3RoundRect(p - float2(e, 0.0), halfBox, CornerRadius, false),
            sdG3RoundRect(p + float2(0.0, e), halfBox, CornerRadius, false) - sdG3RoundRect(p - float2(0.0, e), halfBox, CornerRadius, false));
        float gl = length(g);
        grad = gl > 1e-5 ? g / gl : float2(0.0, -1.0);

        // Circular lens cross-section profile (Atrium / Liquid Glass physical rim)
        float t = saturate(1.0 - depth / max(RefractionBand, 1.0));
        float profile = 1.0 - sqrt(saturate(1.0 - t * t));
        uvOff = -grad * profile * (RefractionStrength * DesktopSize / max(PixelSize, 1.0));
    }

    // Interactive press ripple ring (displacement + dent + specular pulse)
    float ring = 0.0;
    if (RippleParams.w > 0.001)
    {
        float2 dv = px - RippleParams.xy;
        float dl = length(dv);
        float rw = max(RippleParams.z * 0.30, 6.0);
        float rx = (dl - RippleParams.z) / rw;
        ring = exp(-rx * rx) * RippleParams.w;
        float2 rdir = dl > 1e-3 ? dv / dl : float2(0.0, 0.0);
        float2 ripplePx = rdir * ring * 10.0 - dv * 0.04 * RippleParams.w * saturate(1.0 - dl / max(RippleParams.z, 1.0));
        uvOff += ripplePx / max(PixelSize, 1.0);
    }

    float3 blurred = SampleDispersedBackdrop(inp.UV, uvOff, scaleY, Dispersion);

    // Vibrancy: content under glass reads richer & brighter before tint mixing (macOS parity)
    float luma = dot(blurred, float3(0.2126, 0.7152, 0.0722));
    blurred = lerp(luma.xxx, blurred, 1.0 + 0.22 * SpecularStrength * VibrancyBoost) * (1.0 + 0.04 * SpecularStrength * VibrancyBoost);

    float3 tintCol = IsDarkMode > 0.5 ? float3(0.11, 0.12, 0.15) : float3(0.97, 0.98, 1.00);
    if (CustomTint.a > 0.001)
    {
        tintCol = lerp(tintCol, CustomTint.rgb, saturate(CustomTint.a));
    }
    float3 glassCol = lerp(blurred, tintCol, TintAlpha);

    if (CornerRadius > 0.5)
    {
        float2 lightDir = normalize(float2(-0.6, -0.8));
        float lit = saturate(dot(grad, lightDir));
        float back = saturate(dot(grad, -lightDir));
        float rimLine = 1.0 - smoothstep(0.0, 1.6, depth);
        float glow = saturate(1.0 - depth / max(RefractionBand * 1.6, 1.0));
        glassCol += SpecularStrength * rimLine * (0.22 + 0.78 * lit + 0.35 * back);
        glassCol += SpecularStrength * glow * glow * lit * 0.16;

        float sheen = saturate(1.0 - (p.y + halfBox.y) / max(halfBox.y * 2.0, 1.0));
        glassCol += SpecularStrength * 0.045 * sheen * sheen;

        // Subtle bevel shade ONLY on dark/translucent glass — faded out on light/high-tint panels to prevent muddy rims!
        float band = smoothstep(0.0, RefractionBand * 0.5, depth) * (1.0 - smoothstep(RefractionBand * 0.5, RefractionBand * 1.3, depth));
        float colLuma = dot(saturate(glassCol), float3(0.2126, 0.7152, 0.0722));
        float shadeWeight = 0.025 * (1.0 - smoothstep(0.50, 0.88, colLuma)) * (1.0 - 0.75 * TintAlpha);
        glassCol *= 1.0 - shadeWeight * band * (1.0 - lit);
    }
    else
    {
        if (px.y >= PixelSize.y - 1.2)
        {
            glassCol = lerp(glassCol, IsDarkMode > 0.5 ? float3(1.0, 1.0, 1.0) : float3(0.0, 0.0, 0.0), 0.14);
        }
    }

    glassCol += ring * 0.10 * (0.4 + SpecularStrength);

    float finalAlpha = saturate(coverage + shadowAlpha * (1.0 - coverage));
    float3 premulColor = saturate(glassCol) * coverage;
    return float4(premulColor, finalAlpha);
}
