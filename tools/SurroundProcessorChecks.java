package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.audio.AudioProcessingPipeline;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.audio.AudioProcessor.AudioFormat;
import androidx.media3.common.audio.ChannelMixingAudioProcessor;
import androidx.media3.common.audio.ChannelMixingMatrix;

import java.io.FileInputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/* Aura Surround inside media3's own audio pipeline: every frame arrives once, whatever size the pieces have, also over a
   seek, a new track and the end of the file. */
public final class SurroundProcessorChecks {
    private static int checks;
    private static void check(boolean ok, String label) {
        if (!ok) throw new AssertionError(label);
        checks++;
    }

    private static AuraSurround.Kernels kernels() throws java.io.IOException {
        try (FileInputStream in = new FileInputStream("audio/surround/surround-kernels.bin")) { return new AuraSurround.Kernels(in); }
    }
    private static SurroundProcessor make(boolean[] armed, String spec) {
        return new SurroundProcessor(() -> armed[0], SurroundProcessorChecks::kernels, AuraSurround.Settings.parse(spec));
    }
    private static short[] noise(int frames, int channels, int seed) {
        java.util.Random r = new java.util.Random(seed);
        short[] x = new short[frames * channels];
        for (int i = 0; i < x.length; i++) x[i] = (short) (r.nextInt(8000) - 4000);
        return x;
    }

    private static final class Sink {
        short[] data = new short[1 << 20];
        int n;
        // Takes only part of what is there, as a full AudioTrack does
        void take(AudioProcessingPipeline p, int most) {
            ByteBuffer b = p.getOutput();
            for (int i = 0; i < most && b.hasRemaining(); i++) data[n++] = b.getShort();
        }
        short[] result() { return java.util.Arrays.copyOf(data, n); }
    }

    private static void feed(AudioProcessingPipeline p, short[] x, int channels, int piece, Sink to) {
        ByteBuffer b = ByteBuffer.allocateDirect(x.length * 2).order(ByteOrder.nativeOrder());
        b.asShortBuffer().put(x);
        int step = piece * channels * 2;
        for (int at = 0; at < x.length * 2; at += step) {
            b.limit(Math.min(x.length * 2, at + step));
            b.position(at);
            while (b.hasRemaining()) {
                p.queueInput(b);
                to.take(p, 300);
            }
        }
    }
    private static void finish(AudioProcessingPipeline p, Sink to) {
        p.queueEndOfStream();
        for (int i = 0; i < 100000 && !p.isEnded(); i++) to.take(p, 300);
        check(p.isEnded(), "The pipeline ends");
    }
    private static AudioProcessingPipeline pipeline(AudioProcessor... all) {
        return new AudioProcessingPipeline(com.google.common.collect.ImmutableList.copyOf(all));
    }
    private static ChannelMixingAudioProcessor ordinary() {
        ChannelMixingAudioProcessor mix = new ChannelMixingAudioProcessor();
        mix.putChannelMixingMatrix(new ChannelMixingMatrix(6, 2, AuraSurround.DRY_51));
        mix.putChannelMixingMatrix(new ChannelMixingMatrix(8, 2, AuraSurround.DRY_71));
        mix.putChannelMixingMatrix(new ChannelMixingMatrix(2, 2, new float[]{1f, 0f, 0f, 1f}));
        return mix;
    }

    public static void main(String[] args) throws Exception {
        boolean[] armed = { true };
        for (int channels : new int[]{6, 8}) {
            AudioFormat in = new AudioFormat(48000, channels, C.ENCODING_PCM_16BIT);
            short[] film = noise(10007, channels, channels);
            int tail = new AuraSurround.Engine(kernels(), 48000, channels, AuraSurround.Settings.OFF, false).tail;

            short[] whole = null;
            for (int piece : new int[]{1, 7, 255, 256, 257, 1536, 4096}) {
                SurroundProcessor s = make(armed, "auto,normal,front,3");
                s.want(AuraSurround.Settings.parse("auto,normal,front,3"), true);
                AudioProcessingPipeline p = pipeline(s, ordinary());
                AudioFormat out = p.configure(in);
                check(out.channelCount == 2 && out.sampleRate == 48000 && out.encoding == C.ENCODING_PCM_16BIT, "Stereo comes out");
                p.flush();
                check(s.inPath() && s.isRunning(), "It runs");
                Sink to = new Sink();
                feed(p, film, channels, piece, to);
                finish(p, to);
                check(to.n == 2 * (10007 + tail), channels + " ch in pieces of " + piece + ": " + to.n / 2 + " frames");
                if (whole == null) whole = to.result();
                else check(java.util.Arrays.equals(whole, to.result()), channels + " ch: pieces of " + piece + " sound the same");
            }

            // Not running: the ordinary mix of media3, to the last bit and frame
            SurroundProcessor s = make(armed, "auto");
            AudioProcessingPipeline p = pipeline(s, ordinary()), plain = pipeline(ordinary());
            p.configure(in); p.flush();
            plain.configure(in); plain.flush();
            check(s.inPath() && !s.isRunning(), "In the path, not running");
            Sink a = new Sink(), b = new Sink();
            feed(p, film, channels, 1536, a); finish(p, a);
            feed(plain, film, channels, 1536, b); finish(plain, b);
            check(a.n == b.n, "The ordinary mix keeps its length");
            for (int i = 0; i < a.n; i++) check(Math.abs(a.data[i] - b.data[i]) <= 1, "The ordinary mix is media3's");

            // A seek in the middle of a block, then silence: nothing of the old place
            s.want(AuraSurround.Settings.parse("auto,normal,front,6"), true);
            p.flush();
            feed(p, noise(3001, channels, 9), channels, 1000, new Sink());
            p.flush();
            Sink after = new Sink();
            feed(p, new short[5000 * channels], channels, 1000, after);
            finish(p, after);
            check(after.n == 2 * (5000 + tail), "Frames after a seek");
            for (int i = 0; i < after.n; i++) check(after.data[i] == 0, "Silence after a seek");

            // The end twice, and a start after the end
            p.flush();
            Sink again = new Sink();
            finish(p, again);
            check(again.n == 0, "An empty file stays empty");

            p.reset();
            check(!s.inPath() && !s.isRunning() && s.decodedChannels() == 0, "Nothing is left after a reset");
        }

        // What it never touches
        for (AudioFormat f : new AudioFormat[]{ new AudioFormat(48000, 2, C.ENCODING_PCM_16BIT), new AudioFormat(48000, 1, C.ENCODING_PCM_16BIT),
                new AudioFormat(192000, 6, C.ENCODING_PCM_16BIT), new AudioFormat(48000, 7, C.ENCODING_PCM_16BIT), new AudioFormat(48000, 6, C.ENCODING_PCM_FLOAT) }) {
            SurroundProcessor s = make(armed, "auto");
            s.want(AuraSurround.Settings.parse("auto"), true);
            check(s.configure(f) == AudioFormat.NOT_SET && !s.isActive(), "Left alone: " + f);
            s.flush();
            check(!s.inPath() && s.decodedChannels() == f.channelCount && s.decodedRate() == f.sampleRate, "But it says what came");
        }
        armed[0] = false;
        SurroundProcessor off = make(armed, "off");
        check(off.configure(new AudioFormat(48000, 6, C.ENCODING_PCM_16BIT)) == AudioFormat.NOT_SET && !off.isActive(), "Switched off it is not in the path");

        // From 5.1 to 7.1 to stereo in one file
        armed[0] = true;
        SurroundProcessor s = make(armed, "auto");
        s.want(AuraSurround.Settings.parse("auto"), true);
        for (int channels : new int[]{6, 8, 2, 6}) {
            AudioProcessingPipeline p = pipeline(s, ordinary());
            p.configure(new AudioFormat(48000, channels, C.ENCODING_PCM_16BIT));
            p.flush();
            check(s.inPath() == (channels > 2) && p.isOperational() == (channels > 2), "Track with " + channels + " channels");
            if (channels == 2) continue;             // stereo passes without any processor
            Sink to = new Sink();
            feed(p, noise(2000, channels, 4), channels, 512, to);
            finish(p, to);
            check(to.n > 4000, "Every frame of the track with " + channels + " channels");
        }

        // A file that cannot be read never stops the sound
        SurroundProcessor broken = new SurroundProcessor(() -> true, () -> { throw new java.io.IOException(); }, AuraSurround.Settings.parse("auto"));
        check(broken.configure(new AudioFormat(48000, 6, C.ENCODING_PCM_16BIT)) == AudioFormat.NOT_SET && broken.broken(), "Without its file the ordinary mix plays");

        System.out.println("SurroundProcessorChecks passed (" + checks + " checks)");
    }
}
