package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.container.NalUnitUtil;

/** Per-player evidence. Never infer HDR from bit depth, filename, display or DV level. */
final class HdrEvidence {
    private static final int UNSET = Format.NO_VALUE;
    private static final int WIDE = C.COLOR_SPACE_BT2020, PQ = C.COLOR_TRANSFER_ST2084, HLG = C.COLOR_TRANSFER_HLG;
    private static final String MISSING = "missing color info";
    enum Signal { UNKNOWN, PQ, HLG, SDR }

    /** What the video is, and whether this playback converts it. The two differ while a path is switched off. */
    final Signal signal;
    final boolean convert, canProbe, confirmedSdr;
    /** Words for the log and Stream Info, and a stable name for the page to translate. */
    final String reason, code;
    final int range;
    private final int probes;
    private static final int PROBE_SDR = 1, PROBE_PQ = 2, PROBE_HLG = 4;

    private HdrEvidence(Signal signal, boolean convert, String why, String code, int range, int probes) {
        this.signal = signal;
        this.convert = convert;
        confirmedSdr = signal == Signal.SDR;
        reason = why;
        this.code = code;
        this.range = range;
        this.probes = probes;
        canProbe = probes != 0;
    }
    boolean isHdr() { return signal == Signal.PQ || signal == Signal.HLG; }
    /** HDR, or signs of it: never treat the picture as plain SDR. */
    boolean maybeHdr() { return isHdr() || canProbe || "conflict".equals(code) || "profile".equals(code); }

    /** HDR that is known. Off paths keep the native picture and say which switch it is. */
    private static HdrEvidence hdr(Format f, Signal signal, String why, int range, HdrPaths paths) {
        String off = MimeTypes.VIDEO_VP9.equals(f.sampleMimeType) && !paths.vp9 ? "off_vp9"
                : MimeTypes.VIDEO_AV1.equals(f.sampleMimeType) && !paths.av1 ? "off_av1"
                : signal == Signal.HLG && !paths.hlg ? "off_hlg" : "";
        return off.isEmpty() ? new HdrEvidence(signal, true, why, signal == Signal.HLG ? "hlg" : "pq", range, 0)
                : new HdrEvidence(signal, false, why + ", conversion " + off.replace('_', ' '), off, range, 0);
    }
    private static HdrEvidence sdr(String why, int range) {
        return new HdrEvidence(Signal.SDR, false, why, "sdr", range, 0);
    }
    private static boolean standardTransfer(int transfer) {
        return transfer == C.COLOR_TRANSFER_SDR || transfer == C.COLOR_TRANSFER_GAMMA_2_2
                || transfer == C.COLOR_TRANSFER_SRGB;
    }
    private static boolean permitsSdr(Format f) {
        ColorInfo c = f.colorInfo;
        return MimeTypes.VIDEO_H265.equals(f.sampleMimeType)
                && (c == null || ((c.colorSpace == UNSET || c.colorSpace == C.COLOR_SPACE_BT709
                        || c.colorSpace == C.COLOR_SPACE_BT601)
                        && (c.colorTransfer == UNSET || standardTransfer(c.colorTransfer))));
    }
    private static HdrEvidence skip(String why, String code) {
        return new HdrEvidence(Signal.UNKNOWN, false, why, code, UNSET, 0);
    }

    static HdrEvidence inspect(Format f) { return inspect(f, HdrPaths.NONE); }

    static HdrEvidence inspect(Format f, HdrPaths paths) {
        boolean dv = MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType);
        if (f.drmInitData != null || f.cryptoType != C.CRYPTO_TYPE_NONE) return skip("protected video", "protected");
        if (WebColor.owns(f.sampleMimeType)) return inspectWeb(f, paths);
        if (!dv && !MimeTypes.VIDEO_H265.equals(f.sampleMimeType)) return skip("other video format", "codec");
        ColorInfo c = f.colorInfo;
        int space = c == null ? UNSET : c.colorSpace, transfer = c == null ? UNSET : c.colorTransfer;
        int range = c == null ? UNSET : c.colorRange;
        // Profile 5 has no compatible base layer. Its code values are not PQ and not HLG.
        if (!SdrOutput.accepts(f.sampleMimeType, f.codecs, false, WIDE, PQ)) return skip("incompatible DV profile", "dv_profile");
        boolean allowSdr = permitsSdr(f), wide = space == UNSET || space == WIDE;
        if (allowSdr && standardTransfer(transfer)) return sdr("format SDR", range);
        boolean allowPq = wide && (transfer == UNSET || transfer == PQ);
        // Profile 7 is defined with an HDR10 base layer. Only Profile 8 can sit on HLG.
        boolean allowHlg = wide && (transfer == UNSET || transfer == HLG)
                && !(dv && SdrOutput.accepts(f.sampleMimeType, f.codecs, false, UNSET, UNSET));
        if (!allowSdr && !allowPq && !allowHlg) return skip("non-PQ or non-BT.2020", "conflict");
        if (SdrOutput.accepts(f.sampleMimeType, f.codecs, false, space, transfer))
            return hdr(f, Signal.PQ, space == WIDE && transfer == PQ ? "format PQ" : "DV P7 base", range, paths);

        // Media3 supplies HEVC initialization NALs as start-code prefixed arrays, often concatenated.
        // Parse layer zero only. A conflicting declaration takes precedence over a positive match.
        HdrEvidence found = scan(f, f.initializationData, range, !dv, allowSdr, allowPq, allowHlg, paths);
        // Unlike PQ, an HLG tag was never trusted before: the bitstream must not say otherwise.
        return space == WIDE && transfer == HLG && MISSING.equals(found.reason)
                ? hdr(f, Signal.HLG, "format HLG", range, paths) : found;
    }

    /** VP9 and AV1 state their color in the container, in the codec string or only in the decoder's output. */
    private static HdrEvidence inspectWeb(Format f, HdrPaths paths) {
        WebColor w = WebColor.of(f);
        if (w.conflict) return skip("conflicting color info", "conflict");
        boolean vp9 = MimeTypes.VIDEO_VP9.equals(f.sampleMimeType);
        boolean hdrTransfer = w.transfer == PQ || w.transfer == HLG;
        if (!hdrTransfer) {
            boolean open = (vp9 ? paths.vp9 : paths.av1) && w.transfer == UNSET && !w.cannotBeHdr()
                    && (w.space == UNSET || w.space == WIDE);
            return open ? new HdrEvidence(Signal.UNKNOWN, false, MISSING, "missing", w.range,
                    (w.space == UNSET ? PROBE_SDR : 0) | PROBE_PQ | PROBE_HLG) : skip("other video format", "codec");
        }
        if (w.space != WIDE || w.cannotBeHdr()) return skip("HDR transfer without BT.2020 10-bit video", "conflict");
        if (w.wrongMatrix()) return skip("unsupported color matrix", "profile");
        if (!w.profileFits()) return skip("unsupported " + (vp9 ? "VP9" : "AV1") + " profile", "profile");
        boolean hlg = w.transfer == HLG;
        return hdr(f, hlg ? Signal.HLG : Signal.PQ, (vp9 ? "VP9 " : "AV1 ") + (hlg ? "HLG" : "PQ"), w.range, paths);
    }

    private static boolean hevcLayers(Format f) {
        return MimeTypes.VIDEO_H265.equals(f.sampleMimeType) || MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType);
    }

    private static HdrEvidence scan(Format f, java.util.List<byte[]> headers, int range, boolean decoderAllowed,
                                    boolean allowSdr, boolean allowPq, boolean allowHlg, HdrPaths paths) {
        int budget = 262144;
        boolean pq = false, hlg = false, hasSdr = false;
        for (byte[] data : headers) {
            if ((budget -= data.length) < 0) return skip("oversize HEVC headers", "malformed");
            boolean[] prefix = new boolean[3];
            int start = NalUnitUtil.findNalUnit(data, 0, data.length, prefix);
            while (start + 5 <= data.length) {
                int pos = start + 3;
                int next = NalUnitUtil.findNalUnit(data, pos + 2, data.length, prefix);
                start = next;
                if ((data[pos] & 255) != 66 || (data[pos+1] & 248) != 0) continue;
                try {
                    NalUnitUtil.H265SpsData s = NalUnitUtil.parseH265SpsNalUnit(data, pos, next, null);
                    // An explicit SDR transfer in the bitstream can arrive after track selection.
                    // Keep conflicting headers and Dolby base layers out of SDR enhancement.
                    boolean wide = s.colorSpace == UNSET || s.colorSpace == WIDE;
                    allowSdr &= (s.colorSpace == UNSET || s.colorSpace == C.COLOR_SPACE_BT709
                            || s.colorSpace == C.COLOR_SPACE_BT601)
                            && (s.colorTransfer == UNSET || standardTransfer(s.colorTransfer));
                    allowPq &= wide && (s.colorTransfer == UNSET || s.colorTransfer == PQ);
                    allowHlg &= wide && (s.colorTransfer == UNSET || s.colorTransfer == HLG);
                    if (!allowSdr && !allowPq && !allowHlg) return skip("unsupported or conflicting SPS", "conflict");
                    if (standardTransfer(s.colorTransfer)) hasSdr = true;
                    if (s.colorSpace == WIDE && s.colorTransfer == PQ) pq = true;
                    if (s.colorSpace == WIDE && s.colorTransfer == HLG) hlg = true;
                    if (range == UNSET) range = s.colorRange;
                } catch (RuntimeException malformed) {
                    return skip("invalid HEVC header", "malformed");
                }
            }
        }
        if (hasSdr && allowSdr) return sdr("HEVC SPS SDR", range);
        if (pq && allowPq) return hdr(f, Signal.PQ, "HEVC SPS PQ", range, paths);
        if (hlg && allowHlg) return hdr(f, Signal.HLG, "HEVC SPS HLG", range, paths);
        // A native Dolby decoder's output does not prove what its base layer is.
        return new HdrEvidence(Signal.UNKNOWN, false, MISSING, "missing", range, !decoderAllowed ? 0
                : (allowSdr ? PROBE_SDR : 0) | (allowPq ? PROBE_PQ : 0) | (allowHlg ? PROBE_HLG : 0));
    }

    static final class Session {
        // Bounded, playback-local. A collected key must not discard contradictory SPS evidence.
        private final java.util.Map<Format, HdrEvidence> results = new java.util.LinkedHashMap<Format, HdrEvidence>(16, .75f, true) {
            @Override protected boolean removeEldestEntry(java.util.Map.Entry<Format, HdrEvidence> e) {
                return size() > 32;
            }
        };
        private final HdrPaths paths;
        private Format promoted;
        private HdrEvidence promotedEvidence;
        Session() { this(HdrPaths.NONE); }
        Session(HdrPaths paths) { this.paths = paths; }

        // Only HEVC carries its color in a header this class can read.
        synchronized boolean needsSample(Format f) {
            return promoted == null && hevcLayers(f) && MISSING.equals(get(f).reason);
        }
        synchronized boolean sample(Format f, java.nio.ByteBuffer buffer) {
            if (!needsSample(f)) return false;
            java.nio.ByteBuffer view = buffer.duplicate();
            byte[] prefix = new byte[Math.min(view.remaining(), 65536)];
            view.get(prefix);
            Format probe = f.buildUpon().setInitializationData(java.util.Collections.singletonList(prefix)).build();
            HdrEvidence found = inspect(probe, paths);
            if (!found.convert && !found.confirmedSdr) {
                results.put(f, found);
                return false;
            }
            promoted = f;
            String why = found.confirmedSdr ? "in-band SPS SDR" : found.signal == Signal.HLG ? "in-band SPS HLG" : "in-band SPS PQ";
            promotedEvidence = found.confirmedSdr ? sdr(why, found.range) : hdr(f, found.signal, why, found.range, paths);
            return true;
        }
        synchronized HdrEvidence get(Format f) {
            if (promoted != null && promoted.equals(f)) return promotedEvidence;
            HdrEvidence e = results.get(f);
            if (e == null) { e = inspect(f, paths); results.put(f, e); }
            return e;
        }
        synchronized boolean confirm(Format f, int space, int transfer, int range) {
            HdrEvidence prior = get(f);
            if (promoted != null || !prior.canProbe) return false;
            boolean pq = (prior.probes & PROBE_PQ) != 0 && space == WIDE && transfer == PQ;
            boolean hlg = (prior.probes & PROBE_HLG) != 0 && space == WIDE && transfer == HLG;
            boolean sdr = (prior.probes & PROBE_SDR) != 0 && (space == C.COLOR_SPACE_BT709 || space == C.COLOR_SPACE_BT601)
                    && transfer == C.COLOR_TRANSFER_SDR;
            if (!pq && !hlg && !sdr) return false;
            int validRange = range == C.COLOR_RANGE_FULL || range == C.COLOR_RANGE_LIMITED
                    ? range : prior.range;
            HdrEvidence found = sdr ? sdr("decoder SDR", validRange)
                    : hdr(f, pq ? Signal.PQ : Signal.HLG, pq ? "decoder PQ" : "decoder HLG", validRange, paths);
            if (!sdr && !found.convert) {
                results.put(f, found);   // known now, and it stays native
                return false;
            }
            promoted = f;
            promotedEvidence = found;
            return true;
        }
        /** The running decoder hands over something else than the video declares, such as a picture it already converted.
         *  A second curve would be wrong: the page opens the native picture instead. HEVC HDR10 is left alone: it has
         *  worked with decoders that report their output loosely. */
        synchronized boolean contradicts(Format f, int transfer) {
            HdrEvidence e = get(f);
            if (!e.convert || transfer == UNSET || (hevcLayers(f) && e.signal == Signal.PQ)) return false;
            return transfer != (e.signal == Signal.HLG ? HLG : PQ);
        }
    }
}
