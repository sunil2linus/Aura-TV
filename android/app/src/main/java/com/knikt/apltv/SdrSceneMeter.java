package com.knikt.apltv;

import android.opengl.GLES20;
import androidx.media3.common.util.GlProgram;
import androidx.media3.common.util.GlUtil;

/** Scene level of an SDR picture, measured in linear light. 18% gray reads 0.5, which leaves the contrast curve
 *  neutral. GPU only: 128 samples and two 2x1 state textures, no readback. SceneMeter stays the HDR one.
 *  The same statistic and timing run on Windows (WindowsSdrShader.BuildSceneMeter); tools/sdr-meter-reference.json
 *  holds the values both must give. */
final class SdrSceneMeter {
    // State, 8 bytes: texel 0 = level (16 bit), last target, time since a cut; texel 1 = time without light,
    // and for how long the outer rows, the edge columns and the columns next to them have been black.
    static final String FRAGMENT = """
        precision highp float;
        uniform highp sampler2D uFrame;
        uniform highp sampler2D uState;
        uniform vec3 uLuma;
        uniform float uDecode;
        uniform float uStep;
        uniform float uReset;
        uniform float uRise;
        uniform float uFall;
        const float BLACK = 0.0008;
        void main() {
            vec3 sumIn = vec3(0.0), sumOut = vec3(0.0), hotIn = vec3(0.0), hotOut = vec3(0.0), top = vec3(0.0);
            float topRow = 0.0;
            for (int j = 0; j < 8; ++j) {
                for (int i = 0; i < 16; ++i) {
                    vec2 p = (vec2(float(i), float(j)) + 0.5) / vec2(16.0, 8.0);
                    vec3 c = clamp(texture2D(uFrame, p).rgb, 0.0, 1.0);
                    float v = dot(pow(max(c, vec3(1e-5)), vec3(uDecode)), uLuma);
                    vec3 col = (i == 0 || i == 15) ? vec3(1.0, 0.0, 0.0)
                             : (i == 1 || i == 14) ? vec3(0.0, 1.0, 0.0) : vec3(0.0, 0.0, 1.0);
                    vec3 level = col * min(v, 0.55);
                    vec3 hot = col * smoothstep(0.45, 0.80, v);
                    top = max(top, col * v);
                    if (j == 0 || j == 7) { sumOut += level; hotOut += hot; topRow = max(topRow, v); }
                    else { sumIn += level; hotIn += hot; }
                }
            }
            vec4 a = texture2D(uState, vec2(0.25, 0.5));
            vec4 b = texture2D(uState, vec2(0.75, 0.5));
            float prev = (a.r * 65280.0 + a.g * 255.0) / 65535.0;
            bool reset = uReset > 0.5;
            bool lit = max(top.x, max(top.y, top.z)) >= BLACK;
            // Bars are black on both sides for a while. Any light there ends the exclusion at once.
            float grow = reset ? 1.0 : uStep;
            float rows = topRow < BLACK ? min(1.0, b.g + grow) : 0.0;
            float col0 = top.x < BLACK ? min(1.0, b.b + grow) : 0.0;
            float col1 = max(top.x, top.y) < BLACK ? min(1.0, b.a + grow) : 0.0;
            vec3 keep = vec3(1.0 - col0, 1.0 - col1, 1.0);
            float weight = (6.0 + 2.0 * (1.0 - rows)) * dot(vec3(2.0, 2.0, 12.0), keep);
            float sum = dot(sumIn + (1.0 - rows) * sumOut, keep);
            float bright = dot(hotIn + (1.0 - rows) * hotOut, keep);
            float target = clamp(0.5 + 1.5 * (sqrt(sum / weight) - 0.42426)
                + 0.35 * max(0.0, bright - 2.0) / weight, 0.0, 1.0);
            // Nothing to measure: keep the level for half a second, then ease back to neutral.
            float dark = lit || reset ? 0.0 : min(1.0, b.r + 2.0 * uStep);
            if (!lit) target = reset || dark >= 1.0 ? 0.5 : prev;
            float wait = max(0.0, a.a - 2.0 * uStep);
            bool cut = lit && wait <= 0.0 && abs(target - a.b) > 0.18;
            float level = reset || cut ? target : mix(prev, target, target > prev ? uRise : uFall);
            if (gl_FragCoord.x < 1.0) {
                float n = floor(level * 65535.0 + 0.5);
                float hi = floor(n / 256.0);
                gl_FragColor = vec4(hi / 255.0, (n - hi * 256.0) / 255.0, lit || reset ? target : a.b,
                    cut && !reset ? 1.0 : reset ? 0.0 : wait);
            } else {
                gl_FragColor = vec4(dark, rows, col0, col1);
            }
        }
        """;
    /** Seconds to back off a lift when the scene gets brighter, and to add lift when it gets darker. */
    static final double RISE = 0.15, FALL = 0.5;
    private final int[] tex = new int[2], fb = new int[2], saved = new int[1];
    private GlProgram program;
    private long last = Long.MIN_VALUE;
    private int current;

    void init(String vertex) throws GlUtil.GlException {
        program = new GlProgram(vertex, FRAGMENT);
        program.setBufferAttribute("aPosition", GlUtil.getNormalizedCoordinateBounds(), 4);
        GLES20.glGetIntegerv(GLES20.GL_FRAMEBUFFER_BINDING, saved, 0);
        try {
            GLES20.glGenFramebuffers(2, fb, 0);
            for (int i = 0; i < 2; i++) {
                tex[i] = GlUtil.createTexture(2, 1, false);
                GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, fb[i]);
                GLES20.glFramebufferTexture2D(GLES20.GL_FRAMEBUFFER, GLES20.GL_COLOR_ATTACHMENT0,
                        GLES20.GL_TEXTURE_2D, tex[i], 0);
            }
            GlUtil.checkGlError();
        } finally {
            GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, saved[0]);
        }
    }

    void reset() { last = Long.MIN_VALUE; }

    /** A seek, a new file or a stream break: what came before says nothing about this frame. */
    static boolean restarts(long last, long pts) { return last == Long.MIN_VALUE || pts < last || pts - last > 1000000L; }
    /** Media time since the last frame in seconds. One late frame must not move the picture by a jump. */
    static double step(long last, long pts) { return Math.min(0.1, Math.max(0, pts - last) / 1000000.0); }
    static float blend(double step, double tau) { return (float) (1 - Math.exp(-step / tau)); }

    int update(int frame, long pts, int w, int h, SdrPlan.Domain domain) throws GlUtil.GlException {
        boolean reset = restarts(last, pts);
        // Paused, or the same frame drawn again with another setting.
        if (!reset && pts == last) return tex[current];
        double step = reset ? 0 : step(last, pts);
        GLES20.glGetIntegerv(GLES20.GL_FRAMEBUFFER_BINDING, saved, 0);
        try {
            GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, fb[1 - current]);
            GLES20.glViewport(0, 0, 2, 1);
            program.use();
            program.setSamplerTexIdUniform("uFrame", frame, 0);
            program.setSamplerTexIdUniform("uState", tex[current], 1);
            program.setFloatsUniform("uLuma", new float[] { domain.r, domain.g, domain.b });
            program.setFloatUniform("uDecode", domain.gamma);
            program.setFloatUniform("uStep", (float) step);
            program.setFloatUniform("uReset", reset ? 1f : 0f);
            program.setFloatUniform("uRise", blend(step, RISE));
            program.setFloatUniform("uFall", blend(step, FALL));
            program.bindAttributesAndUniforms();
            GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4);
            GlUtil.checkGlError();
            current = 1 - current;
            last = pts;
            return tex[current];
        } finally {
            GLES20.glBindFramebuffer(GLES20.GL_FRAMEBUFFER, saved[0]);
            GLES20.glViewport(0, 0, w, h);
        }
    }

    void release() throws GlUtil.GlException {
        GLES20.glDeleteFramebuffers(2, fb, 0);
        GLES20.glDeleteTextures(2, tex, 0);
        if (program != null) program.delete();
    }
}
