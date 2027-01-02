package com.knikt.apltv;

import java.io.File;
import java.io.FileInputStream;
import java.nio.file.Files;
import java.util.Arrays;
import java.util.Random;

/* Measures Aura Surround on a PC: who it says makes the sound, where every channel lands, how loud, and what is lost.
   With two arguments (in.wav out.wav) it renders a 5.1 or 7.1 file to headphone sound instead. */
public final class AuraSurroundChecks {
    private static int passed;
    private static void check(boolean ok, String what) {
        if (!ok) throw new AssertionError(what);
        passed++;
    }

    static AuraSurround.Kernels kernels() throws Exception {
        try (FileInputStream in = new FileInputStream("audio/surround/surround-kernels.bin")) { return new AuraSurround.Kernels(in); }
    }

    /** Whole file through the engine, as the player feeds it: frames + tail out. */
    static short[] render(AuraSurround.Engine e, short[] pcm) {
        int frames = pcm.length / e.channels, total = frames + (e.isWet() ? e.tail : 0);
        int blocks = (total + e.block - 1) / e.block;
        short[] in = Arrays.copyOf(pcm, blocks * e.block * e.channels), out = new short[blocks * e.block * 2], one = new short[e.block * 2];
        for (int b = 0; b < blocks; b++) {
            e.process(in, b * e.block * e.channels, one);
            System.arraycopy(one, 0, out, b * one.length, one.length);
        }
        return Arrays.copyOf(out, total * 2);
    }
    static AuraSurround.Engine engine(AuraSurround.Kernels k, int rate, int ch, String spec) {
        return new AuraSurround.Engine(k, rate, ch, AuraSurround.Settings.parse(spec), true);
    }
    static double db(double power) { return 10 * Math.log10(Math.max(power, 1e-12)); }
    static double[] energy(short[] s) {
        double l = 0, r = 0;
        for (int i = 0; i < s.length; i += 2) { l += (double) s[i] * s[i]; r += (double) s[i + 1] * s[i + 1]; }
        return new double[]{l, r};
    }
    static int onset(short[] s, int ear) {
        int peak = 0;
        for (int i = ear; i < s.length; i += 2) peak = Math.max(peak, Math.abs(s[i]));
        for (int i = ear; i < s.length; i += 2) if (Math.abs(s[i]) > peak * 0.15) return i / 2;
        return -1;
    }
    static int peak(short[] s) { int p = 0; for (short v : s) p = Math.max(p, Math.abs(v)); return p; }

    private static void policy() throws Exception {
        int rows = 0;
        for (String line : Files.readAllLines(new File("tools/surround-policy.tsv").toPath())) {
            if (line.startsWith("#") || line.trim().isEmpty()) continue;
            String[] c = line.split("\t", -1);
            AuraSurround.Facts f = new AuraSurround.Facts();
            f.on = true; f.route = "headphones"; f.source = f.decoded = 6; f.rate = 48000;
            for (String set : c[2].trim().split(" ")) {
                if (set.isEmpty()) continue;
                String[] kv = set.split("=");
                java.lang.reflect.Field field = AuraSurround.Facts.class.getDeclaredField(kv[0]);
                if (field.getType() == boolean.class) field.setBoolean(f, "1".equals(kv[1]));
                else if (field.getType() == int.class) field.setInt(f, Integer.parseInt(kv[1]));
                else field.set(f, kv[1]);
            }
            AuraSurround.Decision d = AuraSurround.decide(f);
            check(d.processor.equals(c[0]) && d.reason.equals(c[1]), "policy: " + line + " -> " + d.processor + " " + d.reason);
            rows++;
        }
        check(rows > 40, "policy table read");
        for (String bad : new String[]{null, "", "on", "1", "off,wide,direct,6", "x,y,z,w,v"}) check(!AuraSurround.Settings.parse(bad).on, "not on: " + bad);
        check("auto,wide,direct,6".equals(AuraSurround.Settings.parse(" AUTO,wide,direct,99").spec()), "bass has a limit");
        check("auto,normal,front,0".equals(AuraSurround.Settings.parse("auto,,sideways,-3").spec()), "unknown values are the plain ones");
    }

    private static void placement(AuraSurround.Kernels k) {
        String[] names51 = {"FL", "FR", "C", "LFE", "SL", "SR"}, names71 = {"FL", "FR", "C", "LFE", "BL", "BR", "SL", "SR"};
        for (int rate : new int[]{44100, 48000, 88200, 96000})
            for (int ch : new int[]{6, 8}) {
                String[] names = ch == 6 ? names51 : names71;
                short[][] heard = new short[ch][];
                StringBuilder log = new StringBuilder();
                for (int c = 0; c < ch; c++) {
                    int at = 1000;
                    short[] pcm = new short[4096 * ch];
                    pcm[at * ch + c] = 16000;
                    short[] out = heard[c] = render(engine(k, rate, ch, "auto"), pcm);
                    check(out.length == (4096 + engine(k, rate, ch, "auto").tail) * 2, "frames in = frames out + tail");
                    // Against the filter itself, sample by sample
                    if (c != AuraSurround.LFE) {
                        float[][] ears = k.at(rate, AuraSurround.angles(ch, false)[c]);
                        for (int i = 0; i < out.length / 2; i++)
                            for (int e = 0; e < 2; e++) {
                                int t = i - at;
                                double want = t >= 0 && t < ears[e].length ? ears[e][t] * 16000.0 * AuraSurround.gain(ch) : 0;
                                if (Math.abs(out[2 * i + e] - want) > 0.6) throw new AssertionError(names[c] + " sample " + i + " " + out[2 * i + e] + " " + want);
                            }
                        passed++;
                    }
                    double[] e = energy(out);
                    int l = onset(out, 0) - at, r = onset(out, 1) - at;
                    log.append(String.format(java.util.Locale.ROOT, " %s %+.1f dB %+.0f us;", names[c], db(e[0]) - db(e[1]), (l - r) * 1e6 / rate));
                    boolean left = names[c].endsWith("L"), right = names[c].endsWith("R");
                    if (left) check(e[0] > 2 * e[1] && l < r, names[c] + " is heard by the left ear first and louder");
                    else if (right) check(e[1] > 2 * e[0] && r < l, names[c] + " is heard by the right ear first and louder");
                    else check(e[0] == e[1] && l == r, names[c] + " is in the middle");
                    check(e[0] + e[1] > 0 && Math.min(l, r) >= 0 && Math.min(l, r) < rate / 2000, names[c] + " heard within half a millisecond");
                }
                System.out.println("  " + rate + " Hz " + (ch == 6 ? "5.1" : "7.1") + ":" + log);
                // Mirror images, and nobody in the other's place
                for (int c : new int[]{0, 4, ch - 2})
                    for (int i = 0; i < heard[c].length; i++) check2(heard[c][i] == heard[c + 1][i ^ 1], "left and right mirror each other");
                if (ch == 8) check(difference(heard[6], heard[4]) > 0.2, "side and back differ");
                check(difference(heard[0], heard[4]) > 0.2, "front and surround differ");
            }
    }
    private static void check2(boolean ok, String what) { if (!ok) throw new AssertionError(what); }
    private static double difference(short[] a, short[] b) {
        double d = 0, s = 0;
        for (int i = 0; i < a.length; i++) { d += Math.pow(a[i] - b[i], 2); s += (double) a[i] * a[i]; }
        return d / s;
    }

    /** Level of a tone at the end of a render, in dB. */
    private static double tone(AuraSurround.Kernels k, String spec, int ch, double hz, int amp, int... channels) {
        int n = 48000;
        short[] pcm = new short[n * ch];
        for (int i = 0; i < n; i++) for (int c : channels) pcm[i * ch + c] = (short) Math.round(amp * Math.sin(2 * Math.PI * hz * i / 48000));
        short[] out = render(engine(k, 48000, ch, spec), pcm);
        return db(energy(Arrays.copyOfRange(out, n, 2 * n - 2400))[0] / (n / 2 - 1200)) - db(amp * (double) amp / 2);
    }

    private static void levels(AuraSurround.Kernels k) {
        for (int ch : new int[]{6, 8}) {
            double base = 20 * Math.log10(AuraSurround.gain(ch));
            check(Math.abs(tone(k, "auto", ch, 60, 2000, 0) - base) < 0.3, "60 Hz in front left reaches the left ear at the mix level");
            double lfe = tone(k, "auto", ch, 40, 2000, 3), high = tone(k, "auto", ch, 1000, 2000, 3);
            check(Math.abs(lfe - base) < 0.3, "LFE at the level of a speaker, not 10 dB more: " + (lfe - base));
            check(high < base - 34, "LFE is low-passed: " + (high - base));
            check(Math.abs(tone(k, "auto", ch, 40, 2000, 3) - tone(k, "auto,normal,direct,0", ch, 40, 2000, 3)) < 0.01, "center choice leaves the LFE alone");
            // Bass: the shelf keeps 40 Hz where it was and lowers the rest, once
            for (int b : new int[]{3, 6}) {
                double at40 = tone(k, "auto,normal,front," + b, ch, 40, 2000, 0) - tone(k, "auto", ch, 40, 2000, 0);
                double at1k = tone(k, "auto,normal,front," + b, ch, 1000, 2000, 0) - tone(k, "auto", ch, 1000, 2000, 0);
                check(at40 > -b * 0.25 && at40 <= 0.05, "+" + b + " dB keeps 40 Hz: " + at40);
                check(Math.abs(at1k + b) < 0.15, "+" + b + " dB lowers 1 kHz by as much: " + at1k);
            }
            // Dialogue: the center stays the same size whether placed in front or given directly
            double front = 0, direct = 0;
            for (double hz : new double[]{300, 600, 1000, 1500, 2500, 3500}) {
                front += tone(k, "auto", ch, hz, 2000, 2) / 6;
                direct += tone(k, "auto,normal,direct,0", ch, hz, 2000, 2) / 6;
            }
            check(Math.abs(front - direct) < 1.0, "voices as loud either way: " + front + " " + direct);
        }
    }

    private static void loud(AuraSurround.Kernels k) {
        Random rnd = new Random(198);
        for (int ch : new int[]{6, 8})
            for (String spec : new String[]{"auto", "auto,wide,direct,0", "auto,normal,front,6"})
                for (int kind = 0; kind < 4; kind++) {
                    int n = 48000;
                    short[] pcm = new short[n * ch];
                    for (int i = 0; i < n; i++)
                        for (int c = 0; c < ch; c++) {
                            double v = kind == 0 ? Math.sin(2 * Math.PI * 45 * i / 48000)                // everything together, deep
                                : kind == 1 ? (rnd.nextBoolean() ? 1 : -1)                              // noise cut off at full scale
                                : kind == 2 ? ((i / 53) % 2 == 0 ? 1 : -1)                              // square wave in all channels
                                : (i == 24000 + 7 * c ? 1 : 0);                                         // clicks out of silence
                            pcm[i * ch + c] = (short) Math.round(32767 * v);
                        }
                    short[] out = render(engine(k, 48000, ch, spec), pcm);
                    check(peak(out) <= 32767 * 0.981, "full scale in every channel is not cut off: " + spec + " kind " + kind + " peak " + peak(out));
                    check(peak(out) > (kind == 3 ? 3000 : 20000), "and not lost: " + spec + " kind " + kind + " peak " + peak(out));
                }
        // The level comes back after a loud moment
        int n = 96000, ch = 6;
        short[] pcm = new short[n * ch];
        for (int i = 0; i < n; i++) for (int c = 0; c < ch; c++) pcm[i * ch + c] = (short) ((i < 4800 ? 32000 : 1000) * Math.sin(2 * Math.PI * 100 * i / 48000));
        short[] out = render(engine(k, 48000, ch, "auto"), pcm);
        double late = db(energy(Arrays.copyOfRange(out, 2 * (n - 24000), 2 * n))[0]), sooner = db(energy(Arrays.copyOfRange(out, 2 * 4800, 2 * 28800))[0]);
        check(late - sooner > 0 && late - sooner < 4, "level recovers smoothly " + (late - sooner));
    }

    private static void switching(AuraSurround.Kernels k) {
        int ch = 8, n = 48000;
        Random rnd = new Random(7);
        short[] noise = new short[n * ch], tone = new short[n * ch];
        for (int i = 0; i < noise.length; i++) noise[i] = (short) (rnd.nextGaussian() * 6000);
        for (int i = 0; i < n; i++) for (int c = 0; c < ch; c++) tone[i * ch + c] = (short) (4000 * Math.sin(2 * Math.PI * 200 * i / 48000));
        for (int channels : new int[]{6, 8}) {
            // Ordinary mode: the arithmetic of Media3's ChannelMixingAudioProcessor
            short[] pcm = new short[2048 * channels];
            for (int i = 0; i < pcm.length; i++) pcm[i] = (short) (rnd.nextInt(65536) - 32768);
            short[] out = render(new AuraSurround.Engine(k, 48000, channels, AuraSurround.Settings.parse("auto"), false), pcm);
            check(out.length == 4096, "ordinary mode adds nothing at the end");
            float[] m = channels == 8 ? AuraSurround.DRY_71 : AuraSurround.DRY_51;
            for (int i = 0; i < 2048; i++) for (int e = 0; e < 2; e++) {
                float v = 0;
                for (int c = 0; c < channels; c++) v += pcm[i * channels + c] * m[2 * c + e];
                check2(out[2 * i + e] == (short) Math.max(-32768f, Math.min(v, 32767f)), "ordinary mix to the last bit");
            }
            passed++;
        }
        // Off and on while a tone plays: no step larger than the tone itself makes
        AuraSurround.Engine e = engine(k, 48000, ch, "auto");
        int blocks = n / e.block, step = 0, last = 0;
        short[] one = new short[e.block * 2];
        for (int b = 0; b < blocks; b++) {
            if (b % 23 == 11) e.want(AuraSurround.Settings.parse(b % 2 == 0 ? "auto" : "auto,wide,direct,6"), b % 46 < 23);
            e.process(tone, b * e.block * ch, one);
            for (int i = 0; i < one.length; i += 2) { if (b > 0 || i > 0) step = Math.max(step, Math.abs(one[i] - last)); last = one[i]; }
        }
        check(step < 700, "changes without a click: " + step);
        // After a seek nothing of the old place is left
        AuraSurround.Engine used = engine(k, 48000, ch, "auto,normal,front,6"), fresh = engine(k, 48000, ch, "auto,normal,front,6");
        render(used, noise);
        used.flush();
        check(Arrays.equals(render(used, tone), render(fresh, tone)), "a seek leaves nothing behind");
        short[] silence = render(fresh, new short[n * ch]);
        fresh.flush();
        silence = render(fresh, new short[n * ch]);
        check(peak(silence) == 0, "silence stays silence");
    }

    private static void cost(AuraSurround.Kernels k) {
        for (int[] c : new int[][]{{48000, 8}, {96000, 8}}) {
            AuraSurround.Engine e = engine(k, c[0], c[1], "auto,normal,front,6");
            short[] in = new short[e.block * c[1]], out = new short[e.block * 2];
            Random rnd = new Random(1);
            for (int i = 0; i < in.length; i++) in[i] = (short) (rnd.nextGaussian() * 5000);
            int perSecond = c[0] / e.block;
            for (int i = 0; i < 20 * perSecond; i++) e.process(in, 0, out);
            long t = System.nanoTime();
            for (int i = 0; i < 60 * perSecond; i++) e.process(in, 0, out);
            System.out.printf(java.util.Locale.ROOT, "  7.1 at %d Hz: %.2f%% of one core of this PC%n", c[0], (System.nanoTime() - t) / 60e9 * 100);
        }
    }

    public static void main(String[] args) throws Exception {
        AuraSurround.Kernels k = kernels();
        if (args.length == 2 || args.length == 3) { renderFile(k, args); return; }
        policy();
        placement(k);
        levels(k);
        loud(k);
        switching(k);
        cost(k);
        System.out.println("Aura Surround checks passed (" + passed + ")");
    }

    private static void renderFile(AuraSurround.Kernels k, String[] args) throws Exception {
        byte[] b = Files.readAllBytes(new File(args[0]).toPath());
        java.nio.ByteBuffer w = java.nio.ByteBuffer.wrap(b).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        int ch = 0, rate = 0, at = 12;
        while (w.getInt(at) != 0x61746164) {           // "data"
            if (w.getInt(at) == 0x20746d66) { ch = w.getShort(at + 10); rate = w.getInt(at + 12); }
            at += 8 + w.getInt(at + 4);
        }
        short[] pcm = new short[Math.min(w.getInt(at + 4), b.length - at - 8) / 2];
        for (int i = 0; i < pcm.length; i++) pcm[i] = w.getShort(at + 8 + 2 * i);
        String spec = args.length == 3 ? args[2] : "auto";
        AuraSurround.Settings s = AuraSurround.Settings.parse(spec);
        short[] out = render(new AuraSurround.Engine(k, rate, ch, s, s.on), pcm);
        java.nio.ByteBuffer o = java.nio.ByteBuffer.allocate(44 + out.length * 2).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        o.putInt(0x46464952).putInt(36 + out.length * 2).putInt(0x45564157).putInt(0x20746d66).putInt(16).putShort((short) 1)
            .putShort((short) 2).putInt(rate).putInt(rate * 4).putShort((short) 4).putShort((short) 16).putInt(0x61746164).putInt(out.length * 2);
        for (short v : out) o.putShort(v);
        Files.write(new File(args[1]).toPath(), o.array());
        double[] e = energy(out);
        System.out.printf(java.util.Locale.ROOT, "%s: %d Hz, %d channels, %d frames -> %d, peak %.1f dBFS, left %.1f right %.1f dBFS%n", args[1], rate, ch,
            pcm.length / ch, out.length / 2, 20 * Math.log10(Math.max(1, peak(out)) / 32768.0), db(e[0] / (out.length / 2)) - 90.3, db(e[1] / (out.length / 2)) - 90.3);
    }
}
