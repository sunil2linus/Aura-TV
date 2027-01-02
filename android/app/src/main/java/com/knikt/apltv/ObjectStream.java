package com.knikt.apltv;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/* What the headphone renderer makes of each packet: finds the complete access units, counts the sound that damaged
   ones cost and says when to give the track to the ordinary decoder. No Android or Media3 here (tools/ObjectStreamChecks.java).

   The renderer hides most damage itself. TrueHD keeps its own clock: after lost units it returns the missing time
   with the next good ones. DD+ returns nothing for a damaged frame, and sound that follows would play early. So
   the lost time is owed, what the renderer returns on top is taken off, and only the rest is filled with silence. */
final class ObjectStream {
    static final int RATE = 48000;
    static final int MAX_DAMAGED = 3;             // damaged packets in a row, with nothing good between them
    static final int MAX_LOST = RATE / 4;         // or 250 ms without sound
    static final int MAX_BUCKET = RATE;           // or a second in all, when more than 2% of the sound keeps being lost
    static final int MAX_SILENT_START = RATE;     // a decoder that says nothing for a second will not start

    /** Why the ordinary decoder takes over, as shown in the log and to the page. */
    static final String DAMAGED = "damaged_audio", UNSUPPORTED = "unsupported_audio", NO_OUTPUT = "no_output", FATAL = "renderer_error";

    private final boolean thd;
    private int nominal;          // frames in the last whole packet
    private int owed, damaged, bucket;
    private int waited;
    private boolean started;
    private String failure = "";
    int skippedPackets;           // for the log

    ObjectStream(boolean thd) { this.thd = thd; nominal = thd ? 16 * 40 : 1536; }

    /** After a seek or a new stream: nothing is owed across it. */
    void reset() { owed = damaged = waited = 0; started = false; resetNext = true; }

    String failure() { return failure; }
    int damagedInARow() { return damaged; }

    /* ---------- complete units ---------- */
    /** The parts of a packet that hold whole access units, as {offset, length} pairs. */
    static final class Units {
        int[] parts = new int[2];
        int count, frames;
        boolean damaged, unsupported;
        private void add(int at, int length) {
            if (length <= 0) return;
            if (count * 2 == parts.length) parts = java.util.Arrays.copyOf(parts, count * 4);
            parts[count * 2] = at;
            parts[count * 2 + 1] = length;
            count++;
        }
    }

    interface Bytes { int at(int i); }            // 0..255

    Units split(Bytes d, int size) {
        Units u = new Units();
        if (thd) trueHd(d, size, u); else eac3(d, size, u);
        if (!u.damaged && u.frames > 0) nominal = u.frames;
        return u;
    }

    private static int trueHdLength(Bytes d, int at, int size) {
        if (at + 4 > size) return -1;
        int n = (((d.at(at) & 15) << 8) | d.at(at + 1)) * 2;
        return n < 4 || at + n > size ? -1 : n;
    }
    private static int timing(Bytes d, int at) { return d.at(at + 2) << 8 | d.at(at + 3); }
    private static boolean majorSync(Bytes d, int at, int size) {
        return at + 9 <= size && d.at(at + 4) == 0xF8 && d.at(at + 5) == 0x72 && d.at(at + 6) == 0x6F && d.at(at + 7) == 0xBA;
    }
    /* Units from here to the very end of the packet, or 0. */
    private static int chain(Bytes d, int at, int size) {
        int units = 0;
        while (at < size) {
            int n = trueHdLength(d, at, size);
            if (n < 0) return 0;
            at += n;
            units++;
        }
        return units;
    }

    private static void trueHd(Bytes d, int size, Units u) {
        int units = chain(d, 0, size);
        if (units > 0) {
            u.add(0, size);
            u.frames = units * 40;
        } else {
            // A damaged length hides where the next unit starts. Each unit is dated 40 samples after the one before,
            // so the good ones are those whose successor is, and the rest goes on where such a run reaches the end.
            u.damaged = true;
            int at = 0, from = 0, last = -1;
            while (at < size) {
                int n = trueHdLength(d, at, size);
                if (n < 0 || at + n + 4 > size || ((timing(d, at + n) - timing(d, at)) & 0xFFFF) != 40) break;
                last = timing(d, at);
                at += n;
                units++;
            }
            u.add(from, at);
            for (int j = at + 2; j + 4 <= size; j += 2) {
                int rest = chain(d, j, size);
                if (rest == 0) continue;
                int ahead = last < 0 ? 40 : (timing(d, j) - last) & 0xFFFF;
                boolean dated = last >= 0 && ahead >= 80 && ahead <= 40 * 32 && ahead % 40 == 0;
                if (!dated && !majorSync(d, j, size)) continue;
                u.add(j, size - j);
                units += rest;
                break;
            }
            u.frames = units * 40;
        }
        // The output is 48 kHz. Another rate can only start at a major sync.
        for (int p = 0; p < u.count; p++) {
            for (int at = u.parts[p * 2], end = at + u.parts[p * 2 + 1]; at < end; ) {
                if (majorSync(d, at, end) && (d.at(at + 8) >> 4) != 0) u.unsupported = true;
                int n = trueHdLength(d, at, size);
                if (n < 0) break;
                at += n;
            }
        }
    }

    private static void eac3(Bytes d, int size, Units u) {
        int at = 0;
        while (at + 6 <= size) {
            if (d.at(at) != 0x0B || d.at(at + 1) != 0x77) break;
            int n = (((d.at(at + 2) & 7) << 8 | d.at(at + 3)) + 1) * 2;
            if (at + n > size) break;
            int type = d.at(at + 2) >> 6, fscod = d.at(at + 4) >> 6, bsid = d.at(at + 5) >> 3;
            if (bsid <= 10) { u.add(0, size); u.frames = 1536; return; }   // an AC-3 core states its size another way
            if (fscod != 0) { u.unsupported = true; break; }
            if (type != 1) u.frames += 256 * new int[] { 1, 2, 3, 6 }[d.at(at + 4) >> 4 & 3];
            at += n;
        }
        u.add(0, at);
        // Up to a few bytes of padding can follow a frame
        boolean padding = at > 0;
        for (int i = at; padding && i < size; i++) padding = d.at(i) == 0;
        u.damaged = !padding;
    }

    /* ---------- the sound ---------- */
    /** What to do with the frames that came back for one packet. */
    static final class Step {
        int silence;              // frames to put in front of them
        int early;                // how many of them belong before this packet's time (the renderer's own repair)
    }

    /** @param rejected the renderer refused the packet
        @param frames what it returned for it. Null: the ordinary decoder takes over, see failure(). */
    Step returned(Units u, boolean rejected, int frames) {
        if (u.unsupported) { failure = UNSUPPORTED; return null; }
        Step s = new Step();
        boolean bad = u.damaged || rejected;
        int due = bad ? Math.max(nominal, u.frames) : u.frames;
        if (bad) { damaged++; skippedPackets++; }
        if (!started && frames == 0) {            // TrueHD starts at its first major sync
            waited += due;
            return stop(waited >= MAX_SILENT_START ? NO_OUTPUT : "") ? null : s;
        }
        int lost = 0;
        if (frames == 0) {
            // TrueHD stays silent up to its next major sync after one damaged unit: there only the time counts
            if (!bad && !thd) { damaged++; skippedPackets++; }
            lost = due;
        } else {
            int extra = started ? Math.max(0, frames - due) : 0;
            s.early = started ? extra : frames - due;
            s.silence = Math.max(0, owed - extra);
            owed = 0;
            // Blu-ray joins between clips repeat one unit, which the renderer drops: a whole packet one unit short is right
            if (started && (bad || due - frames > 40)) lost = Math.max(0, due - frames);
            if (!bad) damaged = 0;
            started = true;
        }
        owed += lost;
        bucket = Math.max(0, bucket + lost - frames / 50);
        return stop("") ? null : s;
    }

    private boolean stop(String why) {
        failure = why;
        if (damaged >= MAX_DAMAGED || owed >= MAX_LOST || bucket >= MAX_BUCKET) failure = DAMAGED;
        return !failure.isEmpty();
    }

    /* ---------- one packet ---------- */
    /** The renderer library: writes stereo 16-bit frames to the start of pcm, returns their number or an error below 0. */
    interface Library { int process(int offset, int size, long ptsUs, boolean reset, long[] info); }

    private static final int FADE = 240;          // 5 ms, so that sound after a hole does not start with a click
    private final long[] info = new long[5];      // time, latency, objects, objects declared, peak
    private boolean resetNext;
    int clippedPackets;                           // for the log: full scale was reached
    long timeUs;                                  // of the first frame that render() returned
    int objects;                                  // objects in the last rendered packet

    /** Renders one packet into pcm. Returns the frames written, 0 for none, or -1: see failure(). */
    int render(ByteBuffer in, long ptsUs, ByteBuffer pcm, boolean reset, Library lib) {
        if (reset) reset();
        int base = in.position(), size = in.remaining(), frames = 0;
        Units u = split(i -> in.get(base + i) & 255, size);
        boolean rejected = false, whole = u.count == 1 && !u.damaged, restart = resetNext;
        byte[] kept = null;
        long first = ptsUs, latency = 0;
        objects = 0;
        for (int p = 0; p < u.count && !u.unsupported && !rejected; p++) {
            int n = lib.process(base + u.parts[p * 2], u.parts[p * 2 + 1], ptsUs + frames * 1_000_000L / RATE, restart, info);
            restart = resetNext = false;
            if (n == -1) { failure = FATAL; return -1; }   // wrong buffers: the next packet would fare no better
            if (n < 0) { rejected = resetNext = true; break; }
            if (n == 0) continue;
            if (frames == 0) first = info[0];
            latency = info[1];
            objects = Math.max(objects, (int) info[2]);
            if (info[4] >= 32767) clippedPackets++;
            if (!whole) {
                int had = frames * 4;
                kept = kept == null ? new byte[n * 4] : java.util.Arrays.copyOf(kept, had + n * 4);
                pcm.position(0);
                pcm.get(kept, had, n * 4);
            }
            frames += n;
        }
        if (restart) resetNext = true;            // no unit took it along
        Step s = returned(u, rejected, frames);
        if (s == null) return -1;
        if (frames == 0) return 0;
        if (s.silence > 0 && kept == null) {
            kept = new byte[frames * 4];
            pcm.position(0);
            pcm.get(kept);
        }
        int total = frames + s.silence;
        if (total * 4 > pcm.capacity()) { failure = FATAL; return -1; }
        if (kept != null) {
            pcm.position(0);
            for (int i = 0; i < s.silence; i++) pcm.putInt(0);
            pcm.put(kept, 0, frames * 4);
            if (s.silence > 0) fadeIn(pcm, s.silence, Math.min(FADE, frames));
        }
        pcm.position(0);
        timeUs = first - Math.round((latency + s.early + s.silence) * 1_000_000.0 / RATE);
        if (first >= 0) timeUs = Math.max(0, timeUs);
        return total;
    }

    private static void fadeIn(ByteBuffer pcm, int from, int frames) {
        ByteBuffer b = pcm.duplicate().order(ByteOrder.nativeOrder());
        for (int i = 0; i < frames * 2; i++) {
            int at = from * 4 + i * 2;
            b.putShort(at, (short) (b.getShort(at) * (i / 2) / frames));
        }
    }

    /* ---------- objects ---------- */
    /** Objects seen from this decoder. Zero is a measurement, -1 is none yet. Never kept for another decoder. */
    static final class Evidence {
        private volatile boolean confirmed;
        private volatile int count = -1;
        void frame(int objects) {
            if (objects < 0) return;
            count = objects;
            if (objects > 0) confirmed = true;
        }
        /** A seek: the same track goes on, only the live count starts again. */
        void seek() { count = -1; }
        boolean confirmed() { return confirmed; }
        int count() { return count; }
    }
}
