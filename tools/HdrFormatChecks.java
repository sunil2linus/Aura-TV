package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.Arrays;

/** HLG, VP9 and AV1 admission, film metadata and the order of signals in the graph. Host JVM, no decoder. */
public final class HdrFormatChecks {
    private static final int WIDE = C.COLOR_SPACE_BT2020, PQ = C.COLOR_TRANSFER_ST2084, HLG = C.COLOR_TRANSFER_HLG,
            SDR = C.COLOR_TRANSFER_SDR, UNSET = Format.NO_VALUE;
    private static final HdrPaths ALL = new HdrPaths(true, true, true, true);
    private static int checks;

    private static void expect(boolean ok, String label) {
        checks++;
        if (!ok) throw new AssertionError(label);
    }
    private static byte[] sps(String color) { return HdrEvidenceChecks.sps(color); }
    private static Format video(String mime, String codecs, int space, int transfer, int depth, byte[]... csd) {
        return new Format.Builder().setSampleMimeType(mime).setCodecs(codecs).setWidth(1920).setHeight(1080)
                .setInitializationData(Arrays.asList(csd))
                .setColorInfo(space == UNSET && transfer == UNSET && depth == UNSET ? null : new ColorInfo.Builder()
                        .setColorSpace(space).setColorTransfer(transfer).setColorRange(C.COLOR_RANGE_LIMITED)
                        .setLumaBitdepth(depth).setChromaBitdepth(depth).build()).build();
    }
    private static void is(Format f, HdrPaths paths, boolean convert, HdrEvidence.Signal signal, String code, String label) {
        HdrEvidence e = HdrEvidence.inspect(f, paths);
        expect(e.convert == convert && e.signal == signal && e.code.equals(code),
                label + ": " + e.convert + " " + e.signal + " " + e.code + " (" + e.reason + ")");
        expect(!e.isHdr() || !SdrOutput.isEnhanceableSdr(f, e), label + ": HDR is never enhanced as SDR");
    }

    private static void hevc() {
        String h = MimeTypes.VIDEO_H265, dv = MimeTypes.VIDEO_DOLBY_VISION;
        byte[] pq = sps("848804"), hlg = sps("848904"), sdr = sps("808080");
        HdrEvidence.Signal none = HdrEvidence.Signal.UNKNOWN, isPq = HdrEvidence.Signal.PQ, isHlg = HdrEvidence.Signal.HLG;
        HdrPaths onlyHlg = HdrPaths.parse("hlg");
        for (HdrPaths p : new HdrPaths[] {HdrPaths.NONE, ALL})
            is(video(h, null, WIDE, PQ, 10), p, true, isPq, "pq", "HDR10 needs no switch");
        is(video(h, null, WIDE, HLG, 10), HdrPaths.NONE, false, isHlg, "off_hlg", "HLG off");
        is(video(h, null, WIDE, HLG, 10), onlyHlg, true, isHlg, "hlg", "HLG in the container");
        is(video(h, null, WIDE, HLG, 10, hlg), onlyHlg, true, isHlg, "hlg", "HLG in both");
        is(video(h, null, UNSET, UNSET, UNSET, hlg), onlyHlg, true, isHlg, "hlg", "HLG in the bitstream");
        is(video(h, null, WIDE, HLG, 10, pq), onlyHlg, false, none, "conflict", "container HLG, bitstream PQ");
        is(video(h, null, WIDE, HLG, 10, sdr), onlyHlg, false, none, "conflict", "container HLG, bitstream SDR");
        is(video(h, null, UNSET, UNSET, UNSET, pq, hlg), onlyHlg, false, none, "conflict", "two signals");
        is(video(h, null, C.COLOR_SPACE_BT709, HLG, 10), onlyHlg, false, none, "conflict", "HLG on BT.709");
        is(video(h, null, WIDE, SDR, 10), ALL, false, none, "conflict", "10-bit BT.2020 SDR is no HDR");
        is(video(h, null, C.COLOR_SPACE_BT709, SDR, 10), ALL, false, HdrEvidence.Signal.SDR, "sdr", "10-bit SDR");
        is(video(h, null, WIDE, UNSET, 10), ALL, false, none, "missing", "BT.2020 in 10 bits alone proves nothing");
        is(video(dv, "dvhe.08.06", WIDE, HLG, 10), onlyHlg, true, isHlg, "hlg", "P8 on HLG");
        is(video(dv, "dvhe.08.06", UNSET, UNSET, UNSET, hlg), onlyHlg, true, isHlg, "hlg", "P8 on HLG by its bitstream");
        is(video(dv, "dvhe.08.06", WIDE, HLG, 10), HdrPaths.NONE, false, isHlg, "off_hlg", "P8 on HLG, off");
        is(video(dv, "dvhe.08.06", WIDE, SDR, 10), ALL, false, none, "conflict", "P8 on SDR");
        is(video(dv, "dvhe.08.06", UNSET, UNSET, UNSET), ALL, false, none, "missing", "P8 without proof");
        is(video(dv, "dvhe.07.06", WIDE, HLG, 10), ALL, false, none, "conflict", "P7 never sits on HLG");
        is(video(dv, "dvhe.07.06", UNSET, UNSET, UNSET), ALL, true, isPq, "pq", "P7 base");
        is(video(dv, "dvhe.05.06", WIDE, PQ, 10), ALL, false, none, "dv_profile", "P5");
        is(video(dv, "dav1.10.06", WIDE, PQ, 10), ALL, false, none, "dv_profile", "Dolby Vision on AV1");

        HdrEvidence.Session s = new HdrEvidence.Session(onlyHlg);
        Format open = video(h, null, UNSET, UNSET, UNSET);
        ByteBuffer key = ByteBuffer.wrap(hlg);
        expect(s.sample(open, key) && key.position() == 0 && s.get(open).signal == isHlg && s.get(open).convert, "in-band HLG");
        s = new HdrEvidence.Session(onlyHlg);
        expect(s.confirm(open, WIDE, HLG, 2) && s.get(open).reason.equals("decoder HLG"), "decoder HLG");
        expect(s.contradicts(open, SDR) && s.contradicts(open, PQ) && !s.contradicts(open, HLG) && !s.contradicts(open, UNSET),
                "a decoder that hands over something else");
        s = new HdrEvidence.Session();
        expect(!s.confirm(open, WIDE, HLG, 2) && s.get(open).signal == isHlg && !s.confirm(open, C.COLOR_SPACE_BT709, SDR, 2)
                && !s.get(open).confirmedSdr, "known HLG stays native while it is off");
        Format hdr10 = video(h, null, WIDE, PQ, 10);
        expect(!s.contradicts(hdr10, SDR), "HDR10 keeps working with decoders that report loosely");
    }

    private static byte[] av1c(int profile, boolean high, boolean twelve) {
        return new byte[] {(byte) 0x81, (byte) (profile << 5 | 8), (byte) ((high ? 0x40 : 0) | (twelve ? 0x20 : 0) | 0x0c), 0};
    }

    private static void web() {
        HdrEvidence.Signal none = HdrEvidence.Signal.UNKNOWN, isPq = HdrEvidence.Signal.PQ, isHlg = HdrEvidence.Signal.HLG;
        for (String mime : new String[] {MimeTypes.VIDEO_VP9, MimeTypes.VIDEO_AV1}) {
            boolean vp9 = mime.equals(MimeTypes.VIDEO_VP9);
            String n = vp9 ? "VP9 " : "AV1 ", off = vp9 ? "off_vp9" : "off_av1", head = vp9 ? "vp09.02.51.10" : "av01.0.12M.10";
            String tail = vp9 ? ".01" : ".0.110";
            HdrPaths own = HdrPaths.parse(vp9 ? "vp9" : "av1"), other = HdrPaths.parse(vp9 ? "av1,hlg" : "vp9,hlg");
            HdrPaths both = HdrPaths.parse(vp9 ? "vp9,hlg" : "av1,hlg");
            is(video(mime, null, WIDE, PQ, 10), own, true, isPq, "pq", n + "PQ");
            is(video(mime, null, WIDE, PQ, UNSET), own, true, isPq, "pq", n + "PQ, depth not stated");
            is(video(mime, null, WIDE, PQ, 10), other, false, isPq, off, n + "has its own switch");
            is(video(mime, null, WIDE, HLG, 10), own, false, isHlg, "off_hlg", n + "HLG needs both");
            is(video(mime, null, WIDE, HLG, 10), HdrPaths.parse("hlg"), false, isHlg, off, n + "HLG needs both, codec off");
            is(video(mime, null, WIDE, HLG, 10), both, true, isHlg, "hlg", n + "HLG");
            is(video(mime, head + tail + ".09.16.09.0", UNSET, UNSET, UNSET), own, true, isPq, "pq", n + "codec string PQ");
            is(video(mime, head + tail + ".09.18.09.0", UNSET, UNSET, UNSET), both, true, isHlg, "hlg", n + "codec string HLG");
            is(video(mime, head + tail + ".09.16.09.0", UNSET, UNSET, UNSET), HdrPaths.NONE, false, isPq, off, n + "PQ is not enhanced as SDR");
            is(video(mime, head + tail + ".09.16.09.0", C.COLOR_SPACE_BT709, SDR, 10), own, false, none, "conflict", n + "sources disagree");
            is(video(mime, head + tail + ".09.16.09.0", WIDE, HLG, 10), both, false, none, "conflict", n + "PQ or HLG");
            is(video(mime, head + tail + ".09.16.14.0", UNSET, UNSET, UNSET), own, false, none, "profile", n + "ICtCp");
            is(video(mime, head + tail + ".09.16.xx.0", UNSET, UNSET, UNSET), own, false, none, "conflict", n + "broken codec string");
            is(video(mime, head.replace(".10", ".12"), WIDE, PQ, UNSET), own, false, none, "profile", n + "12 bits");
            is(video(mime, head.replace(".10", ".08"), WIDE, PQ, UNSET), own, false, none, "conflict", n + "8-bit HDR");
            is(video(mime, null, C.COLOR_SPACE_BT709, PQ, 10), own, false, none, "conflict", n + "PQ on BT.709");
            is(video(mime, null, WIDE, SDR, 10), own, false, none, "codec", n + "10-bit SDR");
            expect(SdrOutput.isEnhanceableSdr(video(mime, null, UNSET, UNSET, UNSET)), n + "without tags keeps its SDR picture controls");
            expect(!SdrOutput.isEnhanceableSdr(video(mime, head + tail + ".09.16.09.0", UNSET, UNSET, UNSET)), n + "HDR by codec string is not SDR");

            Format open = video(mime, null, UNSET, UNSET, UNSET);
            HdrEvidence.Session s = new HdrEvidence.Session(own);
            expect(s.get(open).canProbe && !s.needsSample(open) && !s.sample(open, ByteBuffer.wrap(sps("848804"))),
                    n + "never reaches the HEVC parser");
            expect(s.confirm(open, WIDE, PQ, 2) && s.get(open).convert, n + "decoder PQ");
            s = new HdrEvidence.Session(own);
            expect(s.confirm(open, C.COLOR_SPACE_BT709, SDR, 2) && SdrOutput.isEnhanceableSdr(open, s.get(open)), n + "decoder SDR");
            s = new HdrEvidence.Session(own);
            expect(!s.confirm(open, WIDE, HLG, 2) && s.get(open).code.equals("off_hlg"), n + "decoder HLG, HLG off");
            expect(s.contradicts(video(mime, null, WIDE, PQ, 10), SDR), n + "decoder converted it already");
        }
        HdrPaths av1 = HdrPaths.parse("av1"), vp9 = HdrPaths.parse("vp9");
        is(video(MimeTypes.VIDEO_AV1, null, WIDE, PQ, UNSET, av1c(0, true, false)), av1, true, isPq, "pq", "av1C Main 10");
        is(video(MimeTypes.VIDEO_AV1, null, WIDE, PQ, UNSET, av1c(1, true, false)), av1, false, none, "profile", "av1C High");
        is(video(MimeTypes.VIDEO_AV1, null, WIDE, PQ, UNSET, av1c(2, true, true)), av1, false, none, "profile", "av1C 12-bit");
        is(video(MimeTypes.VIDEO_AV1, null, WIDE, PQ, 10, av1c(0, false, false)), av1, false, none, "conflict", "av1C 8-bit against 10");
        is(video(MimeTypes.VIDEO_VP9, null, WIDE, PQ, UNSET, new byte[] {1, 1, 2, 2, 1, 51, 3, 1, 10, 4, 1, 1}), vp9, true, isPq, "pq", "VP9 private data");
        is(video(MimeTypes.VIDEO_VP9, null, WIDE, PQ, UNSET, new byte[] {1, 1, 3, 3, 1, 10}), vp9, false, none, "profile", "VP9 Profile 3");
        is(video(MimeTypes.VIDEO_AV1, null, WIDE, PQ, UNSET, new byte[] {(byte) 0x81}), av1, true, isPq, "pq", "short av1C is ignored");
        is(video(MimeTypes.VIDEO_H264, null, WIDE, PQ, 10), ALL, false, none, "codec", "H.264 has no path");
        Format locked = video(MimeTypes.VIDEO_AV1, null, WIDE, PQ, 10).buildUpon().setCryptoType(C.CRYPTO_TYPE_FRAMEWORK).build();
        is(locked, ALL, false, none, "protected", "protected");
    }

    private static byte[] film(int type, int master, int cll, int fall) {
        ByteBuffer b = ByteBuffer.allocate(25).order(ByteOrder.LITTLE_ENDIAN).put((byte) type);
        for (int v : new int[] {34000, 16000, 13250, 34500, 7500, 3000, 15635, 16450, master, 0, cll, fall}) b.putShort((short) v);
        return b.array();
    }
    private static void peak(byte[] data, float peak, String source, String label) {
        HdrMetadata m = HdrMetadata.parse(data);
        expect(m.peak() == peak && m.peakSource().equals(source), label + ": " + m.peak() + " " + m.peakSource());
    }

    private static void metadata() {
        peak(null, 10000, "default", "none");
        peak(new byte[24], 10000, "default", "truncated");
        peak(new byte[26], 10000, "default", "too long");
        peak(new byte[25], 10000, "default", "all zero");
        peak(film(1, 1000, 800, 100), 10000, "default", "unknown descriptor");
        peak(film(0, 4000, 1250, 400), 1250, "maxcll", "MaxCLL first");
        peak(film(0, 4000, 0, 0), 4000, "mastering", "mastering screen");
        peak(film(0, 4000, 1000, 200), 4000, "mastering", "Media3's own 1000/200 is no evidence");
        peak(film(0, 1000, 1000, 180), 1000, "maxcll", "a real 1000");
        peak(film(0, 4000, 300, 900), 4000, "mastering", "average above the peak");
        peak(film(0, 0, 0, 400), 10000, "default", "MaxFALL is never a peak");
        peak(film(0, 1000, 280, 90), 600, "maxcll", "lowest peak");
        peak(film(0, 1000, 50000, 90), 1000, "mastering", "unsigned, out of range");
        peak(film(0, 40000, 0, 0), 10000, "default", "mastering out of range");
        ByteBuffer big = ByteBuffer.wrap(film(0, 4000, 1250, 400)).order(ByteOrder.BIG_ENDIAN);
        expect(big.getShort(17) != 4000 && HdrMetadata.parse(big.array()).masterMax == 4000, "little endian");
        HdrMetadata whole = HdrMetadata.parse(film(0, 4000, 1250, 400));
        expect(whole.chromaticity[0] == 34000 && whole.chromaticity[7] == 16450 && whole.maxFall == 400, "fields stay apart");
        byte[] color = film(0, 4000, 1250, 400);
        color[1] = color[2] = 0;
        expect(HdrMetadata.parse(color).chromaticity == null && HdrMetadata.parse(color).maxCll == 1250, "bad color, good level");

        expect(HdrSignal.pq(whole, false).peak == 10000f && HdrSignal.pq(whole, true).peak == 1250f, "film data only when asked for");
        expect(HdrSignal.hlg().peak == 1000f, "HLG reference");
    }

    private static void timeline() {
        HdrSignal pq = HdrSignal.pq(HdrMetadata.NONE, false), hlg = HdrSignal.hlg(), sdr = HdrSignal.sdr(SdrPlan.Domain.BT709);
        HdrSignal.Timeline t = new HdrSignal.Timeline();
        expect(t.at(5) == null && t.begin(Long.MIN_VALUE, pq) && t.at(5) == pq, "first");
        expect(!t.begin(50, HdrSignal.pq(HdrMetadata.NONE, false)), "the same again changes nothing");
        // PQ, SDR and HLG in one player: frames still on their way keep their own meaning
        expect(t.begin(100, sdr) && t.begin(200, hlg), "two changes waiting");
        expect(t.at(60) == pq && t.at(99) == pq && t.at(100) == sdr && t.at(199) == sdr && t.at(200) == hlg && t.at(999) == hlg, "by timestamp");
        expect(t.begin(1000, pq), "back to PQ");
        t.flush();
        expect(t.at(3) == pq, "a seek keeps the last one");
        expect(t.begin(7, hlg) && t.at(7) == hlg, "a seek back into another format");
        expect(t.begin(2000, sdr) && t.at(3000) == sdr && t.last() == sdr, "skipped frames");
    }

    private static void paths() {
        HdrPaths p = HdrPaths.parse("hlg,av1,later");
        expect(p.hlg && p.av1 && !p.vp9 && !p.film, "known names only");
        expect(HdrPaths.parse(null).toString().isEmpty() && HdrPaths.parse("").toString().isEmpty(), "nothing");
        p = p.and(new HdrPaths(true, true, false, true));
        expect(p.hlg && !p.av1 && !p.vp9 && !p.film, "asked for and possible");
    }

    public static void main(String[] args) {
        hevc();
        web();
        metadata();
        timeline();
        paths();
        System.out.println("HdrFormatChecks passed (" + checks + " checks)");
    }
}
