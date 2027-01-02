package com.knikt.apltv;

import android.net.Uri;

import androidx.media3.common.C;
import androidx.media3.common.DataReader;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.ParsableByteArray;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.extractor.Extractor;
import androidx.media3.extractor.ExtractorInput;
import androidx.media3.extractor.ExtractorOutput;
import androidx.media3.extractor.ExtractorsFactory;
import androidx.media3.extractor.PositionHolder;
import androidx.media3.extractor.SeekMap;
import androidx.media3.extractor.SniffFailure;
import androidx.media3.extractor.TrackOutput;
import androidx.media3.extractor.text.SubtitleParser;

import java.io.EOFException;
import java.io.IOException;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/* Which Dolby tracks really carry Atmos objects. An MKV only says "E-AC-3" or "TrueHD", so the headphone
   renderer used to take plain Dolby Digital Plus and TrueHD too. Here each such track is announced once
   the first samples read answer that (one is enough, unless it is damaged): with objects, E-AC-3 becomes Media3's own E_AC3_JOC and TrueHD gets the
   codecs string TRUEHD_ATMOS. The samples go through unchanged. Used only while the renderer may be. */
@UnstableApi
final class AtmosTracks implements ExtractorsFactory {
    static final String TRUEHD_ATMOS = "truehd-atmos";
    private static final int HEAD = 8192;             // an E-AC-3 frame is 4096 bytes at most, a pair of them fits
    /* How long a track may wait for a clear answer. TrueHD gives one in its first major sync. Every DD+ Atmos frame
       carries the mark, so a few good frames without it answer no, and a start on plain DD+ loses 0.1 s of reading. */
    static final int MAX_UNITS = 32, MAX_BYTES = 512 * 1024, PLAIN_FRAMES = 4;
    static final long MAX_TIME_US = 1_000_000;
    private static final int MAX_OTHER_SAMPLES = 1500;  // a track still silent by then is announced as it is

    static boolean hasObjects(Format f) {
        return f != null && (MimeTypes.AUDIO_E_AC3_JOC.equals(f.sampleMimeType)
            || (MimeTypes.AUDIO_TRUEHD.equals(f.sampleMimeType) && TRUEHD_ATMOS.equals(f.codecs)));
    }

    private static boolean unclear(Format f) {
        return f != null && (MimeTypes.AUDIO_E_AC3.equals(f.sampleMimeType)
            || (MimeTypes.AUDIO_TRUEHD.equals(f.sampleMimeType) && !TRUEHD_ATMOS.equals(f.codecs)));
    }

    /* ---------- the bitstream ---------- */
    private static Format marked(Format f) {
        return MimeTypes.AUDIO_E_AC3.equals(f.sampleMimeType)
            ? f.buildUpon().setSampleMimeType(MimeTypes.AUDIO_E_AC3_JOC).build()
            : f.buildUpon().setCodecs(TRUEHD_ATMOS).build();
    }

    /* One sample's answer: 1 objects, 0 a good unit without them, -1 nothing that can be read */
    static int evidence(boolean eac3, byte[] d, int length) {
        if (eac3) {
            if (eac3Objects(d, length)) return 1;
            return length > 5 && (d[0] & 255) == 0x0B && (d[1] & 255) == 0x77
                && length >= ((((d[2] & 7) << 8) | (d[3] & 255)) + 1) * 2 ? 0 : -1;
        }
        int sync = majorSync(d, length);
        return sync < 0 ? -1 : trueHdObjects(d, length) ? 1 : 0;
    }

    /* TrueHD: a fourth substream holding a 16-channel presentation, in the major sync (as FFmpeg tells it) */
    static boolean trueHdObjects(byte[] d, int length) {
        int i = majorSync(d, length);
        return i >= 0 && (d[i + 16] & 255) >> 4 == 4 && (d[i + 17] & 128) != 0;
    }
    private static int majorSync(byte[] d, int length) {
        for (int i = 4; i + 18 <= length; i++) {
            if ((d[i] & 255) == 0xF8 && (d[i + 1] & 255) == 0x72 && (d[i + 2] & 255) == 0x6F && (d[i + 3] & 255) == 0xBA
                    && (d[i + 8] & 255) == 0xB7 && (d[i + 9] & 255) == 0x52) return i;
        }
        return -1;
    }

    /* E-AC-3: the "extension type A" of ETSI TS 103 420 in the frame's additional information */
    static boolean eac3Objects(byte[] d, int length) {
        int at = 0;
        while (at + 6 <= length) {
            if ((d[at] & 255) != 0x0B || (d[at + 1] & 255) != 0x77) return false;
            int size = ((((d[at + 2] & 7) << 8) | (d[at + 3] & 255)) + 1) * 2;
            int bsid = (d[at + 5] & 255) >> 3;
            if (bsid <= 10) return false;            // plain AC-3
            try { if (frameObjects(new Bits(d, at + 2, Math.min(length, at + size)))) return true; }
            catch (IndexOutOfBoundsException cut) { return false; }
            at += size;                              // 7.1 has a second, dependent frame
        }
        return false;
    }

    private static boolean frameObjects(Bits b) {
        int type = b.read(2);
        b.read(3 + 11);
        int fscod = b.read(2), blocks;
        if (fscod == 3) { b.read(2); blocks = 6; }
        else blocks = new int[] { 1, 2, 3, 6 }[b.read(2)];
        int acmod = b.read(3);
        boolean lfe = b.flag();
        b.read(5);
        int programs = acmod == 0 ? 2 : 1;
        for (int i = 0; i < programs; i++) { b.read(5); if (b.flag()) b.read(8); }
        if (type == 1 && b.flag()) b.read(16);
        if (b.flag()) {                              // mixing metadata
            if (acmod > 2) b.read(2);
            if ((acmod & 1) != 0 && acmod > 2) b.read(6);
            if ((acmod & 4) != 0) b.read(6);
            if (lfe && b.flag()) b.read(5);
            if (type == 0) {
                for (int i = 0; i < programs; i++) if (b.flag()) b.read(6);
                if (b.flag()) b.read(6);
                int mix = b.read(2);
                if (mix == 1) b.read(5);
                else if (mix == 2) b.read(12);
                else if (mix == 3) {
                    int bytes = b.read(5) + 2;
                    int start = b.at;
                    b.at = start + bytes * 8;        // everything up to there is the mixing data itself
                }
                if (acmod < 2) for (int i = 0; i < programs; i++) if (b.flag()) b.read(14);
                if (b.flag()) {
                    if (blocks == 1) b.read(5);
                    else for (int i = 0; i < blocks; i++) if (b.flag()) b.read(5);
                }
            }
        }
        if (b.flag()) {                              // informational metadata
            b.read(5);
            if (acmod == 2) b.read(4);
            if (acmod >= 6) b.read(2);
            for (int i = 0; i < programs; i++) if (b.flag()) b.read(8);
            if (fscod < 3) b.read(1);
        }
        if (type == 0 && blocks != 6) b.read(1);
        if (type == 2 && (blocks == 6 || b.flag())) b.read(6);
        if (!b.flag()) return false;                 // additional information
        b.read(6);
        return (b.read(8) & 1) != 0;
    }

    private static final class Bits {
        private final byte[] d;
        private final int end;
        int at;
        Bits(byte[] d, int from, int to) { this.d = d; at = from * 8; end = to * 8; }
        int read(int n) {
            if (at + n > end) throw new IndexOutOfBoundsException();
            int v = 0;
            for (; n > 0; n--, at++) v = (v << 1) | ((d[at >> 3] >> (7 - (at & 7))) & 1);
            return v;
        }
        boolean flag() { return read(1) == 1; }
    }

    /* ---------- between the file reader and the player ---------- */
    private final ExtractorsFactory files;
    AtmosTracks(ExtractorsFactory files) { this.files = files; }

    private static Extractor[] wrap(Extractor[] all) {
        Extractor[] out = new Extractor[all.length];
        for (int i = 0; i < all.length; i++) out[i] = new Reader(all[i]);
        return out;
    }
    @Override public Extractor[] createExtractors() { return wrap(files.createExtractors()); }
    @Override public Extractor[] createExtractors(Uri uri, Map<String, List<String>> headers) { return wrap(files.createExtractors(uri, headers)); }
    @Override public ExtractorsFactory setSubtitleParserFactory(SubtitleParser.Factory f) { files.setSubtitleParserFactory(f); return this; }
    @SuppressWarnings("deprecation")
    @Override public ExtractorsFactory experimentalSetTextTrackTranscodingEnabled(boolean on) { files.experimentalSetTextTrackTranscodingEnabled(on); return this; }

    private static final class Reader implements Extractor {
        private final Extractor file;
        private Output output;
        Reader(Extractor file) { this.file = file; }
        @Override public boolean sniff(ExtractorInput in) throws IOException { return file.sniff(in); }
        @Override public List<SniffFailure> getSniffFailureDetails() { return file.getSniffFailureDetails(); }
        @Override public void init(ExtractorOutput to) { output = new Output(to); file.init(output); }
        @Override public int read(ExtractorInput in, PositionHolder seek) throws IOException {
            int result = file.read(in, seek);
            if (result == RESULT_END_OF_INPUT && output != null) output.release();
            return result;
        }
        @Override public void seek(long position, long timeUs) {
            if (output != null) for (Track t : output.waiting) t.restart();   // what was read so far is dropped
            file.seek(position, timeUs);
        }
        @Override public void release() { file.release(); }
        @Override public Extractor getUnderlyingImplementation() { return file.getUnderlyingImplementation(); }
    }

    static final class Output implements ExtractorOutput {
        private final ExtractorOutput to;
        private final List<Track> waiting = new ArrayList<>();
        private final Map<Integer, Track> tracks = new HashMap<>();
        private int samples;
        Output(ExtractorOutput to) { this.to = to; }
        @Override public TrackOutput track(int id, int type) {
            Track t = tracks.get(id);
            if (t == null) tracks.put(id, t = new Track(this, to.track(id, type)));
            return t;
        }
        @Override public void endTracks() { to.endTracks(); }
        @Override public void seekMap(SeekMap map) { to.seekMap(map); }
        void sampleSeen() {
            if (!waiting.isEmpty() && ++samples >= MAX_OTHER_SAMPLES) release();
        }
        // The player waits for every track's format, so none may stay unannounced
        void release() {
            for (Track t : new ArrayList<>(waiting)) t.announce();
        }
    }

    static final class Track implements TrackOutput {
        private final Output owner;
        private final TrackOutput to;
        private Format held;
        private byte[] head;
        private int length;
        /* The player takes no sample before its track's format. Their bytes pass at once; what describes them waits:
           time, flags, size and where each ends, counted in the bytes written. */
        private final List<long[]> samples = new ArrayList<>();
        private final List<CryptoData> keys = new ArrayList<>();
        private long written, seenBytes;
        private int plain;
        Track(Output owner, TrackOutput to) { this.owner = owner; this.to = to; }

        @Override public void format(Format f) {
            if (!unclear(f)) {
                if (held != null) { held = f; announce(false); }
                else to.format(f);
                return;
            }
            held = f;
            if (head == null) { head = new byte[HEAD]; restart(); owner.waiting.add(this); }
        }
        void restart() { length = plain = 0; seenBytes = 0; samples.clear(); keys.clear(); }
        void announce() { announce(false); }
        private void announce(boolean objects) {
            if (held == null) return;
            to.format(objects ? marked(held) : held);
            held = null;
            head = null;
            owner.waiting.remove(this);
            for (int i = 0; i < samples.size(); i++) {
                long[] s = samples.get(i);
                to.sampleMetadata(s[0], (int) s[1], (int) s[2], (int) (written - s[3]), keys.get(i));
            }
            samples.clear();
            keys.clear();
        }
        private void keep(byte[] data, int at, int n) {
            int take = Math.min(n, HEAD - length);
            if (take > 0) { System.arraycopy(data, at, head, length, take); length += take; }
        }
        @Override public int sampleData(DataReader in, int n, boolean endAllowed, int part) throws IOException {
            if (held == null || part != SAMPLE_DATA_PART_MAIN || length >= HEAD) {
                int got = to.sampleData(in, n, endAllowed, part);
                if (got > 0) written += got;
                return got;
            }
            byte[] piece = new byte[Math.min(n, HEAD)];
            int got = in.read(piece, 0, piece.length);
            if (got == C.RESULT_END_OF_INPUT) {
                if (endAllowed) return got;
                throw new EOFException();
            }
            keep(piece, 0, got);
            written += got;
            to.sampleData(new ParsableByteArray(piece, got), got, part);
            return got;
        }
        @Override public void sampleData(ParsableByteArray data, int n, int part) {
            if (held != null && part == SAMPLE_DATA_PART_MAIN) keep(data.getData(), data.getPosition(), n);
            written += n;
            to.sampleData(data, n, part);
        }
        @Override public void sampleMetadata(long timeUs, int flags, int size, int offset, CryptoData crypto) {
            if (held == null) {
                owner.sampleSeen();
                to.sampleMetadata(timeUs, flags, size, offset, crypto);
                return;
            }
            samples.add(new long[] { timeUs, flags, size, written - offset });
            keys.add(crypto);
            seenBytes += size;
            boolean eac3 = MimeTypes.AUDIO_E_AC3.equals(held.sampleMimeType);
            // bytes of the next sample can already be here: a cut frame would only look damaged
            int answer = evidence(eac3, head, length);
            length = 0;
            if (answer == 0) plain++;
            if (answer == 1) announce(true);
            else if (plain >= (eac3 ? PLAIN_FRAMES : 1) || samples.size() >= MAX_UNITS || seenBytes >= MAX_BYTES
                    || timeUs - samples.get(0)[0] >= MAX_TIME_US) announce(false);
        }
    }
}
