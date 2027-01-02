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
   renderer used to take plain Dolby Digital Plus and TrueHD too. Here each such track is announced with the
   start of its first sample read: with objects, E-AC-3 becomes Media3's own E_AC3_JOC and TrueHD gets the
   codecs string TRUEHD_ATMOS. The samples go through unchanged. Used only while the renderer may be. */
@UnstableApi
final class AtmosTracks implements ExtractorsFactory {
    static final String TRUEHD_ATMOS = "truehd-atmos";
    private static final int HEAD = 8192;             // an E-AC-3 frame is 4096 bytes at most, a pair of them fits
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
    static Format marked(Format f, byte[] head, int length) {
        if (MimeTypes.AUDIO_E_AC3.equals(f.sampleMimeType))
            return eac3Objects(head, length) ? f.buildUpon().setSampleMimeType(MimeTypes.AUDIO_E_AC3_JOC).build() : f;
        return trueHdObjects(head, length) ? f.buildUpon().setCodecs(TRUEHD_ATMOS).build() : f;
    }

    /* TrueHD: a fourth substream holding a 16-channel presentation, in the major sync (as FFmpeg tells it) */
    static boolean trueHdObjects(byte[] d, int length) {
        for (int i = 4; i + 18 <= length; i++) {
            if ((d[i] & 255) == 0xF8 && (d[i + 1] & 255) == 0x72 && (d[i + 2] & 255) == 0x6F && (d[i + 3] & 255) == 0xBA
                    && (d[i + 8] & 255) == 0xB7 && (d[i + 9] & 255) == 0x52)
                return (d[i + 16] & 255) >> 4 == 4 && (d[i + 17] & 128) != 0;
        }
        return false;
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
        @Override public com.google.common.collect.ImmutableList<SniffFailure> getSniffFailureDetails() { return file.getSniffFailureDetails(); }
        @Override public void init(ExtractorOutput to) { output = new Output(to); file.init(output); }
        @Override public int read(ExtractorInput in, PositionHolder seek) throws IOException {
            int result = file.read(in, seek);
            if (result == RESULT_END_OF_INPUT && output != null) output.release();
            return result;
        }
        @Override public void seek(long position, long timeUs) {
            if (output != null) for (Track t : output.waiting) t.length = 0;   // the sample begun is dropped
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
        Track(Output owner, TrackOutput to) { this.owner = owner; this.to = to; }

        @Override public void format(Format f) {
            if (!unclear(f)) { drop(); to.format(f); return; }
            held = f;
            if (head == null) { head = new byte[HEAD]; length = 0; owner.waiting.add(this); }
        }
        private void drop() { held = null; head = null; owner.waiting.remove(this); }
        void announce() {
            if (held == null) return;
            Format f = marked(held, head, length);
            drop();
            to.format(f);
        }
        private void keep(byte[] data, int at, int n) {
            int take = Math.min(n, HEAD - length);
            if (take > 0) { System.arraycopy(data, at, head, length, take); length += take; }
        }
        @Override public int sampleData(DataReader in, int n, boolean endAllowed, int part) throws IOException {
            if (held == null || part != SAMPLE_DATA_PART_MAIN || length >= HEAD) return to.sampleData(in, n, endAllowed, part);
            byte[] piece = new byte[Math.min(n, HEAD)];
            int got = in.read(piece, 0, piece.length);
            if (got == C.RESULT_END_OF_INPUT) {
                if (endAllowed) return got;
                throw new EOFException();
            }
            keep(piece, 0, got);
            to.sampleData(new ParsableByteArray(piece, got), got, part);
            return got;
        }
        @Override public void sampleData(ParsableByteArray data, int n, int part) {
            if (held != null && part == SAMPLE_DATA_PART_MAIN) keep(data.getData(), data.getPosition(), n);
            to.sampleData(data, n, part);
        }
        @Override public void sampleMetadata(long timeUs, int flags, int size, int offset, CryptoData crypto) {
            if (held != null) announce();
            else owner.sampleSeen();
            to.sampleMetadata(timeUs, flags, size, offset, crypto);
        }
    }
}
