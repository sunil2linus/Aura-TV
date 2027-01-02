package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.util.UnstableApi;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/* Aura Surround in the player's sound path, before the ordinary stereo mixer. While the setting is off it is not in the
   path at all. Once in it, the sound changes between surround and the ordinary mix without opening anything again. */
@UnstableApi
final class SurroundProcessor implements AudioProcessor {
    interface Armed { boolean get(); }

    private final Armed armed;              // may it take a 5.1 or 7.1 track on this output at all
    private final java.util.concurrent.Callable<AuraSurround.Kernels> source;
    private volatile AuraSurround.Settings settings;
    private volatile boolean wet;           // false until the player knows that this track qualifies
    // What the decoder delivered last, and why this processor could not work with it
    private volatile int decodedChannels, decodedRate;
    private volatile boolean broken;

    private AuraSurround.Engine pendingEngine;
    private volatile AuraSurround.Engine engine;
    private short[] in = new short[0], out = new short[0];
    private int held;                       // frames waiting for a full block
    private ByteBuffer buffer = EMPTY_BUFFER, output = EMPTY_BUFFER;
    private boolean ended, tailPending, sounded;

    SurroundProcessor(Armed armed, java.util.concurrent.Callable<AuraSurround.Kernels> source, AuraSurround.Settings settings) {
        this.armed = armed;
        this.source = source;
        this.settings = settings;
    }

    /** Any thread. */
    void want(AuraSurround.Settings s, boolean wet) {
        settings = s;
        this.wet = wet;
        AuraSurround.Engine e = engine;
        if (e != null) e.want(s, wet);
    }
    boolean inPath() { return engine != null; }
    boolean isRunning() { AuraSurround.Engine e = engine; return e != null && e.isWet(); }
    int decodedChannels() { return decodedChannels; }
    int decodedRate() { return decodedRate; }
    boolean broken() { return broken; }

    @Override public AudioFormat configure(AudioFormat f) {
        decodedChannels = f.channelCount;
        decodedRate = f.sampleRate;
        pendingEngine = null;
        if (f.encoding != C.ENCODING_PCM_16BIT || (f.channelCount != 6 && f.channelCount != 8)
                || !AuraSurround.supportsRate(f.sampleRate) || !armed.get()) return AudioFormat.NOT_SET;
        try {
            // The filters are made here, before the sound starts
            pendingEngine = new AuraSurround.Engine(source.call(), f.sampleRate, f.channelCount, settings, wet);
        } catch (Exception e) {
            broken = true;
            return AudioFormat.NOT_SET;
        }
        return new AudioFormat(f.sampleRate, 2, C.ENCODING_PCM_16BIT);
    }

    @Override public boolean isActive() { return pendingEngine != null; }

    @Override public void queueInput(ByteBuffer input) {
        AuraSurround.Engine e = engine;
        if (e == null || !input.hasRemaining()) return;
        int ch = e.channels, frames = input.remaining() / (2 * ch), blocks = (held + frames) / e.block;
        ByteBuffer to = room(blocks * e.block);
        while (frames > 0) {
            int take = Math.min(frames, e.block - held);
            for (int i = held * ch, end = i + take * ch; i < end; i++) in[i] = input.getShort();
            held += take;
            frames -= take;
            sounded = true;
            if (held == e.block) {
                e.process(in, 0, out);
                put(to, e.block);
                held = 0;
            }
        }
        input.position(input.limit());
        to.flip();
        output = to;
    }

    @Override public void queueEndOfStream() { ended = true; }

    /* The last, partly filled block, and what still rings in the filters (5 ms): nothing is cut off at the end. */
    private boolean tailDue() { return ended && tailPending && sounded && engine != null; }
    private void drain(AuraSurround.Engine e) {
        tailPending = false;
        int left = held + (e.isWet() ? e.tail : 0);
        ByteBuffer to = room(left);
        java.util.Arrays.fill(in, held * e.channels, in.length, (short) 0);
        while (left > 0) {
            e.process(in, 0, out);
            int n = Math.min(left, e.block);
            put(to, n);
            left -= n;
            java.util.Arrays.fill(in, (short) 0);
        }
        held = 0;
        to.flip();
        output = to;
    }

    private void put(ByteBuffer to, int frames) {
        for (int i = 0; i < frames * 2; i++) to.putShort(out[i]);
    }
    private ByteBuffer room(int frames) {
        if (buffer.capacity() < frames * 4) buffer = ByteBuffer.allocateDirect(frames * 4 * 2).order(ByteOrder.nativeOrder());
        else buffer.clear();
        return buffer;
    }

    @Override public ByteBuffer getOutput() {
        // Only asked for when the last output is used up, so its buffer is free again
        if (tailDue()) drain(engine);
        ByteBuffer o = output;
        output = EMPTY_BUFFER;
        return o;
    }
    @Override public boolean isEnded() { return ended && !tailDue() && !output.hasRemaining(); }

    /** A seek, or the format from configure() starts. */
    @Override public void flush() {
        output = EMPTY_BUFFER;
        ended = false;
        held = 0;
        sounded = false;
        tailPending = true;
        AuraSurround.Engine e = pendingEngine;
        if (e != engine) {
            engine = e;
            in = new short[e == null ? 0 : e.block * e.channels];
            out = new short[e == null ? 0 : e.block * 2];
            buffer = EMPTY_BUFFER;
        }
        if (e != null) {
            e.want(settings, wet);
            e.flush();
        }
    }

    @Override public void reset() {
        pendingEngine = null;
        flush();
        decodedChannels = decodedRate = 0;
    }
}
