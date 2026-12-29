package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.container.NalUnitUtil;

/** Per-player evidence. Never infer HDR from bit depth, filename, display or DV level. */
final class HdrEvidence {
    private static final int UNSET = Format.NO_VALUE;
    private static final int WIDE = C.COLOR_SPACE_BT2020, PQ = C.COLOR_TRANSFER_ST2084;
    final boolean convert, canProbe, confirmedSdr;
    private final boolean probeSdr, probePq;
    private static final String MISSING = "missing color info";
    final String reason;
    final int range;
    private enum Signal { UNKNOWN, PQ, SDR }
    private HdrEvidence(Signal signal, String why, int range) {
        this(signal, why, range, false, false, false);
    }
    private HdrEvidence(Signal signal, String why, int range, boolean decoderAllowed,
                        boolean probeSdr, boolean probePq) {
        convert = signal == Signal.PQ;
        confirmedSdr = signal == Signal.SDR;
        canProbe = decoderAllowed;
        reason = why;
        this.range = range;
        this.probeSdr = probeSdr;
        this.probePq = probePq;
    }
    private static HdrEvidence sdr(String why, int range) {
        return new HdrEvidence(Signal.SDR, why, range);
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
    private static HdrEvidence skip(String why) {
        return new HdrEvidence(Signal.UNKNOWN, why, UNSET);
    }
    static HdrEvidence inspect(Format f) {
        boolean dv = MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType);
        if (f.drmInitData != null || f.cryptoType != C.CRYPTO_TYPE_NONE) return skip("protected video");
        if (!dv && !MimeTypes.VIDEO_H265.equals(f.sampleMimeType)) return skip("other video format");
        ColorInfo c = f.colorInfo;
        int space = c == null ? UNSET : c.colorSpace, transfer = c == null ? UNSET : c.colorTransfer;
        int range = c == null ? UNSET : c.colorRange;
        if (!SdrOutput.accepts(f.sampleMimeType, f.codecs, false, WIDE, PQ)) return skip("incompatible DV profile");
        boolean allowSdr = permitsSdr(f);
        if (allowSdr && standardTransfer(transfer)) return sdr("format SDR", range);
        if (!allowSdr && ((space != UNSET && space != WIDE) || (transfer != UNSET && transfer != PQ)))
            return skip("non-PQ or non-BT.2020");
        if (SdrOutput.accepts(f.sampleMimeType, f.codecs, false, space, transfer))
            return new HdrEvidence(Signal.PQ, space == WIDE && transfer == PQ ? "format PQ" : "DV P7 base", range);

        // Media3 supplies HEVC initialization NALs as start-code prefixed arrays, often concatenated.
        // Parse layer zero only. A conflicting declaration takes precedence over a positive match.
        return scan(f.initializationData, range, !dv, allowSdr, space == UNSET || space == WIDE);
    }

    private static HdrEvidence scan(java.util.List<byte[]> headers, int range, boolean decoderAllowed,
                                    boolean allowSdr, boolean allowPq) {
        int budget = 262144;
        boolean pq = false, hasSdr = false;
        for (byte[] data : headers) {
            if ((budget -= data.length) < 0) return skip("oversize HEVC headers");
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
                    // Keep HLG, conflicting headers and Dolby base layers out of SDR enhancement.
                    allowSdr &= (s.colorSpace == UNSET || s.colorSpace == C.COLOR_SPACE_BT709
                            || s.colorSpace == C.COLOR_SPACE_BT601)
                            && (s.colorTransfer == UNSET || standardTransfer(s.colorTransfer));
                    allowPq &= (s.colorSpace == UNSET || s.colorSpace == WIDE)
                            && (s.colorTransfer == UNSET || s.colorTransfer == PQ);
                    if (!allowSdr && !allowPq) return skip("unsupported or conflicting SPS");
                    if (standardTransfer(s.colorTransfer)) hasSdr = true;
                    if (s.colorSpace == WIDE && s.colorTransfer == PQ) pq = true;
                    if (range == UNSET) range = s.colorRange;
                } catch (RuntimeException malformed) {
                    return skip("invalid HEVC header");
                }
            }
        }
        if (hasSdr && allowSdr) return sdr("HEVC SPS SDR", range);
        if (pq && allowPq) return new HdrEvidence(Signal.PQ, "HEVC SPS PQ", range);
        // A native Dolby decoder's output does not prove its base layer is PQ.
        return new HdrEvidence(Signal.UNKNOWN, MISSING, range, decoderAllowed, allowSdr, allowPq);
    }

    static final class Session {
        // Bounded, playback-local. A collected key must not discard contradictory SPS evidence.
        private final java.util.Map<Format, HdrEvidence> results = new java.util.LinkedHashMap<Format, HdrEvidence>(16, .75f, true) {
            @Override protected boolean removeEldestEntry(java.util.Map.Entry<Format, HdrEvidence> e) {
                return size() > 32;
            }
        };
        private Format promoted;
        private HdrEvidence promotedEvidence;
        synchronized boolean needsSample(Format f) {
            return promoted == null && MISSING.equals(get(f).reason);
        }
        synchronized boolean sample(Format f, java.nio.ByteBuffer buffer) {
            if (!needsSample(f)) return false;
            java.nio.ByteBuffer view = buffer.duplicate();
            byte[] prefix = new byte[Math.min(view.remaining(), 65536)];
            view.get(prefix);
            HdrEvidence prior = get(f);
            HdrEvidence found = scan(java.util.Collections.singletonList(prefix), prior.range,
                    prior.canProbe, prior.probeSdr, prior.probePq);
            if (!found.convert && !found.confirmedSdr) {
                results.put(f, found);
                return false;
            }
            promoted = f;
            promotedEvidence = found.confirmedSdr ? sdr("in-band SPS SDR", found.range)
                    : new HdrEvidence(Signal.PQ, "in-band SPS PQ", found.range);
            return true;
        }
        synchronized HdrEvidence get(Format f) {
            if (promoted != null && promoted.equals(f)) return promotedEvidence;
            HdrEvidence e = results.get(f);
            if (e == null) { e = inspect(f); results.put(f, e); }
            return e;
        }
        synchronized boolean confirm(Format f, int space, int transfer, int range) {
            HdrEvidence prior = get(f);
            if (promoted != null || !prior.canProbe) return false;
            boolean pq = prior.probePq && space == WIDE && transfer == PQ;
            boolean sdr = prior.probeSdr && (space == C.COLOR_SPACE_BT709 || space == C.COLOR_SPACE_BT601)
                    && transfer == C.COLOR_TRANSFER_SDR;
            if (!pq && !sdr) return false;
            int validRange = range == C.COLOR_RANGE_FULL || range == C.COLOR_RANGE_LIMITED
                    ? range : get(f).range;
            promoted = f;
            promotedEvidence = pq ? new HdrEvidence(Signal.PQ, "decoder PQ", validRange)
                    : sdr("decoder SDR", validRange);
            return true;
        }
    }
}
