package com.knikt.apltv;

import android.opengl.GLES20;
import android.opengl.GLES30;
import androidx.media3.common.VideoFrameProcessingException;
import androidx.media3.common.util.GlProgram;
import androidx.media3.common.util.GlUtil;
import androidx.media3.common.util.Size;
import androidx.media3.effect.BaseGlShaderProgram;

/** Compatibility path for GPUs without EXT_YUV_target. Media3 copies the external texture
 * to an RGB texture first. The decoder must still receive the original BT.2020 PQ or HLG tags,
 * and the texture then holds the encoded R'G'B' of that signal, never linear light. */
final class RgbToneMap extends BaseGlShaderProgram {
    private static final int GL_RGBA16F = 0x881A;
    private static final int GL_HALF_FLOAT = 0x140B;

    private final SdrFrameCheck check;
    private final SdrWindow signal;
    private final boolean highPrecisionFbo;
    private final boolean highTierGpu;
    private final SdrOutput graph;
    private ToneSettings lastTone;
    private HdrSignal lastSignal;
    private SceneMeter meter;
    private SdrSceneMeter sdrMeter;
    private boolean sdrMeterFailed;
    private int w, h;
    private int lastMode = -1;
    private int lastTier = -1;
    private float lastDither = -1f;

    private static final String VERTEX = """
        attribute vec4 aPosition;
        varying highp vec2 uv;
        void main() {
            gl_Position = aPosition;
            uv = 0.5 * (aPosition.xy + 1.0);
        }
        """;
    private static final String FRAGMENT = """
        precision highp float;
        uniform highp sampler2D uPicture;
        uniform highp sampler2D uScene;
        uniform int uBypass;
        uniform float uAdaptive;
        uniform float uWhite;
        uniform float uShadows;
        uniform float uMid;
        uniform float uGamma;
        uniform float uDitherSteps;
        #ifdef PERF_709
        const int uSplit = 0;
        const int uMode = 0;
        const int uIsSdrSource = 1;
        const int uTier = 1;
        #else
        uniform int uSplit;
        uniform int uMode;
        uniform int uIsSdrSource;
        uniform int uTier;
        // HDR only. uPeak is the level in cd/m^2 that becomes peak white.
        uniform int uHlg;
        uniform float uPeak;
        #endif
        uniform vec2 uTexel;
        uniform vec4 uSdrParams;
        uniform float uSdrBrightness;
        uniform int uCrossDetail;
        varying highp vec2 uv;

        vec3 safePow(vec3 x, float e) {
            return mix(vec3(0.0), pow(max(x, vec3(1e-6)), vec3(e)), step(vec3(1e-6), x));
        }

        // ADATASPACE_BT2020 uses full-range RGB and the SDR SMPTE 170M transfer.
        vec3 sdr2020(vec3 linear) {
            vec3 high = 1.099 * safePow(linear, 0.45) - 0.099;
            return mix(4.5 * linear, high, step(vec3(0.018), linear));
        }

        // IEC 61966-2-1 sRGB OETF for Display-P3 SDR output when backbuffer encoding is GL_LINEAR.
        vec3 srgbOetf(vec3 linear) {
            vec3 high = 1.055 * safePow(linear, 1.0 / 2.4) - 0.055;
            return mix(12.92 * linear, high, step(vec3(0.0031308), linear));
        }

        // Inverse ST 2084, returning display light in cd/m^2.
        vec3 pqToNits(vec3 code) {
            vec3 p = safePow(clamp(code, 0.0, 1.0), 32.0 / 2523.0);
            vec3 v = max(p - 3424.0 / 4096.0, 0.0) / (2413.0 / 128.0 - (2392.0 / 128.0) * p);
            return 10000.0 * safePow(v, 16384.0 / 2610.0);
        }

        #ifndef PERF_709
        // BT.2100 HLG: inverse OETF, then the OOTF of the 1,000 cd/m^2 reference display with its system gamma of 1.2.
        vec3 hlgToNits(vec3 code) {
            vec3 e = clamp(code, 0.0, 1.0);
            vec3 scene = mix(e * e / 3.0, (exp((e - 0.55991073) / 0.17883277) + 0.28466892) / 12.0, step(vec3(0.5), e));
            float ys = dot(scene, vec3(0.2627, 0.6780, 0.0593));
            return 1000.0 * scene * (ys > 1e-6 ? pow(ys, 0.2) : 0.0);
        }
        #endif

        float luma709(vec3 rgb) {
            return dot(rgb, vec3(0.2126, 0.7152, 0.0722));
        }

        // SdrSceneMeter packs its level into 16 bits.
        float sdrSceneLevel() {
            vec4 s = texture2D(uScene, vec2(0.25, 0.5));
            return (s.r * 65280.0 + s.g * 255.0) / 65535.0;
        }

        vec3 enhanceSdr(vec3 center) {
            // Source and enhanced halves share the exact same gamut, transfer and dither.
            bool original = uSplit == 1 && uv.x >= 0.5;
            vec4 params = original ? vec4(0.0) : uSdrParams;
            float brightness = original ? 0.0 : uSdrBrightness;
            float detail = params.x;
            float contrast = params.y;
            float vibrance = params.z;
            float deband = params.w;
            vec3 c = clamp(center, 0.0, 1.0);
            vec3 debandDelta = vec3(0.0);
            float debandMask = 0.0;

            // 1. 3-tier de-banding (computed cleanly from raw center so CAS never fights de-banding):
            //    - Tier 1 (Performance): trig-free, IGN-decorrelated jittered-diagonal 2-tap (cache-coherent, no mesh).
            //    - Tier 2 (High): trig-free IGN 4-tap pixel-space orthogonal cross (uniform, aspect-ratio invariant).
            //    - Tier 3 (Cinema Pro): dual-threshold mpv-style 4-tap with pixel-space rotation & independent IGN radius.
            if (deband > 0.001) {
                float h1 = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
                float h2 = fract(52.9829189 * fract(dot(gl_FragCoord.xy + vec2(17.0, 31.0), vec2(0.06711056, 0.00583715))));
                if (uTier == 1) {
                    float sgn = h1 < 0.5 ? 1.0 : -1.0;
                    float j = fract(h1 * 2.0);
                    vec2 dir = normalize(vec2(mix(0.55, 1.0, j), sgn * mix(1.0, 0.55, j)));
                    float rad = mix(2.5, 4.5, h2);
                    vec2 d1 = dir * rad * uTexel;
                    vec3 s0 = texture2D(uPicture, clamp(uv + d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s1 = texture2D(uPicture, clamp(uv - d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 avg = 0.5 * (s0 + s1);
                    float lDiff = abs(luma709(avg) - luma709(c));
                    vec3 diff = abs(avg - c);
                    float cDiff = max(lDiff, max(diff.r, max(diff.g, diff.b)));
                    float thresh = mix(0.010, 0.032, deband);
                    // Neighbors across a genuine edge can average to the center.
                    // Keep their span from being mistaken for a flat gradient.
                    float span = abs(luma709(s0 - s1));
                    float w = 1.0 - smoothstep(thresh * 0.4, thresh, max(cDiff, span * 0.5));
                    debandMask = w * deband * 0.85;
                    debandDelta = (avg - c) * debandMask;
                } else if (uTier == 2) {
                    float t = h1 * 2.0 - 1.0;
                    vec2 dir = normalize(vec2(t, 1.0 - abs(t)));
                    float rad = mix(4.0, 8.5, h2);
                    vec2 d1 = dir * rad * uTexel;
                    vec2 d2 = vec2(-dir.y, dir.x) * rad * uTexel;
                    vec3 s0 = texture2D(uPicture, clamp(uv + d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s1 = texture2D(uPicture, clamp(uv - d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s2 = texture2D(uPicture, clamp(uv + d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s3 = texture2D(uPicture, clamp(uv - d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 avg = 0.25 * (s0 + s1 + s2 + s3);
                    vec3 diff = abs(avg - c);
                    float maxDiff = max(diff.r, max(diff.g, diff.b));
                    float thresh = mix(0.012, 0.034, deband);
                    float w = 1.0 - smoothstep(thresh * 0.4, thresh, maxDiff);
                    debandMask = w * deband * 0.85;
                    debandDelta = (avg - c) * debandMask;
                } else {
                    float ang = h1 * 6.2831853;
                    float rad = mix(5.0, 12.0, h2);
                    vec2 dir = vec2(cos(ang), sin(ang));
                    vec2 d1 = dir * rad * uTexel;
                    vec2 d2 = vec2(-dir.y, dir.x) * rad * uTexel;
                    vec3 s0 = texture2D(uPicture, clamp(uv + d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s1 = texture2D(uPicture, clamp(uv - d1, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s2 = texture2D(uPicture, clamp(uv + d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 s3 = texture2D(uPicture, clamp(uv - d2, vec2(0.0), vec2(1.0))).rgb;
                    vec3 avg = 0.25 * (s0 + s1 + s2 + s3);
                    vec3 ad = abs(avg - c);
                    float avgDiff = max(ad.r, max(ad.g, ad.b));
                    vec3 md = max(max(abs(s0 - c), abs(s1 - c)), max(abs(s2 - c), abs(s3 - c)));
                    float maxNbr = max(md.r, max(md.g, md.b));
                    float avgThresh = mix(0.012, 0.032, deband);
                    float maxThresh = mix(0.028, 0.068, deband);
                    float wAvg = 1.0 - smoothstep(avgThresh * 0.4, avgThresh, avgDiff);
                    float wMax = 1.0 - smoothstep(maxThresh * 0.5, maxThresh, maxNbr);
                    #ifdef CINEMA_PLUS
                    // A low average can hide a real edge. Compare the two opposing
                    // pairs and favour the direction along a smooth gradient.
                    vec3 pairA = 0.5 * (s0 + s1);
                    vec3 pairB = 0.5 * (s2 + s3);
                    float slopeA = abs(luma709(s0 - s1));
                    float slopeB = abs(luma709(s2 - s3));
                    float axis = smoothstep(-0.035, 0.035, slopeA - slopeB);
                    avg = mix(avg, mix(pairA, pairB, axis), 0.7);
                    vec3 err = abs(avg - c);
                    wAvg *= 1.0 - smoothstep(avgThresh * 0.5, avgThresh, max(err.r, max(err.g, err.b)));
                    #endif
                    debandMask = wAvg * wMax * deband * 0.88;
                    debandDelta = (avg - c) * debandMask;
                }
            }

            // 2. 3-tier luminance-only edge-aware CAS (smooth non-exploding curve, noise coring, skin protection & adaptive anti-ringing):
            //    - Tier 1 (Performance): diagonal pair or projector cross when de-banding is off
            //    - Tier 2 (High): 5-tap cross luma CAS + compression-noise coring + skin protection + adaptive anti-ringing
            //    - Tier 3 (Cinema Pro): 9-tap 3x3 isotropic luma CAS + edge-coherence noise suppression + adaptive anti-ringing
            float sharpDelta = 0.0;
            #ifdef CINEMA_PLUS
            // Wider scale for structure and local contrast. Keep it independent of
            // Detail so that turning sharpening off also removes its fine component.
            float structure = 0.0;
            if (uTier == 3 && (detail > 0.001 || contrast > 0.001)) {
                vec2 dx = vec2(3.5 * uTexel.x, 0.0);
                vec2 dy = vec2(0.0, 3.5 * uTexel.y);
                float l = luma709(c);
                float a = luma709(texture2D(uPicture, clamp(uv + dx, 0.0, 1.0)).rgb);
                float b = luma709(texture2D(uPicture, clamp(uv - dx, 0.0, 1.0)).rgb);
                float d = luma709(texture2D(uPicture, clamp(uv + dy, 0.0, 1.0)).rgb);
                float e = luma709(texture2D(uPicture, clamp(uv - dy, 0.0, 1.0)).rgb);
                vec4 delta = vec4(a,b,d,e) - l;
                vec4 weight = vec4(1.0) - smoothstep(vec4(0.055), vec4(0.22), abs(delta));
                float band = -dot(delta, weight) * 0.25;
                float mid = smoothstep(0.045, 0.22, l) * (1.0 - smoothstep(0.78, 0.98, l));
                structure = clamp(band, -0.052, 0.052) * mid * smoothstep(0.008, 0.032, abs(band));
            }
            #endif
            if (detail > 0.001) {
                float strength = detail * (0.70 + 0.30 * detail);
                float lc = luma709(c);
                // When de-banding is off, use the spare pair of samples for
                // four full-pixel neighbors instead of the single diagonal.
                if (uTier == 1 && uCrossDetail == 0) {
                    vec2 halfStep = uTexel * 0.5;
                    float la = luma709(texture2D(uPicture, clamp(uv + halfStep, vec2(0.0), vec2(1.0))).rgb);
                    float lb = luma709(texture2D(uPicture, clamp(uv - halfStep, vec2(0.0), vec2(1.0))).rgb);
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
                } else if (uTier <= 2) {
                    float ln = luma709(texture2D(uPicture, clamp(uv + vec2(0.0, -uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float ls = luma709(texture2D(uPicture, clamp(uv + vec2(0.0,  uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float le = luma709(texture2D(uPicture, clamp(uv + vec2( uTexel.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float lw = luma709(texture2D(uPicture, clamp(uv + vec2(-uTexel.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float mn = min(lc, min(min(ln, ls), min(le, lw)));
                    float mx = max(lc, max(max(ln, ls), max(le, lw)));
                    float lavg = 0.25 * (ln + ls + le + lw);
                    float hp = lc - lavg;
                    float ahp = abs(hp);
                    float localSpan = mx - mn;
                    // The projector cross averages both axes. A fine vertical
                    // or horizontal texture can have half the diagonal residual.
                    float core = uTier == 1 ? smoothstep(0.006, 0.020, ahp)
                                            : smoothstep(0.007, 0.026, ahp);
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
                } else {
                    float ln  = luma709(texture2D(uPicture, clamp(uv + vec2(0.0, -uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float ls  = luma709(texture2D(uPicture, clamp(uv + vec2(0.0,  uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float le  = luma709(texture2D(uPicture, clamp(uv + vec2( uTexel.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float lw  = luma709(texture2D(uPicture, clamp(uv + vec2(-uTexel.x, 0.0), vec2(0.0), vec2(1.0))).rgb);
                    float lnw = luma709(texture2D(uPicture, clamp(uv + vec2(-uTexel.x, -uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float lne = luma709(texture2D(uPicture, clamp(uv + vec2( uTexel.x, -uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float lsw = luma709(texture2D(uPicture, clamp(uv + vec2(-uTexel.x,  uTexel.y), vec2(0.0), vec2(1.0))).rgb);
                    float lse = luma709(texture2D(uPicture, clamp(uv + vec2( uTexel.x,  uTexel.y), vec2(0.0), vec2(1.0))).rgb);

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
                    float gain = strength * 1.25 * amp * core * (1.0 - 0.55 * smoothSkin);
                    float margin = 0.024 * strength * (1.0 - smoothstep(0.16, 0.42, localSpan));
                    #ifdef CINEMA_PLUS
                    // Reject isolated compression speckles and reduce halos on strong silhouettes.
                    float edge = smoothstep(0.12, 0.38, localSpan);
                    gain *= mix(0.4, 1.12, coherence) * (1.0 - 0.62 * edge);
                    margin *= 0.45 * (1.0 - edge);
                    float coarse = strength * structure * 0.25 * (1.0 - smoothSkin);
                    float clampedY = clamp(lc + hp * gain + coarse, max(0.0, softMin - margin), min(1.0, softMax + margin));
                    #else
                    float clampedY = clamp(lc + hp * gain, max(0.0, softMin - margin), min(1.0, softMax + margin));
                    #endif
                    sharpDelta = clampedY - lc;
                }
            }
            #ifdef CINEMA_PLUS
            sharpDelta += contrast * structure * 0.38;
            #endif
            // Apply de-band offset and luminance-only sharpening (damped where de-banding smoothed flat gradients).
            c = clamp(c + debandDelta + vec3(sharpDelta * (1.0 - 0.85 * debandMask)), 0.0, 1.0);

            // Convert SDR gamma 2.2 to linear light for contrast expansion and skin-safe vibrance.
            vec3 lin = safePow(c, 2.2);
            float y = dot(lin, vec3(0.2126, 0.7152, 0.0722));

            // SDR already spans the projector's usable range. Lift only into
            // available headroom, without lowering diffuse white or midtones.
            if (contrast > 0.001 && y > 1e-5) {
                float scene = uAdaptive > 0.5 ? (sdrSceneLevel() - 0.5) : 0.0;
                float headroom = clamp(1.0 - 0.45 * scene, 0.65, 1.25);
                float lift = 0.20 + 0.42 * headroom * smoothstep(0.28, 0.82, y);
                float peak = max(lin.r, max(lin.g, lin.b));
                float gain = 1.0 + contrast * (1.0 - peak) * lift;
                lin *= gain;
                y *= gain;
            }

            // Optional projector lift in linear RGB. A common gain preserves hue.
            // Peak x maps to x + k*x*(1-x), with 0 <= k <= .8, so black and
            // white are fixed and the slope stays positive even at full strength.
            if (brightness > 0.0) {
                float gain = 1.0 + 0.8 * brightness * (1.0 - max(lin.r, max(lin.g, lin.b)));
                lin *= gain;
                y *= gain;
            }
            // 4. Perceptual shadow-safe skin-tone-protected vibrance.
            if (vibrance > 0.001) {
                float mxC = max(lin.r, max(lin.g, lin.b));
                float mnC = min(lin.r, min(lin.g, lin.b));
                float sat = mxC > 1e-4 ? (mxC - mnC) / mxC : 0.0;
                // Protect warm skin tones (R > G > B, moderate chroma) so faces stay natural.
                float skin = smoothstep(0.0, 0.12, lin.r - lin.g)
                           * smoothstep(0.0, 0.08, lin.g - lin.b)
                           * (1.0 - smoothstep(0.45, 0.80, sat));
                // Avoid amplifying color compression noise in very dark shadows.
                float shadowSafe = smoothstep(0.012, 0.085, y);
                float boost = vibrance * 0.38 * shadowSafe * (1.0 - sat * 0.75) * (1.0 - 0.72 * skin);
                #ifdef CINEMA_PLUS
                if (uTier == 3) {
                    // Emphasize muted midtones. Limit gain before gamut clipping so
                    // saturated colours keep their hue and warm skin stays natural.
                    boost *= 1.0 + 0.45 * (1.0 - skin) * (1.0 - smoothstep(0.35, 0.85, sat));
                }
                #endif
                // Clipping the dominant channel during vibrance loses luminance.
                float head = (1.0 - mxC) / max(mxC - y, 0.0001);
                float toe = mnC / max(y - mnC, 0.0001);
                boost = min(boost, max(0.0, min(head, toe)));
                lin = clamp(mix(vec3(y), lin, 1.0 + boost), 0.0, 1.0);
            }

            // Convert linear BT.709 primaries to the active output gamut (Display-P3 or BT.2020)
            // so SDR colors and skin tones are never oversaturated on wide-gamut surfaces.
            vec3 outLin = (uMode == 4 || uMode == 5)
                ? mat3( 0.822462,  0.033194,  0.017083,
                        0.177538,  0.966806,  0.072397,
                        0.000000,  0.000000,  0.910520) * lin
                : (uMode == 1 || uMode == 2 || uMode == 3)
                    ? mat3( 0.627404,  0.069097,  0.016391,
                            0.329283,  0.919540,  0.088013,
                            0.043313,  0.011362,  0.895595) * lin
                    : lin;
            outLin = clamp(outLin, 0.0, 1.0);

            vec3 outColor;
            if (uMode == 1) {
                outColor = sdr2020(outLin);
            } else if (uMode == 3 || uMode == 5) {
                outColor = outLin;
            } else if (uMode == 4) {
                outColor = srgbOetf(outLin);
            } else {
                outColor = safePow(outLin, 1.0 / 2.2);
            }
            if (uDitherSteps > 0.5) {
                float n2 = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
                vec3 dithered = clamp(outColor + (n2 - 0.5) / uDitherSteps, 0.0, 1.0);
                outColor = mix(outColor, dithered, step(vec3(1.0 / 4096.0), outColor));
            }
            return outColor;
        }

        void main() {
            vec3 raw = texture2D(uPicture, uv).rgb;
            if (uIsSdrSource == 1) {
                // Without any effect the picture leaves exactly as it came in: no transfer round trip, no dither.
                gl_FragColor = vec4(uBypass == 1 ? raw : enhanceSdr(raw), 1.0);
                return;
            }
            #ifndef PERF_709
            vec3 wide = uHlg == 1 ? hlgToNits(raw) : pqToNits(raw);
            float y = dot(wide, vec3(0.2627, 0.6780, 0.0593));
            // Convert BT.2020 primaries to BT.709 or Display-P3 (D65) in linear light. GLSL uses column order.
            vec3 rgb = uMode == 0
                ? mat3( 1.660491, -0.124550, -0.018151,
                       -0.587641,  1.132900, -0.100579,
                       -0.072850, -0.008350,  1.118730) * wide
                : (uMode == 4 || uMode == 5)
                    ? mat3( 1.343578, -0.065297,  0.002822,
                           -0.282180,  1.075787, -0.019598,
                           -0.061398, -0.010490,  1.016776) * wide
                    : wide;
            // Set diffuse white at 203 nits and map the peak exactly to peak white: 10,000 nits for PQ unless the film's
            // own level is used, 1,000 for HLG, where 75% signal is the same 203 nits.
            float scene = texture2D(uScene, vec2(0.5)).r - 0.5;
            float knee = 203.0 * (1.0 - uWhite) / (uWhite - 203.0 / uPeak);
            knee *= 1.0 + 0.46 * uAdaptive * scene;
            float scale = (1.0 + knee / uPeak) / (y + knee);
            float gray = clamp(y * scale, 0.0, 1.0);
            // All trims act on luminance before gamut compression and the output transfer.
            // Soft toe with a finite slope at black and little spill above dark gray.
            float toe = 1.0 + 36.0 * gray;
            float lift = 1.0 + uShadows * (1.0 - gray) / (toe * toe);
            gray *= lift;
            scale *= lift;
            // Smooth bell with zero slope at both endpoints. Leaves near-black detail intact.
            float mid = 1.0 + uMid * gray * (1.0 - gray) * (1.0 - gray);
            gray *= mid;
            scale *= mid;
            // A relative gamma trim, preserving the actual P3/sRGB or 709 output encoding.
            // The positive floor bounds near-black gain. Neutral skips the power function.
            float trim = uGamma == 1.0 ? 1.0 : pow(max(0.00001, gray), uGamma - 1.0);
            scale *= trim;
            gray = clamp(gray * trim, 0.0, 1.0);
            vec3 delta = (rgb - y) * scale;
            // Compress out-of-gamut colors toward equal-luminance gray without hard channel clipping.
            float hi = max(0.00001, max(delta.r, max(delta.g, delta.b)));
            float lo = max(0.00001, -min(delta.r, min(delta.g, delta.b)));
            // Preserve hue and luminance. Roll off the last 15% of available chroma smoothly.
            float utilization = max(hi / max(1e-6, 1.0 - gray), lo / max(1e-6, gray));
            float over = max(0.0, utilization - 0.85);
            float saturation = 1.0 - over * over / ((over + 0.15) * max(0.85, utilization));
            vec3 mapped = clamp(gray + delta * saturation, 0.0, 1.0);
            vec3 outColor;
            if (uMode == 1) {
                outColor = sdr2020(mapped);
            } else if (uMode == 3 || uMode == 5) {
                outColor = mapped;
            } else if (uMode == 4) {
                outColor = srgbOetf(mapped);
            } else {
                outColor = safePow(mapped, 1.0 / 2.2);
            }
            if (uDitherSteps > 0.5) {
                float n = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
                vec3 dithered = clamp(outColor + (n - 0.5) / uDitherSteps, 0.0, 1.0);
                outColor = mix(outColor, dithered, step(vec3(1.0 / 4096.0), outColor));
            }
            gl_FragColor = vec4(outColor, 1.0);
            #endif
        }
        """;

    private final GlProgram standard;
    private GlProgram performance, cinema;
    private boolean performanceFailed, cinemaFailed;

    static boolean useCinemaPlus(boolean capable, int tier, int width, int height) {
        return capable && tier == ToneSettings.QUALITY_PRO && width > 0 && height > 0
                && !SdrOutput.isUhdInput(width, height);
    }

    private static GlProgram createProgram(String defines) throws GlUtil.GlException {
        GlProgram result = new GlProgram(VERTEX, defines + FRAGMENT);
        result.setBufferAttribute("aPosition", GlUtil.getNormalizedCoordinateBounds(), 4);
        return result;
    }

    // Cache on this GL context. A driver rejecting an optional program must not break playback.
    private GlProgram selectProgram(int tier, int mode) {
        boolean lean = tier == ToneSettings.QUALITY_PERF && mode == SdrWindow.MODE_BT709_G22;
        try {
            if (lean && !performanceFailed) {
                if (performance == null) performance = createProgram("#define PERF_709 1\n");
                return performance;
            }
            if (!cinemaFailed && useCinemaPlus(highTierGpu, tier, w, h)) {
                if (cinema == null) cinema = createProgram("#define CINEMA_PLUS 1\n");
                return cinema;
            }
        } catch (GlUtil.GlException | RuntimeException fail) {
            if (lean) performanceFailed = true;
            else cinemaFailed = true;
            VodTrace.log("SDR", "optional_shader_failed tier=" + tier + " " + fail.getClass().getSimpleName());
        }
        return standard;
    }
    private boolean drew;

    private static boolean canRenderFloatFbo() {
        try {
            if (GlUtil.getContextMajorVersion() < 3) return false;
        } catch (Throwable ignored) {
            return false;
        }
        String ver = GLES20.glGetString(GLES20.GL_VERSION);
        String exts = GLES20.glGetString(GLES20.GL_EXTENSIONS);
        boolean advertised = (ver != null && ver.contains("OpenGL ES 3.2"))
                || (exts != null && (exts.contains("GL_EXT_color_buffer_float") || exts.contains("GL_EXT_color_buffer_half_float")));
        int[] prevFbo = new int[1];
        int[] prevTex = new int[1];
        GLES20.glGetIntegerv(GLES30.GL_FRAMEBUFFER_BINDING, prevFbo, 0);
        GLES20.glGetIntegerv(GLES20.GL_TEXTURE_BINDING_2D, prevTex, 0);
        int[] tex = new int[1];
        int[] fbo = new int[1];
        boolean complete = false;
        try {
            while (GLES20.glGetError() != GLES20.GL_NO_ERROR) {}
            GLES20.glGenTextures(1, tex, 0);
            GLES20.glBindTexture(GLES20.GL_TEXTURE_2D, tex[0]);
            GLES20.glTexImage2D(GLES20.GL_TEXTURE_2D, 0, GL_RGBA16F, 4, 4, 0,
                    GLES20.GL_RGBA, GL_HALF_FLOAT, null);
            GLES20.glGenFramebuffers(1, fbo, 0);
            GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, fbo[0]);
            GLES20.glFramebufferTexture2D(GLES20.GL_FRAMEBUFFER, GLES20.GL_COLOR_ATTACHMENT0,
                    GLES20.GL_TEXTURE_2D, tex[0], 0);
            int status = GLES20.glCheckFramebufferStatus(GLES20.GL_FRAMEBUFFER);
            int err = GLES20.glGetError();
            complete = (status == GLES20.GL_FRAMEBUFFER_COMPLETE && err == GLES20.GL_NO_ERROR);
            VodTrace.log("SDR", "fbo_16f_probe advertised=" + advertised + " status=0x"
                    + Integer.toHexString(status) + " gl=" + err + " ok=" + complete);
        } catch (Throwable t) {
            VodTrace.log("SDR", "fbo_16f_probe_err " + t.getClass().getSimpleName());
        } finally {
            GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, prevFbo[0]);
            GLES20.glBindTexture(GLES20.GL_TEXTURE_2D, prevTex[0]);
            if (fbo[0] != 0) GLES20.glDeleteFramebuffers(1, fbo, 0);
            if (tex[0] != 0) GLES20.glDeleteTextures(1, tex, 0);
            while (GLES20.glGetError() != GLES20.GL_NO_ERROR) {}
        }
        return complete;
    }

    private static boolean selectPrecision(SdrWindow signal, SdrFrameCheck check) {
        boolean hp = signal.requestWide && canRenderFloatFbo();
        signal.fboPrecisionBits = hp ? 16 : 8;
        check.setHighPrecision(hp);
        return hp;
    }

    /** High-tier GPUs (NVIDIA Tegra/Shield, Adreno 6xx+, Mali-G7x+/Immortalis) run full 9-tap CAS + deband.
     *  TV SoCs (Mali-G52/G57/G31, PowerVR/IMG, older Adreno — Hisense, TCL, Fire TV, Google TV, Onn) use lean 5-tap. */
    static boolean isHighTierGpu(String renderer) {
        if (renderer == null || renderer.isEmpty()) return false;
        String r = renderer.toUpperCase(java.util.Locale.ROOT);
        if (r.contains("NVIDIA") || r.contains("TEGRA")) return true;
        if (r.contains("IMMORTALIS")) return true;
        if (r.contains("ADRENO")) {
            java.util.regex.Matcher m = java.util.regex.Pattern.compile("ADRENO[^0-9]*([0-9]{3,4})").matcher(r);
            if (m.find()) {
                try { return Integer.parseInt(m.group(1)) >= 600; } catch (NumberFormatException ignored) {}
            }
            return false;
        }
        if (r.contains("MALI-G")) {
            java.util.regex.Matcher m = java.util.regex.Pattern.compile("MALI-G([0-9]+)").matcher(r);
            if (m.find()) {
                try {
                    int num = Integer.parseInt(m.group(1));
                    // Mali-G71..G79 (two-digit >= 70) and Mali-G710/G715/G720/G610+ (three-digit >= 610)
                    return (num >= 70 && num < 100) || num >= 610;
                } catch (NumberFormatException ignored) {}
            }
            return false;
        }
        return false;
    }

    RgbToneMap(SdrFrameCheck check, SdrWindow signal, SdrOutput graph) throws VideoFrameProcessingException {
        super(selectPrecision(signal, check), 1);
        this.check = check;
        this.signal = signal;
        this.graph = graph;
        this.highPrecisionFbo = signal.fboPrecisionBits >= 16;
        String gpu = GLES20.glGetString(GLES20.GL_RENDERER);
        this.highTierGpu = isHighTierGpu(gpu);
        try {
            standard = createProgram("");
            // Allocate the tiny history buffers once so a live Fixed -> Adaptive switch never recompiles.
            meter = new SceneMeter();
            try { meter.init(VERTEX); }
            catch (GlUtil.GlException fail) { disableMeter(); }
            VodTrace.log("SDR", "rgb_shader_ready gpu=" + gpu
                    + " hpFbo=" + highPrecisionFbo + " highTierGpu=" + highTierGpu);
        } catch (GlUtil.GlException e) {
            throw new VideoFrameProcessingException(e);
        }
    }

    private void disableMeter() {
        VodTrace.log("SDR", "scene_meter_failed using fixed curve");
        try { meter.release(); } catch (GlUtil.GlException ignored) {}
        meter = null;
    }

    // Created with the first SDR frame that needs it, so HDR playback never allocates it.
    private int updateSdrMeter(int texture, long timeUs, SdrPlan.Domain domain) {
        try {
            if (sdrMeter == null) {
                sdrMeter = new SdrSceneMeter();
                sdrMeter.init(VERTEX);
            }
            return sdrMeter.update(texture, timeUs, w, h, domain);
        } catch (GlUtil.GlException fail) {
            VodTrace.log("SDR", "sdr_scene_meter_failed using fixed curve");
            sdrMeterFailed = true;
            try { sdrMeter.release(); } catch (GlUtil.GlException ignored) {}
            sdrMeter = null;
            return -1;
        }
    }

    private SdrPlan plan(ToneSettings tone, int paused, SdrPlan.Domain domain) {
        return SdrPlan.decide(tone, highTierGpu, w, h, graph.inputFps, graph.debandGuard.autoTierCap(), paused,
                domain.gamma, !sdrMeterFailed);
    }

    @Override public Size configure(int width, int height) {
        w = signal.inputW = width;
        h = signal.inputH = height;
        VodTrace.log("SDR", "shader_input=" + width + "x" + height + " hpFbo=" + highPrecisionFbo);
        return new Size(width, height);
    }

    @Override public void drawFrame(int texture, long timeUs) throws VideoFrameProcessingException {
        try {
            ToneSettings tone = graph.controls;
            if (graph.timing != null) graph.timing.frame(timeUs);
            if (lastTone != tone) {
                if (meter != null && tone.adaptive && (lastTone == null || !lastTone.adaptive)) meter.reset();
                if (sdrMeter != null && lastTone != null && lastTone.sdrFixed != tone.sdrFixed) sdrMeter.reset();
                VodTrace.log("SDR", "tone_applied ptsUs=" + timeUs + " " + tone);
                lastTone = tone;
            }
            int curMode = signal.currentMode();
            boolean linear = SdrWindow.isLinearMode(curMode);
            float ditherSteps = curMode == SdrWindow.MODE_BT709_G22 ? 255f
                    : signal.outputDitherSteps(curMode, highPrecisionFbo);
            if (curMode != lastMode || Float.compare(ditherSteps, lastDither) != 0) {
                lastMode = curMode;
                lastDither = ditherSteps;
                check.setLinearMode(linear);
                VodTrace.log("SDR", "shader_gamut=" + SdrWindow.modeName(curMode)
                        + " reason=" + signal.reason
                        + " hpFbo=" + highPrecisionFbo
                        + " backEnc=" + signal.backBufferEncoding
                        + " winBits=" + signal.redBits + "/" + signal.greenBits + "/" + signal.blueBits
                        + " cfgR=" + signal.cfgRedBits
                        + " float=" + signal.isFloatSurface()
                        + " ditherSteps=" + (int) ditherSteps);
            }
            HdrSignal source = graph.signals.at(timeUs);
            if (source == null) source = HdrSignal.sdr(SdrPlan.Domain.BT709);
            if (source != lastSignal) {
                // The picture before says nothing about the brightness of this one.
                if (lastSignal != null && meter != null) meter.reset();
                if (lastSignal != null && sdrMeter != null) sdrMeter.reset();
                lastSignal = source;
                VodTrace.log("SDR", "signal=" + source + " ptsUs=" + timeUs);
            }
            boolean isSdr = source.kind == HdrSignal.Kind.SDR, hlg = source.kind == HdrSignal.Kind.HLG;
            int paused = graph.debandGuard.pausedMask();
            SdrPlan plan = isSdr ? plan(tone, paused, source.domain) : null;
            boolean wantMeter = isSdr ? plan.meter
                    : meter != null && tone.adaptive && (paused & SdrOutput.DebandGuard.HDR_METER) == 0;
            int scene = texture;
            if (wantMeter && isSdr) {
                scene = updateSdrMeter(texture, timeUs, source.domain);
                if (scene < 0) {
                    scene = texture;
                    plan = plan(tone, paused, source.domain);
                    wantMeter = false;
                }
            } else if (wantMeter) {
                try { scene = meter.update(texture, timeUs, w, h, hlg); }
                catch (GlUtil.GlException fail) { disableMeter(); wantMeter = false; }
            }
            graph.plan = plan;
            int tier = isSdr ? plan.tier : 0;
            if (isSdr && tier != lastTier) {
                lastTier = tier;
                graph.activeTier = tier;
                VodTrace.log("SDR", "sdr_cinema_tier=" + ToneSettings.qualityName(tier)
                        + " requested=" + ToneSettings.qualityName(tone.sdrQuality)
                        + " cap=" + ToneSettings.qualityName(graph.debandGuard.autoTierCap())
                        + " res=" + w + "x" + h + " fps=" + graph.inputFps);
            }
            boolean split = isSdr && graph.splitPreview;
            GlProgram program = split && tier == ToneSettings.QUALITY_PERF ? standard : selectProgram(tier, curMode);
            program.use();
            program.setSamplerTexIdUniform("uScene", scene, 1);
            program.setFloatUniform("uAdaptive", wantMeter ? 1f : 0f);
            // A wide gamut still needs its conversion, and the split preview its two halves.
            program.setIntUniform("uBypass", isSdr && plan.bypass && !split && curMode == SdrWindow.MODE_BT709_G22 ? 1 : 0);
            program.setFloatUniform("uDitherSteps", ditherSteps);
            program.setFloatUniform("uSdrBrightness", isSdr ? tone.sdrBrightness * 0.01f : 0f);
            // A performance suspension must never trigger a more expensive filter.
            program.setIntUniform("uCrossDetail", isSdr && tone.sdrBrightness > 0
                    && tone.sdrDeband == 0 && paused == 0 ? 1 : 0);
            // HDR and dynamic mode uniforms are optimized out of the BT.709-only shader.
            if (program != performance) {
                program.setIntUniform("uSplit", split ? 1 : 0);
                program.setIntUniform("uHlg", hlg ? 1 : 0);
                program.setFloatUniform("uPeak", isSdr ? HdrMetadata.FULL_RANGE : source.peak);
                program.setFloatUniform("uWhite", tone.white * 0.01f);
                program.setFloatUniform("uShadows", tone.shadows * 0.85f);
                program.setFloatUniform("uMid", tone.mid * 0.4f);
                program.setFloatUniform("uGamma", tone.gamma / 22f);
                program.setIntUniform("uMode", curMode);
                program.setIntUniform("uIsSdrSource", isSdr ? 1 : 0);
                program.setIntUniform("uTier", tier);
            }
            program.setFloatsUniform("uTexel", new float[] { w > 0 ? 1f / w : 0f, h > 0 ? 1f / h : 0f });
            program.setFloatsUniform("uSdrParams", new float[] {
                (paused & SdrOutput.DebandGuard.DETAIL) == 0 ? tone.sdrDetail * 0.01f : 0f,
                isSdr && plan.contrast ? tone.sdrContrast * 0.01f : 0f,
                (paused & SdrOutput.DebandGuard.VIBRANCE) == 0 ? tone.sdrVibrance * 0.01f : 0f,
                (paused & SdrOutput.DebandGuard.DEBAND) == 0 ? tone.sdrDeband * 0.01f : 0f
            });
            program.setSamplerTexIdUniform("uPicture", texture, 0);
            program.bindAttributesAndUniforms();
            GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4);
            GlUtil.checkGlError();
            check.sampleShader(w, h);
            if (!drew) {
                drew = true;
                VodTrace.log("SDR", "rgb_first_draw ptsUs=" + timeUs + " meter=" + (meter != null && tone.adaptive)
                        + " wide=" + (curMode != SdrWindow.MODE_BT709_G22)
                        + " mode=" + SdrWindow.modeName(curMode)
                        + " hpFbo=" + highPrecisionFbo);
            }
        } catch (GlUtil.GlException e) {
            throw VideoFrameProcessingException.from(e, timeUs);
        }
    }

    @Override public void release() throws VideoFrameProcessingException {
        try {
            try {
                try { if (meter != null) meter.release(); }
                finally { if (sdrMeter != null) sdrMeter.release(); }
            } finally {
                try { if (cinema != null) cinema.delete(); }
                finally {
                    try { if (performance != null) performance.delete(); }
                    finally { standard.delete(); }
                }
            }
        } catch (GlUtil.GlException e) {
            throw new VideoFrameProcessingException(e);
        } finally {
            super.release();
        }
    }
}
