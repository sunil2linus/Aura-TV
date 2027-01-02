package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.DataReader;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.ParsableByteArray;
import androidx.media3.extractor.ExtractorOutput;
import androidx.media3.extractor.SeekMap;
import androidx.media3.extractor.TrackOutput;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/** Host JVM checks: only tracks with Atmos objects go to the headphone renderer, and only our pack installs. */
public final class AtmosTracksChecks {
    private static int passed = 0;
    private static void check(boolean ok, String label) {
        if (!ok) throw new AssertionError("FAIL: " + label);
        passed++;
    }

    /* A 5.1 E-AC-3 frame header written bit by bit */
    private static byte[] eac3(int type, boolean mixing, boolean info, int extension, int size) {
        StringBuilder b = new StringBuilder();
        bits(b, 0x0B77, 16); bits(b, type, 2); bits(b, 0, 3); bits(b, size / 2 - 1, 11);
        bits(b, 0, 2); bits(b, 3, 2); bits(b, 7, 3); bits(b, 1, 1); bits(b, 16, 5);   // 48 kHz, 6 blocks, 3/2 + LFE
        bits(b, 27, 5); bits(b, 1, 1); bits(b, 9, 8);
        if (type == 1) bits(b, 0, 1);
        bits(b, mixing ? 1 : 0, 1);
        if (mixing) {
            bits(b, 1, 2); bits(b, 9, 6); bits(b, 9, 6); bits(b, 1, 1); bits(b, 3, 5);
            if (type == 0) { bits(b, 0, 1); bits(b, 0, 1); bits(b, 3, 2); bits(b, 1, 5); bits(b, 0xFFFFFF, 24); bits(b, 0, 1); }
        }
        bits(b, info ? 1 : 0, 1);
        if (info) { bits(b, 0, 5); bits(b, 0, 2); bits(b, 0, 1); bits(b, 0, 1); }
        if (extension >= 0) { bits(b, 1, 1); bits(b, 1, 6); bits(b, extension, 8); bits(b, 16, 8); }
        else bits(b, 0, 1);
        byte[] out = new byte[size];
        for (int i = 0; i < b.length(); i++) if (b.charAt(i) == '1') out[i >> 3] |= (byte) (128 >> (i & 7));
        return out;
    }
    private static void bits(StringBuilder b, int v, int n) { for (n--; n >= 0; n--) b.append((v >> n) & 1); }

    private static byte[] trueHd(int substreams, int info) {
        byte[] d = new byte[64];
        int[] head = { 0x30, 0xB3, 0xFF, 0xD8, 0xF8, 0x72, 0x6F, 0xBA, 0, 0x17, 0x80, 0x4F, 0xB7, 0x52, 0x10, 0, 0, 0, 0x84, 0x3F, substreams << 4, info };
        for (int i = 0; i < head.length; i++) d[i] = (byte) head[i];
        return d;
    }
    private static byte[] join(byte[] a, byte[] b) {
        byte[] out = Arrays.copyOf(a, a.length + b.length);
        System.arraycopy(b, 0, out, a.length, b.length);
        return out;
    }

    private static final class Sink implements TrackOutput {
        final List<Format> formats = new ArrayList<>();
        final ByteArrayOutputStream data = new ByteArrayOutputStream();
        int samples, early;
        final List<byte[]> taken = new ArrayList<>();
        final List<Long> times = new ArrayList<>();
        @Override public void format(Format f) { formats.add(f); }
        @Override public int sampleData(DataReader in, int n, boolean end, int part) throws IOException {
            byte[] b = new byte[n];
            int got = in.read(b, 0, n);
            if (got > 0) data.write(b, 0, got);
            return got;
        }
        @Override public void sampleData(ParsableByteArray p, int n, int part) {
            byte[] b = new byte[n];
            p.readBytes(b, 0, n);
            data.write(b, 0, n);
        }
        @Override public void sampleMetadata(long t, int flags, int size, int offset, CryptoData c) {
            if (formats.isEmpty()) early++;
            samples++;
            byte[] all = data.toByteArray();          // the bytes the player would read for this sample
            taken.add(Arrays.copyOfRange(all, all.length - offset - size, all.length - offset));
            times.add(t);
        }
    }
    private static final class Sinks implements ExtractorOutput {
        final Map<Integer, Sink> all = new HashMap<>();
        @Override public TrackOutput track(int id, int type) { return all.computeIfAbsent(id, k -> new Sink()); }
        @Override public void endTracks() {}
        @Override public void seekMap(SeekMap m) {}
    }
    private static Format mime(String m) { return new Format.Builder().setSampleMimeType(m).setSampleRate(48000).build(); }

    /* Feeds samples until the track is announced. Returns how many that took, or -1. */
    private static int announcedAfter(String mimeType, byte[][] samples, long stepUs, int expected, boolean objects) {
        Sinks sinks = new Sinks();
        AtmosTracks.Output out = new AtmosTracks.Output(sinks);
        TrackOutput t = out.track(1, C.TRACK_TYPE_AUDIO);
        t.format(mime(mimeType));
        Sink s = sinks.all.get(1);
        int after = -1;
        for (int i = 0; i < samples.length; i++) {
            t.sampleData(new ParsableByteArray(samples[i].clone()), samples[i].length, TrackOutput.SAMPLE_DATA_PART_MAIN);
            t.sampleMetadata(i * stepUs, C.BUFFER_FLAG_KEY_FRAME, samples[i].length, 0, null);
            if (after < 0 && !s.formats.isEmpty()) after = i + 1;
        }
        out.release();
        check(s.formats.size() == 1 && s.early == 0 && s.samples == samples.length, "every sample, after one format");
        check(AtmosTracks.hasObjects(s.formats.get(0)) == objects, "objects " + objects);
        for (int i = 0; i < samples.length; i++)
            check(Arrays.equals(s.taken.get(i), samples[i]) && s.times.get(i) == i * stepUs, "sample " + i + " keeps its bytes and time");
        check(after == expected, "announced after " + after + ", expected " + expected);
        return after;
    }
    private static byte[][] times(int n, byte[] sample) {
        byte[][] out = new byte[n][];
        Arrays.fill(out, sample);
        return out;
    }

    private static Sink play(String mimeType, byte[] sample) throws IOException {
        Sinks sinks = new Sinks();
        TrackOutput t = new AtmosTracks.Output(sinks).track(1, C.TRACK_TYPE_AUDIO);
        t.format(mime(mimeType));
        check(sinks.all.get(1).formats.isEmpty() == !MimeTypes.AUDIO_AC3.equals(mimeType), "format waits for the first sample only if unclear");
        ByteArrayInputStream in = new ByteArrayInputStream(sample);
        DataReader reader = (b, at, n) -> { int got = in.read(b, at, Math.min(n, 700)); return got < 0 ? C.RESULT_END_OF_INPUT : got; };
        int left = sample.length;
        while (left > 0) left -= t.sampleData(reader, left, false);
        t.sampleMetadata(0, C.BUFFER_FLAG_KEY_FRAME, sample.length, 0, null);
        Sink s = sinks.all.get(1);
        for (int i = 1; i < AtmosTracks.PLAIN_FRAMES && s.formats.isEmpty(); i++) {
            t.sampleData(new ParsableByteArray(sample.clone()), sample.length, TrackOutput.SAMPLE_DATA_PART_MAIN);
            t.sampleMetadata(i, C.BUFFER_FLAG_KEY_FRAME, sample.length, 0, null);
            if (s.formats.isEmpty()) continue;
            byte[] all = new byte[0];
            for (int k = 0; k <= i; k++) all = join(all, sample);
            check(s.formats.size() == 1 && s.early == 0 && Arrays.equals(s.data.toByteArray(), all), "plain track, samples unchanged");
            return s;
        }
        check(s.formats.size() == 1 && s.early == 0 && s.samples == 1, "one format, before the sample");
        check(Arrays.equals(s.data.toByteArray(), sample), "samples pass unchanged");
        return s;
    }

    public static void main(String[] args) throws Exception {
        for (boolean mixing : new boolean[] { false, true }) for (boolean info : new boolean[] { false, true }) {
            byte[] plain = eac3(0, mixing, info, -1, 1536), atmos = eac3(0, mixing, info, 1, 1536), other = eac3(0, mixing, info, 2, 1536);
            check(!AtmosTracks.eac3Objects(plain, plain.length), "plain Dolby Digital Plus");
            check(!AtmosTracks.eac3Objects(other, other.length), "other additional information");
            check(AtmosTracks.eac3Objects(atmos, atmos.length), "Dolby Digital Plus with objects");
        }
        byte[] two = join(eac3(0, false, true, -1, 1536), eac3(1, true, false, 1, 512));
        check(AtmosTracks.eac3Objects(two, two.length), "objects announced by the dependent frame");
        check(!AtmosTracks.eac3Objects(two, 1540), "a cut frame is not Atmos");
        check(!AtmosTracks.eac3Objects(new byte[64], 64), "not E-AC-3");
        check(AtmosTracks.trueHdObjects(trueHd(4, 0x8C), 64), "TrueHD with a 16-channel presentation");
        check(!AtmosTracks.trueHdObjects(trueHd(3, 0x3C), 64), "TrueHD 7.1 without objects");
        check(!AtmosTracks.trueHdObjects(trueHd(4, 0x3C), 64), "four substreams, no objects");

        byte[] atmos = eac3(0, true, true, 1, 1536), plain = eac3(0, true, true, -1, 1536);
        check(AtmosTracks.hasObjects(play(MimeTypes.AUDIO_E_AC3, atmos).formats.get(0)), "E-AC-3 Atmos goes to the renderer");
        Format p = play(MimeTypes.AUDIO_E_AC3, plain).formats.get(0);
        check(!ObjectAudioRenderer.eligibleTrack(p.buildUpon().setLabel("Atmos").build()), "Plain DD+ label cannot enable Aura Atmos");
        check(!ObjectAudioRenderer.eligibleTrack(mime(MimeTypes.AUDIO_TRUEHD)), "Plain TrueHD cannot enable Aura Atmos");
        check(ObjectAudioRenderer.eligibleTrack(mime(MimeTypes.AUDIO_E_AC3_JOC)), "DD+ JOC eligible");
        check(!ObjectAudioRenderer.eligibleTrack(mime(MimeTypes.AUDIO_E_AC3_JOC).buildUpon().setSampleRate(44100).build()), "Unsupported sample rate excluded");
        check(!AtmosTracks.hasObjects(p) && MimeTypes.AUDIO_E_AC3.equals(p.sampleMimeType), "plain E-AC-3 keeps its decoder");
        check(AtmosTracks.hasObjects(play(MimeTypes.AUDIO_TRUEHD, trueHd(4, 0x8C)).formats.get(0)), "TrueHD Atmos goes to the renderer");
        check(!AtmosTracks.hasObjects(play(MimeTypes.AUDIO_TRUEHD, trueHd(3, 0x3C)).formats.get(0)), "plain TrueHD keeps its decoder");
        play(MimeTypes.AUDIO_AC3, new byte[100]);

        // Damaged starts: the next clear sample answers, and the wait has an end
        String ec3 = MimeTypes.AUDIO_E_AC3, thd = MimeTypes.AUDIO_TRUEHD;
        byte[] broken = new byte[1536], yes = trueHd(4, 0x8C), no = trueHd(3, 0x3C);
        announcedAfter(ec3, new byte[][] { broken, plain, atmos, plain }, 32000, 3, true);
        announcedAfter(ec3, times(6, plain), 32000, AtmosTracks.PLAIN_FRAMES, false);
        announcedAfter(ec3, times(40, broken), 10000, AtmosTracks.MAX_UNITS, false);
        announcedAfter(ec3, times(40, broken), 250000, 5, false);                    // one second of the track
        announcedAfter(thd, new byte[][] { new byte[64], yes, yes }, 13333, 2, true);
        announcedAfter(thd, new byte[][] { new byte[64], no, yes }, 13333, 2, false); // one good major sync is an answer
        announcedAfter(thd, times(20, new byte[60000]), 13333, 9, false);             // 512 KiB
        announcedAfter(ec3, times(2, plain), 32000, -1, false);                       // a short file: announced at its end

        Sinks sinks = new Sinks();                     // a silent track must not hold up the start
        AtmosTracks.Output out = new AtmosTracks.Output(sinks);
        TrackOutput silent = out.track(1, C.TRACK_TYPE_AUDIO), video = out.track(2, C.TRACK_TYPE_VIDEO);
        silent.format(mime(MimeTypes.AUDIO_E_AC3));
        video.format(mime(MimeTypes.VIDEO_H265));
        for (int i = 0; i < 2000; i++) video.sampleMetadata(i, 0, 0, 0, null);
        check(sinks.all.get(1).formats.size() == 1 && !AtmosTracks.hasObjects(sinks.all.get(1).formats.get(0)), "silent track announced as it is");

        String url = ObjectAudioPack.URL;
        check(ObjectAudioPack.allowedUrl(url, false) && !ObjectAudioPack.allowedUrl(url + "x", false), "only the pack's own address");
        check(ObjectAudioPack.allowedUrl("https://release-assets.githubusercontent.com/a?b=c", true), "GitHub's file server");
        for (String bad : new String[] { "http://release-assets.githubusercontent.com/a", "https://example.com/a",
                "https://github.com/other/repo/releases/a", "https://release-assets.githubusercontent.com@example.com/a" })
            check(!ObjectAudioPack.allowedUrl(bad, true), "refused redirect " + bad);

        File root = Files.createTempDirectory("pack").toFile().getCanonicalFile();
        ByteArrayOutputStream zip = new ByteArrayOutputStream();
        try (java.util.zip.ZipOutputStream z = new java.util.zip.ZipOutputStream(zip)) {
            z.putNextEntry(new java.util.zip.ZipEntry("../liborender.so"));
            z.write(1);
        }
        boolean refused = false;
        try { ObjectAudioPack.install(root, new ByteArrayInputStream(zip.toByteArray())); }
        catch (ObjectAudioPack.InvalidPack e) { refused = true; }
        check(refused && root.list().length == 0, "another ZIP is refused and leaves nothing behind");
        if (args.length > 0) {                         // the published pack itself
            File dir = ObjectAudioPack.install(root, new java.io.FileInputStream(args[0]));
            ObjectAudioPack.verify(dir);
            check(dir.list().length == 4, "the real pack installs");
            check(ObjectAudioPack.install(root, new java.io.FileInputStream(args[0])).equals(dir), "installing again keeps it");
            for (File f : dir.listFiles()) f.delete();
            dir.delete();
        }
        refused = false;
        try { StudioRoom.save(root, new ByteArrayInputStream(new byte[StudioRoom.BYTES])); }
        catch (ObjectAudioPack.InvalidPack e) { refused = true; }
        check(refused && root.list().length == 0, "another room file is refused and leaves nothing behind");
        root.delete();
        System.out.println(passed + " Atmos track and headphone pack checks passed");
    }
}
