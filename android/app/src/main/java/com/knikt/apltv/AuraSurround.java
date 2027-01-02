package com.knikt.apltv;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;

/* Aura Surround: decoded 5.1 or 7.1 as it sounds from speakers around the listener, for headphones. Every channel goes
   through what each ear hears from that direction (audio/surround, made by tools/make-surround-kernels.py). No room, no
   objects, nothing to download. Plain Java without Android: tools/AuraSurroundChecks.java measures it on a PC, and
   windows/WindowsSurround.cs builds the same sound from the same file. */
final class AuraSurround {
    private AuraSurround() {}

    /* ---------- who makes the sound (the same table as WindowsSurround.Decide; tools/surround-policy.tsv tests both) ---------- */

    static final class Facts {
        boolean on;                 // the setting: Off or Automatic
        String mode = "auto";       // the Audio Output setting
        boolean dry;                // the viewer compares with the ordinary sound (Aura Atmos turned off on an Atmos track)
        String route = "unknown";   // headphones, hdmi, speaker, unknown
        boolean objects;            // the object renderer takes this track
        String spatial = "off";     // off, on, unknown: a system effect that would work on our two channels as well
        boolean allowed;            // the viewer said this output may be used although the system does not answer
        boolean live;
        String failed = "";         // why it stopped for this video
        int source;                 // channels in the file, 0 while not known
        int decoded;                // channels from the decoder, 0 while not known
        boolean knownLayout = true;
        int rate;                   // 0 while not known
        boolean capable = true, capableWithSdr = true, sdr;
    }

    static final class Decision {
        final String processor;     // surround, objects, system, ordinary
        final String reason;        // "" when surround runs
        Decision(String processor, String reason) { this.processor = processor; this.reason = reason; }
    }

    static Decision decide(Facts f) {
        if (f.dry) return ordinary("dry_comparison");
        if (f.objects) return new Decision("objects", "objects");
        if (!"auto".equals(f.mode)) return ordinary("explicit_output");
        if (!"headphones".equals(f.route)) return ordinary("unknown".equals(f.route) ? "unknown_output" : "not_headphones");
        if ("on".equals(f.spatial)) return new Decision("system", "system_spatial");
        if (!f.on) return ordinary("off");
        if ("unknown".equals(f.spatial) && !f.allowed) return ordinary("spatial_unknown");
        if (f.live) return ordinary("live");
        if (!f.failed.isEmpty()) return ordinary(f.failed);
        if (!f.capable) return ordinary("device");
        if (f.sdr && !f.capableWithSdr) return ordinary("device_sdr");
        int channels = f.decoded > 0 ? f.decoded : f.source;
        if (channels == 0) return ordinary("waiting");
        if (channels <= 2) return ordinary(f.source > 2 ? "decoder_stereo" : "stereo");
        if ((channels != 6 && channels != 8) || !f.knownLayout) return ordinary("layout");
        if (f.rate != 0 && !supportsRate(f.rate)) return ordinary("sample_rate");
        return new Decision("surround", "");
    }
    private static Decision ordinary(String reason) { return new Decision("ordinary", reason); }

    static boolean supportsRate(int hz) { return hz == 44100 || hz == 48000 || hz == 88200 || hz == 96000; }

    /* ---------- settings: "auto,wide,direct,4" = on, fronts, center, bass ---------- */

    static final class Settings {
        static final Settings OFF = new Settings(false, false, false, 0);
        final boolean on, wide, directCenter;
        final int bassDb;
        Settings(boolean on, boolean wide, boolean directCenter, int bassDb) {
            this.on = on;
            this.wide = wide;
            this.directCenter = directCenter;
            this.bassDb = Math.max(0, Math.min(6, bassDb));
        }
        static Settings parse(String spec) {
            String[] p = (spec == null ? "" : spec.trim().toLowerCase(java.util.Locale.ROOT)).split(",");
            int bass = 0;
            try { if (p.length > 3) bass = Integer.parseInt(p[3].trim()); } catch (NumberFormatException ignored) {}
            return new Settings("auto".equals(p[0].trim()), p.length > 1 && "wide".equals(p[1].trim()),
                p.length > 2 && "direct".equals(p[2].trim()), bass);
        }
        boolean sameSound(Settings o) { return wide == o.wide && directCenter == o.directCenter && bassDb == o.bassDb; }
        String spec() { return (on ? "auto" : "off") + "," + (wide ? "wide" : "normal") + "," + (directCenter ? "direct" : "front") + "," + bassDb; }
    }

    /* ---------- the measured directions ---------- */

    static final class Kernels {
        private final int[] degrees, rates;
        private final float[][][][] data;      // rate, direction, near/far ear, taps

        Kernels(InputStream in) throws IOException {
            DataInputStream d = new DataInputStream(new java.io.BufferedInputStream(in));
            byte[] magic = new byte[8];
            d.readFully(magic);
            if (!"AURASUR1".equals(new String(magic, java.nio.charset.StandardCharsets.US_ASCII))) throw new IOException("kernels");
            rates = new int[count(d, 16)];
            degrees = new int[count(d, 64)];
            for (int i = 0; i < degrees.length; i++) degrees[i] = Integer.reverseBytes(d.readInt());
            data = new float[rates.length][degrees.length][2][];
            for (int r = 0; r < rates.length; r++) {
                rates[r] = Integer.reverseBytes(d.readInt());
                int taps = count(d, 4096);
                for (float[][] ears : data[r])
                    for (int e = 0; e < 2; e++) {
                        ears[e] = new float[taps];
                        for (int i = 0; i < taps; i++) ears[e][i] = Float.intBitsToFloat(Integer.reverseBytes(d.readInt()));
                    }
            }
        }
        private static int count(DataInputStream d, int most) throws IOException {
            int n = Integer.reverseBytes(d.readInt());
            if (n < 1 || n > most) throw new IOException("kernels");
            return n;
        }
        /** { left ear, right ear } for a speaker at this angle, positive to the right. */
        float[][] at(int hz, int angle) {
            for (int r = 0; r < rates.length; r++)
                if (rates[r] == hz)
                    for (int i = 0; i < degrees.length; i++)
                        if (degrees[i] == Math.abs(angle))
                            return angle > 0 ? new float[][]{data[r][i][1], data[r][i][0]} : data[r][i];
            throw new IllegalArgumentException(hz + " Hz, " + angle + " degrees");
        }
    }

    /* Both decoders deliver FL FR C LFE, then 5.1: the surround pair, 7.1: back pair, side pair. The two places after the
       LFE are "back" or "side" in a 5.1 file depending on the codec and mean the same pair of speakers, near 110 degrees. */
    static final int LFE = 3;
    static int[] angles(int channels, boolean wide) {
        int f = wide ? 45 : 30;
        return channels == 8 ? new int[]{-f, f, 0, 0, -150, 150, -90, 90} : new int[]{-f, f, 0, 0, -110, 110};
    }
    /** The first sound comes this much after the original, at every sample rate: nothing to correct, only to know. */
    static final int LATENCY_US = 250;
    /* As loud as the ordinary stereo mix for the same film (BS.1770 weighting, pink noise). Not low enough for every
       channel at full level together: the limiter takes those moments, where the ordinary mix is cut off. */
    static float gain(int channels) { return channels == 8 ? 0.303f : 0.340f; }
    static final float CEILING = 32767f * 0.98f;

    // The ordinary stereo mix (Player.SafeStereoDownmixer), to the last bit
    static final float[] DRY_51 = { 0.5f, 0f, 0f, 0.5f, 0.354f, 0.354f, 0f, 0f, 0.354f, 0f, 0f, 0.354f };
    static final float[] DRY_71 = { 0.45f, 0f, 0f, 0.45f, 0.32f, 0.32f, 0f, 0f, 0.32f, 0f, 0f, 0.32f, 0.32f, 0f, 0f, 0.32f };

    /* ---------- the sound: 16 bit frames in, stereo frames out, in blocks. Frame n out belongs to frame n in. ---------- */

    static final class Engine {
        final int channels, rate, block, tail;
        private final Kernels kernels;
        private final Fft fft;
        private final float[][] now, before;            // this block and the one before, per channel
        private final float[][] specRe, specIm;         // per pair of speakers
        private final int[] speakers;                   // channels without the LFE
        private final float[] lfe;
        private final Biquad lfePass;
        private final float[] outL, outR, fadeL, fadeR;
        private Voice voice, leaving;
        private int fadeDone;
        private static final int FADE_BLOCKS = 4;
        private volatile Settings wanted;
        private volatile boolean wantWet;
        private volatile boolean wet;

        Engine(Kernels kernels, int rate, int channels, Settings settings, boolean wet) {
            this.kernels = kernels;
            this.rate = rate;
            this.channels = channels;
            tail = kernels.at(rate, 0)[0].length;
            block = tail;
            fft = new Fft(2 * block);
            now = new float[channels][block];
            before = new float[channels][block];
            speakers = new int[channels - 1];
            for (int c = 0, i = 0; c < channels; c++) if (c != LFE) speakers[i++] = c;
            int pairs = (speakers.length + 1) / 2;
            specRe = new float[pairs][2 * block];
            specIm = new float[pairs][2 * block];
            lfe = new float[block];
            lfePass = Biquad.lowPass(rate, 120);
            outL = new float[block];
            outR = new float[block];
            fadeL = new float[block];
            fadeR = new float[block];
            wanted = settings;
            wantWet = wet;
            voice = new Voice(settings, wet);
            this.wet = wet;
        }

        /** Any thread. The sound goes over to it in about 20 ms. */
        void want(Settings settings, boolean wet) { wanted = settings; wantWet = wet; }
        boolean isWet() { return wet; }

        /** After a seek: nothing of the old place may sound in the new one. */
        void flush() {
            for (float[] b : before) java.util.Arrays.fill(b, 0f);
            lfePass.clear();
            leaving = null;
            Settings s = wanted;
            boolean w = wantWet;
            if (voice.wet != w || !voice.settings.sameSound(s)) voice = new Voice(s, w);
            else voice.clear();
            wet = w;
        }

        /** One full block of interleaved samples from in[at...], block stereo frames to out. */
        void process(short[] in, int at, short[] out) {
            for (int c = 0; c < channels; c++) {
                float[] to = now[c];
                for (int i = 0, s = at + c; i < block; i++, s += channels) to[i] = in[s];
            }
            if (leaving == null) {
                Settings s = wanted;
                boolean w = wantWet;
                if (voice.wet != w || (w && !voice.settings.sameSound(s))) {
                    leaving = voice;
                    voice = new Voice(s, w);
                    fadeDone = 0;
                    wet = w;
                }
            }
            if (voice.wet || leaving != null) analyse();
            voice.render(outL, outR);
            if (leaving != null) {
                leaving.render(fadeL, fadeR);
                float step = 1f / (FADE_BLOCKS * block), k = fadeDone * block * step;
                for (int i = 0; i < block; i++, k += step) {
                    outL[i] = outL[i] * k + fadeL[i] * (1f - k);
                    outR[i] = outR[i] * k + fadeR[i] * (1f - k);
                }
            }
            boolean exact = leaving == null && !voice.wet;
            for (int i = 0, o = 0; i < block; i++) {
                out[o++] = to16(outL[i], exact);
                out[o++] = to16(outR[i], exact);
            }
            if (leaving != null && ++fadeDone == FADE_BLOCKS) leaving = null;
            for (int c = 0; c < channels; c++) {
                float[] t = before[c];
                before[c] = now[c];
                now[c] = t;
            }
        }
        private static short to16(float v, boolean exact) {
            v = Math.max(Short.MIN_VALUE, Math.min(v, Short.MAX_VALUE));
            return exact ? (short) v : (short) Math.round(v);
        }

        private void analyse() {
            for (int p = 0; p < specRe.length; p++) {
                float[] re = specRe[p], im = specIm[p];
                int a = speakers[2 * p];
                System.arraycopy(before[a], 0, re, 0, block);
                System.arraycopy(now[a], 0, re, block, block);
                if (2 * p + 1 < speakers.length) {
                    int b = speakers[2 * p + 1];
                    System.arraycopy(before[b], 0, im, 0, block);
                    System.arraycopy(now[b], 0, im, block, block);
                } else java.util.Arrays.fill(im, 0f);
                fft.forward(re, im);
            }
            lfePass.run(now[LFE], lfe);
        }

        /** One way to make the sound: the ordinary mix, or the speakers around with their bass and limiter. */
        private final class Voice {
            final Settings settings;
            final boolean wet;
            private final float[][] kRe, kIm;           // per speaker: left ear + i * right ear
            private final float[] yRe, yIm;
            private final Biquad bassL, bassR;
            private final float level;
            private float limit = 1f;

            Voice(Settings s, boolean wet) {
                settings = s;
                this.wet = wet;
                if (!wet) {
                    kRe = kIm = null;
                    yRe = yIm = null;
                    bassL = bassR = null;
                    level = 1f;
                    return;
                }
                int n = 2 * block;
                kRe = new float[speakers.length][n];
                kIm = new float[speakers.length][n];
                yRe = new float[n];
                yIm = new float[n];
                // The bass shelf's own trim, once: as loud at 90 Hz and below, the rest lower (as with Atmos)
                level = gain(channels) * (float) Math.pow(10, -s.bassDb / 20.0);
                bassL = s.bassDb > 0 ? Biquad.lowShelf(rate, 90, s.bassDb) : null;
                bassR = s.bassDb > 0 ? Biquad.lowShelf(rate, 90, s.bassDb) : null;
                int[] angle = angles(channels, s.wide);
                float scale = level / n;                // the inverse transform is not scaled
                for (int i = 0; i < speakers.length; i++) {
                    if (speakers[i] == 2 && s.directCenter) {
                        int late = peak(kernels.at(rate, 0)[0]);
                        kRe[i][late] = kIm[i][late] = scale;    // as loud as through the filter
                    } else {
                        float[][] ears = kernels.at(rate, angle[speakers[i]]);
                        for (int t = 0; t < tail; t++) {
                            kRe[i][t] = ears[0][t] * scale;
                            kIm[i][t] = ears[1][t] * scale;
                        }
                    }
                    fft.forward(kRe[i], kIm[i]);
                }
            }

            void clear() {
                limit = 1f;
                if (bassL != null) { bassL.clear(); bassR.clear(); }
            }

            void render(float[] l, float[] r) {
                if (!wet) {
                    float[] m = channels == 8 ? DRY_71 : DRY_51;
                    for (int i = 0; i < block; i++) {
                        float a = 0f, b = 0f;
                        for (int c = 0; c < channels; c++) {
                            a += now[c][i] * m[2 * c];
                            b += now[c][i] * m[2 * c + 1];
                        }
                        l[i] = a;
                        r[i] = b;
                    }
                    return;
                }
                int n = 2 * block;
                java.util.Arrays.fill(yRe, 0f);
                java.util.Arrays.fill(yIm, 0f);
                for (int p = 0; p < specRe.length; p++) {
                    float[] zr = specRe[p], zi = specIm[p], ar = kRe[2 * p], ai = kIm[2 * p];
                    boolean two = 2 * p + 1 < speakers.length;
                    float[] br = two ? kRe[2 * p + 1] : null, bi = two ? kIm[2 * p + 1] : null;
                    for (int k = 0; k < n; k++) {
                        int j = (n - k) & (n - 1);
                        // The two real channels packed in one transform, taken apart
                        float xr = (zr[k] + zr[j]) * 0.5f, xi = (zi[k] - zi[j]) * 0.5f;
                        float re = xr * ar[k] - xi * ai[k], im = xr * ai[k] + xi * ar[k];
                        if (two) {
                            float wr = (zi[k] + zi[j]) * 0.5f, wi = (zr[j] - zr[k]) * 0.5f;
                            re += wr * br[k] - wi * bi[k];
                            im += wr * bi[k] + wi * br[k];
                        }
                        yRe[k] += re;
                        yIm[k] += im;
                    }
                }
                fft.inverse(yRe, yIm);
                for (int i = 0; i < block; i++) {
                    // The LFE belongs to no direction: low-passed, the same in both ears, without extra 10 dB
                    float low = lfe[i] * level;
                    l[i] = yRe[block + i] + low;
                    r[i] = yIm[block + i] + low;
                }
                if (bassL != null) { bassL.run(l, l); bassR.run(r, r); }
                limit(l, r);
            }

            /* The whole block is known before any of it is heard, so the level is already down when the peak comes:
               nothing is cut off, and no delay is added. Back up over about a third of a second. */
            private void limit(float[] l, float[] r) {
                float peak = 0f;
                int first = -1;
                for (int i = 0; i < block; i++) {
                    float p = Math.max(Math.abs(l[i]), Math.abs(r[i]));
                    if (p > peak) peak = p;
                    if (first < 0 && p * limit > CEILING) first = i;
                }
                if (peak * limit <= CEILING && limit == 1f) return;
                float most = peak > CEILING ? CEILING / peak : 1f;
                float from = limit, to;
                int ramp;
                if (first >= 0) { to = most; ramp = first; }
                else { to = Math.min(most, from + (1f - from) * Math.min(1f, block / (0.1f * rate))); ramp = block; if (to > 0.9999f) to = 1f; }
                float step = ramp > 0 ? (to - from) / ramp : 0f;
                for (int i = 0; i < block; i++) {
                    float g = i < ramp ? from + step * i : to;
                    l[i] *= g;
                    r[i] *= g;
                }
                limit = to;
            }
        }
    }

    static int peak(float[] h) {
        int at = 0;
        for (int i = 1; i < h.length; i++) if (Math.abs(h[i]) > Math.abs(h[at])) at = i;
        return at;
    }

    /** Second order filters (RBJ), the same as FFmpeg's "lowpass" and "bass". */
    static final class Biquad {
        private final double b0, b1, b2, a1, a2;
        private double z1, z2;
        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2) {
            this.b0 = b0 / a0; this.b1 = b1 / a0; this.b2 = b2 / a0; this.a1 = a1 / a0; this.a2 = a2 / a0;
        }
        static Biquad lowPass(int rate, double hz) {
            double w = 2 * Math.PI * hz / rate, c = Math.cos(w), al = Math.sin(w) / (2 * 0.707);
            return new Biquad((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + al, -2 * c, 1 - al);
        }
        static Biquad lowShelf(int rate, double hz, double db) {
            double a = Math.pow(10, db / 40), w = 2 * Math.PI * hz / rate, c = Math.cos(w);
            double be = 2 * Math.sqrt(a) * Math.sin(w) / (2 * 0.707);
            return new Biquad(a * ((a + 1) - (a - 1) * c + be), 2 * a * ((a - 1) - (a + 1) * c), a * ((a + 1) - (a - 1) * c - be),
                (a + 1) + (a - 1) * c + be, -2 * ((a - 1) + (a + 1) * c), (a + 1) + (a - 1) * c - be);
        }
        void clear() { z1 = z2 = 0; }
        void run(float[] in, float[] out) {
            double s1 = z1, s2 = z2;
            for (int i = 0; i < out.length; i++) {
                double x = in[i], y = b0 * x + s1;
                s1 = b1 * x - a1 * y + s2;
                s2 = b2 * x - a2 * y;
                out[i] = (float) y;
            }
            // Silence would leave numbers too small for some processors to handle quickly
            z1 = Math.abs(s1) < 1e-12 ? 0 : s1;
            z2 = Math.abs(s2) < 1e-12 ? 0 : s2;
        }
    }

    /** Complex transform of a power of two, in place, not scaled. */
    private static final class Fft {
        private final int n;
        private final float[] cos, sin;
        private final int[] swap;
        Fft(int n) {
            this.n = n;
            cos = new float[n / 2];
            sin = new float[n / 2];
            for (int i = 0; i < n / 2; i++) {
                cos[i] = (float) Math.cos(2 * Math.PI * i / n);
                sin[i] = (float) Math.sin(2 * Math.PI * i / n);
            }
            swap = new int[n];
            int bits = Integer.numberOfTrailingZeros(n);
            for (int i = 0; i < n; i++) swap[i] = Integer.reverse(i) >>> (32 - bits);
        }
        void forward(float[] re, float[] im) { run(re, im); }
        void inverse(float[] re, float[] im) { run(im, re); }
        private void run(float[] re, float[] im) {
            for (int i = 0; i < n; i++) {
                int j = swap[i];
                if (j > i) {
                    float t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int half = 1, stride = n / 2; half < n; half <<= 1, stride >>= 1)
                for (int k = 0, w = 0; k < half; k++, w += stride) {
                    float c = cos[w], s = sin[w];
                    for (int i = k; i < n; i += 2 * half) {
                        int j = i + half;
                        float xr = re[j] * c + im[j] * s, xi = im[j] * c - re[j] * s;
                        re[j] = re[i] - xr;
                        im[j] = im[i] - xi;
                        re[i] += xr;
                        im[i] += xi;
                    }
                }
        }
    }
}
