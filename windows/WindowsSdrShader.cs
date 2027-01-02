using System.Globalization;

namespace AuraTV;

/// <summary>
/// Generates dedicated libplacebo GLSL OUTPUT hook shaders for Aura TV Windows:
///   1. HDR/DV-to-SDR trim hook: exact true-black-preserving shadow recovery toe,
///      midtone bell, and relative gamma trim matching Android's RgbToneMap.java.
///   2. SDR Cinema Enhancement hook: true 3-tier (Performance / High / Cinema Pro)
///      IGN de-banding, luminance-only edge-aware FidelityFX CAS, filmic C1-shoulder
///      contrast &amp; highlight pop, and shadow-safe skin-tone-protected vibrance.
/// </summary>
internal static class WindowsSdrShader
{
    public const int TierPerformance = 1;
    public const int TierHigh = 2;
    public const int TierCinemaPro = 3;

    // Operate on the native Y plane before the RGB conversion. Keep chroma
    // untouched and avoid intermediate full-size RGBA textures at UHD.
    internal static string BuildLuma(int detail, int deband) => FormattableString.Invariant($$"""
        //!HOOK LUMA
        //!BIND HOOKED
        //!COMPONENTS 1
        //!DESC Aura SDR luma
        vec4 hook() {
            float d = {{detail}}.0 * 0.01;
            float b = {{deband}}.0 * 0.01;
            float y = HOOKED_texOff(0).r;
            float correction = 0.0;
            float mask = 0.0;
            if (b > 0.0) {
                // Share a sampling direction within each small block. Reject
                // pairs straddling an edge even when their average matches y.
                vec2 tile = floor(gl_FragCoord.xy * 0.25);
                float n = fract(dot(tile, vec2(0.75487766, 0.56984029)));
                vec2 stepUV = (n < 0.5 ? vec2(3.5, 0.0) : vec2(0.0, 3.5)) * HOOKED_pt;
                float a = HOOKED_tex(HOOKED_pos + stepUV).r - y;
                float c = HOOKED_tex(HOOKED_pos - stepUV).r - y;
                float threshold = mix(0.010, 0.032, b);
                mask = b * 0.85 * (1.0 - smoothstep(0.4 * threshold, threshold, max(abs(a), abs(c))));
                correction = 0.5 * (a + c) * mask;
            }
            if (d > 0.0) {
                vec2 h = HOOKED_pt * 0.5;
                float a = HOOKED_tex(HOOKED_pos + h).r;
                float c = HOOKED_tex(HOOKED_pos - h).r;
                float hp = y - 0.5 * (a + c);
                float core = smoothstep(0.008, 0.030, abs(hp));
                float strength = d * (0.70 + 0.30 * d);
                float sharp = hp * strength * 1.95 * core * (1.0 - min(abs(hp) * 4.5, 0.8));
                float lo = min(y, min(a,c)), hi = max(y, max(a,c));
                float margin = 0.022 * strength * (1.0 - smoothstep(0.16, 0.42, hi - lo));
                correction += clamp(sharp, lo - y - margin, hi - y + margin) * (1.0 - 0.85 * mask);
            }
            return vec4(clamp(y + correction, 0.0, 1.0), 0.0, 0.0, 1.0);
        }
        """);

    internal static bool IsUhd(int width, int height) => width >= 3600 || height >= 2000;

    internal static bool IsManualTier(string? quality) => (quality ?? "").Trim().ToLowerInvariant() is
        "perf" or "performance" or "1" or "high" or "2" or "pro" or "cinemapro" or "3";

    public static int ResolveTier(string? quality, bool lowPowerGpu = false, int width = 0, int height = 0, double fps = 0)
    {
        string q = (quality ?? "").Trim().ToLowerInvariant();
        return q switch
        {
            "perf" or "performance" or "1" => TierPerformance,
            "high" or "2" => TierHigh,
            "pro" or "cinemapro" or "3" => TierCinemaPro,
            // Auto selects Performance on low-CU integrated GPUs (e.g. 2-CU Radeon 610M) for 4K playback, High for 4K
            // above 35 fps as on Android, and Cinema Pro (Tier 3) otherwise on discrete or high-CU GPUs.
            _ => lowPowerGpu ? TierPerformance : IsUhd(width, height) && fps > 35 ? TierHigh : TierCinemaPro
        };
    }

    public static string TierLabel(int tier) => tier switch
    {
        TierPerformance => "Performance (Tier 1)",
        TierHigh => "High (Tier 2)",
        TierCinemaPro => "Cinema Pro (Tier 3)",
        _ => "Off"
    };

    /// <summary>
    /// Builds the HDR/DV-to-SDR shadow recovery toe, midtone bell, and gamma trim hook
    /// using the exact constants and formulas from Android's RgbToneMap.java.
    /// </summary>
    public static string BuildHdrTrimGlsl(int shadows, int mid, int gamma10)
    {
        double uShadows = Math.Clamp(shadows, 0, 3) * 0.85;
        double uMid = Math.Clamp(mid, -3, 3) * 0.40;
        double uGamma = Math.Clamp(gamma10, 18, 25) / 22.0;
        return string.Format(
            CultureInfo.InvariantCulture,
            """
            //!HOOK OUTPUT
            //!BIND HOOKED
            //!DESC Aura TV Shadow Recovery, Midtone & Gamma Trim

            vec4 hook() {{
                vec4 color = HOOKED_texOff(0);
                vec3 c = clamp(color.rgb, 0.0, 1.0);
                vec3 lin = pow(max(c, vec3(1e-6)), vec3(2.2));
                float gray = dot(lin, vec3(0.2627, 0.6780, 0.0593));
                if (gray > 1e-5) {{
                    float scale = 1.0;
                    float uShadows = {0:0.####};
                    if (uShadows > 0.001) {{
                        float toe = 1.0 + 36.0 * gray;
                        float lift = 1.0 + uShadows * (1.0 - gray) / (toe * toe);
                        gray *= lift;
                        scale *= lift;
                    }}
                    float uMid = {1:0.####};
                    if (abs(uMid) > 0.001) {{
                        float m = 1.0 + uMid * gray * (1.0 - gray) * (1.0 - gray);
                        gray *= m;
                        scale *= m;
                    }}
                    float uGamma = {2:0.####};
                    if (abs(uGamma - 1.0) > 0.001) {{
                        float trim = pow(max(1e-5, gray), uGamma - 1.0);
                        scale *= trim;
                    }}
                    lin = clamp(lin * scale, 0.0, 1.0);
                    c = pow(max(lin, vec3(1e-6)), vec3(1.0 / 2.2));
                    c = mix(vec3(0.0), c, step(vec3(1e-6), lin));
                }}
                return vec4(c, color.a);
            }}
            """,
            uShadows, uMid, uGamma);
    }

    /// <summary>
    /// Builds the dedicated 3-tier SDR Cinema Enhancement libplacebo OUTPUT shader matching
    /// Android's RgbToneMap.java enhanceSdr() pipeline:
    ///   - Tier 1 (Performance): 2-tap IGN deband + 2-tap diagonal luma CAS + filmic contrast + skin-safe vibrance
    ///   - Tier 2 (High): 4-tap cross IGN deband + 5-tap skin-protected luma CAS + filmic contrast + vibrance
    ///   - Tier 3 (Cinema Pro): 4-tap rotated dual-threshold gradient-axis deband + 9-tap isotropic luma CAS
    ///     with edge-coherence &amp; multi-scale local structure + filmic C1-shoulder contrast + gamut-safe vibrance
    /// </summary>
    public static string BuildSdrEnhanceGlsl(int detailPct, int contrastPct, int vibrancePct, int debandPct, int tier,
        int brightnessPct = 0, bool split = false, bool adaptive = true, bool structurePass = true,
        string meterGamma = "2.4", string meterLuma = "0.2126, 0.7152, 0.0722")
    {
        int t = Math.Clamp(tier, TierPerformance, TierCinemaPro);
        double detail = Math.Clamp(detailPct, 0, 100) * 0.01;
        double contrast = Math.Clamp(contrastPct, 0, 100) * 0.01;
        double vibrance = Math.Clamp(vibrancePct, 0, 100) * 0.01;
        double deband = Math.Clamp(debandPct, 0, 100) * 0.01;
        double brightness = Math.Clamp(brightnessPct, 0, 100) * 0.01;
        bool meter = adaptive && contrast > 0;
        // Five more samples per pixel for local structure: too much for a 4K picture, as on Android.
        bool structured = t == TierCinemaPro && structurePass;
        string tierName = TierLabel(t);

        string debandBlock = t switch
        {
            TierPerformance => """
                    float sgn = h1 < 0.5 ? 1.0 : -1.0;
                    float j = fract(h1 * 2.0);
                    vec2 dir = normalize(vec2(mix(0.55, 1.0, j), sgn * mix(1.0, 0.55, j)));
                    float rad = mix(2.5, 4.5, h2);
                    vec2 d1 = dir * rad * px;
                    vec3 s0 = HOOKED_tex(clamp(uv + d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s1 = HOOKED_tex(clamp(uv - d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 avg = 0.5 * (s0 + s1);
                    float lDiff = abs(luma709(avg) - luma709(c));
                    vec3 diff = abs(avg - c);
                    float cDiff = max(lDiff, max(diff.r, max(diff.g, diff.b)));
                    float thresh = mix(0.010, 0.032, deband);
                    float span = abs(luma709(s0 - s1));
                    float w = 1.0 - smoothstep(thresh * 0.4, thresh, max(cDiff, span * 0.5));
                    debandMask = w * deband * 0.85;
                    debandDelta = (avg - c) * debandMask;
            """,
            TierHigh => """
                    float tt = h1 * 2.0 - 1.0;
                    vec2 dir = normalize(vec2(tt, 1.0 - abs(tt)));
                    float rad = mix(4.0, 8.5, h2);
                    vec2 d1 = dir * rad * px;
                    vec2 d2 = vec2(-dir.y, dir.x) * rad * px;
                    vec3 s0 = HOOKED_tex(clamp(uv + d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s1 = HOOKED_tex(clamp(uv - d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s2 = HOOKED_tex(clamp(uv + d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s3 = HOOKED_tex(clamp(uv - d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 avg = 0.25 * (s0 + s1 + s2 + s3);
                    vec3 diff = abs(avg - c);
                    float maxDiff = max(diff.r, max(diff.g, diff.b));
                    float thresh = mix(0.012, 0.034, deband);
                    float w = 1.0 - smoothstep(thresh * 0.4, thresh, maxDiff);
                    debandMask = w * deband * 0.85;
                    debandDelta = (avg - c) * debandMask;
            """,
            _ => """
                    float ang = h1 * 6.2831853;
                    float rad = mix(5.0, 12.0, h2);
                    vec2 dir = vec2(cos(ang), sin(ang));
                    vec2 d1 = dir * rad * px;
                    vec2 d2 = vec2(-dir.y, dir.x) * rad * px;
                    vec3 s0 = HOOKED_tex(clamp(uv + d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s1 = HOOKED_tex(clamp(uv - d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s2 = HOOKED_tex(clamp(uv + d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s3 = HOOKED_tex(clamp(uv - d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 avg = 0.25 * (s0 + s1 + s2 + s3);
                    vec3 ad = abs(avg - c);
                    float avgDiff = max(ad.r, max(ad.g, ad.b));
                    vec3 md = max(max(abs(s0 - c), abs(s1 - c)), max(abs(s2 - c), abs(s3 - c)));
                    float maxNbr = max(md.r, max(md.g, md.b));
                    float avgThresh = mix(0.012, 0.032, deband);
                    float maxThresh = mix(0.028, 0.068, deband);
                    float wAvg = 1.0 - smoothstep(avgThresh * 0.4, avgThresh, avgDiff);
                    float wMax = 1.0 - smoothstep(maxThresh * 0.5, maxThresh, maxNbr);
                    vec3 pairA = 0.5 * (s0 + s1);
                    vec3 pairB = 0.5 * (s2 + s3);
                    float slopeA = abs(luma709(s0 - s1));
                    float slopeB = abs(luma709(s2 - s3));
                    float axis = smoothstep(-0.035, 0.035, slopeA - slopeB);
                    avg = mix(avg, mix(pairA, pairB, axis), 0.7);
                    vec3 err = abs(avg - c);
                    wAvg *= 1.0 - smoothstep(avgThresh * 0.5, avgThresh, max(err.r, max(err.g, err.b)));
                    debandMask = wAvg * wMax * deband * 0.88;
                    debandDelta = (avg - c) * debandMask;
            """
        };

        string structureBlock = structured
            ? """
                float structure = 0.0;
                if (detail > 0.001 || contrast > 0.001) {
                    vec2 dx = vec2(3.5 * px.x, 0.0);
                    vec2 dy = vec2(0.0, 3.5 * px.y);
                    float l = luma709(c);
                    float a = luma709(HOOKED_tex(clamp(uv + dx, vec2(0.0), vec2(1.0))).rgb);
                    float b = luma709(HOOKED_tex(clamp(uv - dx, vec2(0.0), vec2(1.0))).rgb);
                    float d = luma709(HOOKED_tex(clamp(uv + dy, vec2(0.0), vec2(1.0))).rgb);
                    float e = luma709(HOOKED_tex(clamp(uv - dy, vec2(0.0), vec2(1.0))).rgb);
                    vec4 delta = vec4(a, b, d, e) - l;
                    vec4 weight = vec4(1.0) - smoothstep(vec4(0.055), vec4(0.22), abs(delta));
                    float band = -dot(delta, weight) * 0.25;
                    float midW = smoothstep(0.045, 0.22, l) * (1.0 - smoothstep(0.78, 0.98, l));
                    structure = clamp(band, -0.052, 0.052) * midW * smoothstep(0.008, 0.032, abs(band));
                }
            """
            : "    float structure = 0.0;";

        string casBlock = (t == TierPerformance && brightness > 0 && deband == 0 ? TierHigh : t) switch
        {
            TierPerformance => """
                    vec2 halfStep = px * 0.5;
                    float la = luma709(HOOKED_tex(clamp(uv + halfStep, vec2(0.0), vec2(1.0))).rgb);
                    float lb = luma709(HOOKED_tex(clamp(uv - halfStep, vec2(0.0), vec2(1.0))).rgb);
                    float mn1 = min(lc, min(la, lb));
                    float mx1 = max(lc, max(la, lb));
                    float span1 = mx1 - mn1;
                    float hp = lc - 0.5 * (la + lb);
                    float ahp = abs(hp);
                    float core = smoothstep(0.008, 0.030, ahp);
                    float halo = 1.0 - clamp(ahp * 4.5, 0.0, 0.80);
                    float rawD = clamp(hp * strength * 1.95 * core * halo, -0.14, 0.14);
                    float margin1 = 0.022 * strength * (1.0 - smoothstep(0.16, 0.42, span1));
                    float clamped1 = clamp(lc + rawD, max(0.0, mn1 - margin1), min(1.0, mx1 + margin1));
                    sharpDelta = clamped1 - lc;
            """,
            TierHigh => """
                    float ln = luma709(HOOKED_tex(clamp(uv + vec2(0.0, -px.y), vec2(0.0), vec2(1.0))).rgb);
                    float ls = luma709(HOOKED_tex(clamp(uv + vec2(0.0,  px.y), vec2(0.0), vec2(1.0))).rgb);
                    float le = luma709(HOOKED_tex(clamp(uv + vec2( px.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float lw = luma709(HOOKED_tex(clamp(uv + vec2(-px.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float mn = min(lc, min(min(ln, ls), min(le, lw)));
                    float mx = max(lc, max(max(ln, ls), max(le, lw)));
                    float lavg = 0.25 * (ln + ls + le + lw);
                    float hp = lc - lavg;
                    float ahp = abs(hp);
                    float localSpan = mx - mn;
                    float core = smoothstep(0.007, 0.026, ahp);
                    float mxS = max(c.r, max(c.g, c.b));
                    float mnS = min(c.r, min(c.g, c.b));
                    float satS = mxS > 1e-4 ? (mxS - mnS) / mxS : 0.0;
                    float skinS = smoothstep(0.0, 0.08, c.r - c.g)
                                * smoothstep(0.0, 0.05, c.g - c.b)
                                * (1.0 - smoothstep(0.42, 0.78, satS));
                    float smoothSkin = skinS * (1.0 - smoothstep(0.05, 0.16, localSpan));
                    float amp = sqrt(clamp(min(mn, 1.0 - mx) / max(mx, 1e-4), 0.0, 1.0));
                    float gain = strength * 1.15 * amp * core * (1.0 - 0.55 * smoothSkin);
                    float margin = 0.025 * strength * (1.0 - smoothstep(0.18, 0.45, localSpan));
                    float clampedY = clamp(lc + hp * gain, max(0.0, mn - margin), min(1.0, mx + margin));
                    sharpDelta = clampedY - lc;
            """,
            _ => """
                    float ln  = luma709(HOOKED_tex(clamp(uv + vec2(0.0, -px.y), vec2(0.0), vec2(1.0))).rgb);
                    float ls  = luma709(HOOKED_tex(clamp(uv + vec2(0.0,  px.y), vec2(0.0), vec2(1.0))).rgb);
                    float le  = luma709(HOOKED_tex(clamp(uv + vec2( px.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float lw  = luma709(HOOKED_tex(clamp(uv + vec2(-px.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float lnw = luma709(HOOKED_tex(clamp(uv + vec2(-px.x, -px.y), vec2(0.0), vec2(1.0))).rgb);
                    float lne = luma709(HOOKED_tex(clamp(uv + vec2( px.x, -px.y), vec2(0.0), vec2(1.0))).rgb);
                    float lsw = luma709(HOOKED_tex(clamp(uv + vec2(-px.x,  px.y), vec2(0.0), vec2(1.0))).rgb);
                    float lse = luma709(HOOKED_tex(clamp(uv + vec2( px.x,  px.y), vec2(0.0), vec2(1.0))).rgb);
                    float mnC = min(lc, min(min(ln, ls), min(le, lw)));
                    float mxC = max(lc, max(max(ln, ls), max(le, lw)));
                    float mnD = min(min(lnw, lne), min(lsw, lse));
                    float mxD = max(max(lnw, lne), max(lsw, lse));
                    float softMin = 0.5 * (mnC + min(mnC, mnD));
                    float softMax = 0.5 * (mxC + max(mxC, mxD));
                    float lavg = (2.0 * (ln + ls + le + lw) + (lnw + lne + lsw + lse)) / 12.0;
                    float hp = lc - lavg;
                    float ahp = abs(hp);
                    float localSpan = softMax - softMin;
                    float gx = (le - lw) + 0.5 * ((lne + lse) - (lnw + lsw));
                    float gy = (ls - ln) + 0.5 * ((lsw + lse) - (lnw + lne));
                    float grad = sqrt(gx * gx + gy * gy) * 0.5;
                    float coherence = smoothstep(0.015, 0.065, grad + ahp * 0.5);
                    float core = smoothstep(0.007, 0.025, ahp) * mix(0.45, 1.0, coherence);
                    float mxS = max(c.r, max(c.g, c.b));
                    float mnS = min(c.r, min(c.g, c.b));
                    float satS = mxS > 1e-4 ? (mxS - mnS) / mxS : 0.0;
                    float skinS = smoothstep(0.0, 0.08, c.r - c.g)
                                * smoothstep(0.0, 0.05, c.g - c.b)
                                * (1.0 - smoothstep(0.42, 0.78, satS));
                    float smoothSkin = skinS * (1.0 - smoothstep(0.05, 0.16, localSpan));
                    float amp = sqrt(clamp(min(softMin, 1.0 - softMax) / max(softMax, 1e-4), 0.0, 1.0));
                    float edge = smoothstep(0.12, 0.38, localSpan);
                    float gain = strength * 1.25 * amp * core * (1.0 - 0.55 * smoothSkin)
                               * mix(0.4, 1.12, coherence) * (1.0 - 0.62 * edge);
                    float margin = 0.024 * strength * (1.0 - smoothstep(0.16, 0.42, localSpan)) * 0.45 * (1.0 - edge);
                    float coarse = strength * structure * 0.25 * (1.0 - smoothSkin);
                    float clampedY = clamp(lc + hp * gain + coarse, max(0.0, softMin - margin), min(1.0, softMax + margin));
                    sharpDelta = clampedY - lc;
            """
        };

        string structureContrastAdd = structured
            ? "    sharpDelta += contrast * structure * 0.38;"
            : "";

        string vibranceProBoost = t == TierCinemaPro
            ? "        boost *= 1.0 + 0.45 * (1.0 - skin) * (1.0 - smoothstep(0.35, 0.85, sat));"
            : "";

        return string.Format(
            CultureInfo.InvariantCulture,
            """
            {10}//!HOOK MAIN
            //!BIND HOOKED
            {11}//!DESC Aura TV SDR Cinema Enhancement ({0})

            float luma709(vec3 rgb) {{
                return dot(rgb, vec3(0.2126, 0.7152, 0.0722));
            }}

            vec3 safePow(vec3 x, float e) {{
                return mix(vec3(0.0), pow(max(x, vec3(1e-6)), vec3(e)), step(vec3(1e-6), x));
            }}

            vec4 hook() {{
                vec2 uv = HOOKED_pos;
                vec2 px = HOOKED_pt;
                vec4 color = HOOKED_texOff(0);
                vec3 c = clamp(color.rgb, 0.0, 1.0);

                {12}
                float brightness = {13:0.####};
                float detail = {1:0.####};
                float contrast = {2:0.####};
                float vibrance = {3:0.####};
                float deband = {4:0.####};

                vec3 debandDelta = vec3(0.0);
                float debandMask = 0.0;
                if (deband > 0.001) {{
                    float h1 = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
                    float h2 = fract(52.9829189 * fract(dot(gl_FragCoord.xy + vec2(17.0, 31.0), vec2(0.06711056, 0.00583715))));
            {5}
                }}

            {6}
                float sharpDelta = 0.0;
                if (detail > 0.001) {{
                    float strength = detail * (0.70 + 0.30 * detail);
                    float lc = luma709(c);
            {7}
                }}
            {8}
                c = clamp(c + debandDelta + vec3(sharpDelta * (1.0 - 0.85 * debandMask)), 0.0, 1.0);

                vec3 lin = safePow(c, 2.2);
                float y = luma709(lin);

                if (contrast > 0.001 && y > 1e-5) {{
                    float scene = {14};
                    float headroom = clamp(1.0 - 0.45 * scene, 0.65, 1.25);
                    float lift = 0.20 + 0.42 * headroom * smoothstep(0.28, 0.82, y);
                    float peak = max(lin.r, max(lin.g, lin.b));
                    float gain = 1.0 + contrast * (1.0 - peak) * lift;
                    lin *= gain;
                    y *= gain;
                }}
                if (brightness > 0.0) {{
                    float gain = 1.0 + 0.8 * brightness * (1.0 - max(lin.r, max(lin.g, lin.b)));
                    lin *= gain;
                    y *= gain;
                }}

                if (vibrance > 0.001) {{
                    float mxC = max(lin.r, max(lin.g, lin.b));
                    float mnC = min(lin.r, min(lin.g, lin.b));
                    float sat = mxC > 1e-4 ? (mxC - mnC) / mxC : 0.0;
                    float skin = smoothstep(0.0, 0.12, lin.r - lin.g)
                               * smoothstep(0.0, 0.08, lin.g - lin.b)
                               * (1.0 - smoothstep(0.45, 0.80, sat));
                    float shadowSafe = smoothstep(0.012, 0.085, y);
                    float boost = vibrance * 0.38 * shadowSafe * (1.0 - sat * 0.75) * (1.0 - 0.72 * skin);
            {9}
                    // Stop at the first channel that reaches black or white: clipping one would change hue and brightness.
                    float headV = (1.0 - mxC) / max(mxC - y, 0.0001);
                    float toeV = mnC / max(y - mnC, 0.0001);
                    boost = min(boost, max(0.0, min(headV, toeV)));
                    lin = clamp(mix(vec3(y), lin, 1.0 + boost), 0.0, 1.0);
                }}

                c = safePow(lin, 1.0 / 2.2);
                return vec4(c, color.a);
            }}
            """,
            tierName, detail, contrast, vibrance, deband,
            debandBlock, structureBlock, casBlock, structureContrastAdd, vibranceProBoost,
            meter ? BuildSceneMeter(meterGamma, meterLuma) + "\n" : "", meter ? "//!BIND AURASCENE\n" : "",
            split ? "if (uv.x >= 0.5) return color;" : "", brightness,
            meter ? "AURASCENE_tex(vec2(0.5)).r - 0.5" : "0.0");
    }

    /// <summary>Paints the measured level over the whole picture, for the self-test.</summary>
    internal static string BuildMeterProbe() => BuildSceneMeter("2.4", "0.2126, 0.7152, 0.0722") + """

        //!HOOK MAIN
        //!BIND HOOKED
        //!BIND AURASCENE
        //!DESC Aura SDR scene level
        vec4 hook() { return vec4(vec3(AURASCENE_tex(vec2(0.5)).r), 1.0); }
        """;

    // One pixel per frame, before scaling and output gamut conversion, on the same 16 x 8 grid as Android's
    // SdrSceneMeter.java: same statistic, response and timing. tools/sdr-meter-reference.json is the shared reference.
    // No GPU readback or work per output pixel. The buffer keeps its content from one frame to the next, which a saved
    // texture does not; it starts empty with every new shader file (new video or changed settings).
    internal static string BuildSceneMeter(string gamma, string luma) => $$"""
        //!PARAM PTS
        //!TYPE DYNAMIC float
        0.0

        //!BUFFER AURASTATE
        //!VAR float st_level
        //!VAR float st_target
        //!VAR float st_pts
        //!VAR float st_cut
        //!VAR float st_dark
        //!VAR float st_rows
        //!VAR float st_col0
        //!VAR float st_col1
        //!VAR float st_ready
        //!STORAGE

        //!HOOK MAIN
        //!BIND HOOKED
        //!BIND AURASTATE
        //!SAVE AURASCENE
        //!WIDTH 1
        //!HEIGHT 1
        //!COMPONENTS 1
        //!COMPUTE 1 1
        //!DESC Aura SDR scene meter
        #define AURA_BLACK 0.0008
        float auraY(int i, int j) {
            vec2 p = (vec2(float(i), float(j)) + 0.5) / vec2(16.0, 8.0);
            vec3 c = clamp(HOOKED_tex(p).rgb, 0.0, 1.0);
            return dot(pow(c, vec3({{gamma}})), vec3({{luma}}));
        }
        void hook() {
            float dt = PTS - st_pts;
            bool reset = st_ready < 0.5 || dt < 0.0 || dt > 1.0;
            dt = clamp(dt, 0.0, 0.1);
            // One sum per column class (edge, next to it, inside) for the inner rows and for the outer rows.
            vec3 sumIn = vec3(0.0), sumOut = vec3(0.0), hotIn = vec3(0.0), hotOut = vec3(0.0), top = vec3(0.0);
            float topRow = 0.0;
            for (int j = 0; j < 8; ++j) for (int i = 0; i < 16; ++i) {
                float v = auraY(i, j);
                vec3 col = (i == 0 || i == 15) ? vec3(1.0, 0.0, 0.0) : (i == 1 || i == 14) ? vec3(0.0, 1.0, 0.0) : vec3(0.0, 0.0, 1.0);
                vec3 level = col * min(v, 0.55), hot = col * smoothstep(0.45, 0.80, v);
                top = max(top, col * v);
                if (j == 0 || j == 7) { sumOut += level; hotOut += hot; topRow = max(topRow, v); }
                else { sumIn += level; hotIn += hot; }
            }
            bool lit = max(top.x, max(top.y, top.z)) >= AURA_BLACK;
            // Bars are black on both sides for a while. Any light there ends the exclusion at once.
            float grow = reset ? 1.0 : dt;
            float rows = topRow < AURA_BLACK ? min(1.0, st_rows + grow) : 0.0;
            float col0 = top.x < AURA_BLACK ? min(1.0, st_col0 + grow) : 0.0;
            float col1 = max(top.x, top.y) < AURA_BLACK ? min(1.0, st_col1 + grow) : 0.0;
            vec3 keep = vec3(1.0 - col0, 1.0 - col1, 1.0);
            float weight = (6.0 + 2.0 * (1.0 - rows)) * dot(vec3(2.0, 2.0, 12.0), keep);
            float sum = dot(sumIn + (1.0 - rows) * sumOut, keep);
            float bright = dot(hotIn + (1.0 - rows) * hotOut, keep);
            float target = clamp(0.5 + 1.5 * (sqrt(sum / weight) - 0.42426)
                + 0.35 * max(0.0, bright - 2.0) / weight, 0.0, 1.0);
            float dark = !lit ? (reset ? 0.0 : min(0.5, st_dark + dt)) : 0.0;
            float cut = max(0.0, st_cut - dt);
            if (!lit) target = reset || dark >= 0.5 ? 0.5 : st_level;
            bool snap = reset || (lit && cut <= 0.0 && abs(target - st_target) > 0.18);
            float level = snap ? target
                : st_level + (target - st_level) * (1.0 - exp(-dt / (target > st_level ? 0.15 : 0.5)));
            st_level = level;
            if (lit || reset) st_target = target;
            st_cut = snap && !reset ? 0.5 : cut;
            st_dark = dark;
            st_rows = rows; st_col0 = col0; st_col1 = col1;
            st_pts = PTS;
            st_ready = 1.0;
            imageStore(out_image, ivec2(0), vec4(level, 0.0, 0.0, 1.0));
        }
        """;
}
