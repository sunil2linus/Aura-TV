package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;

/** Color of a VP9 or AV1 track from everything that states it: container tags, the full codec string and the codec's own
 *  configuration. Sources that disagree are a conflict. Bit depth alone never makes a video HDR. */
final class WebColor {
    private static final int UNSET = Format.NO_VALUE;
    final boolean vp9;
    boolean conflict;
    int space = UNSET, transfer = UNSET, range = UNSET, matrix = UNSET, depth = UNSET, profile = UNSET;

    private WebColor(boolean vp9) { this.vp9 = vp9; }

    static boolean owns(String mime) {
        return MimeTypes.VIDEO_VP9.equals(mime) || MimeTypes.VIDEO_AV1.equals(mime);
    }

    static WebColor of(Format f) {
        WebColor w = new WebColor(MimeTypes.VIDEO_VP9.equals(f.sampleMimeType));
        ColorInfo c = f.colorInfo;
        if (c != null) {
            w.space = c.colorSpace;
            w.transfer = c.colorTransfer;
            w.range = c.colorRange;
            if (c.lumaBitdepth > 0) w.depth = c.lumaBitdepth;
        }
        w.codecString(f.codecs);
        for (byte[] data : f.initializationData) w.configuration(data);
        return w;
    }

    private int merge(int known, int said) {
        if (said == UNSET || known == said) return known;
        if (known != UNSET) conflict = true;
        return said;
    }

    /** av01.P.LLT.DD.M.CCC.cp.tc.mc.F and vp09.PP.LL.DD.CC.cp.tc.mc.FF. Everything after the depth is optional. */
    private void codecString(String codecs) {
        if (codecs == null) return;
        String[] v = codecs.trim().split("\\.");
        if (!v[0].equalsIgnoreCase(vp9 ? "vp09" : "av01") || v.length < 4) return;
        try {
            profile = merge(profile, Integer.parseInt(v[1]));
            depth = merge(depth, Integer.parseInt(v[3]));
            int at = vp9 ? 5 : 6;
            if (v.length <= at + 2) return;
            int cp = Integer.parseInt(v[at]), tc = Integer.parseInt(v[at + 1]), mc = Integer.parseInt(v[at + 2]);
            space = merge(space, ColorInfo.isoColorPrimariesToColorSpace(cp));
            // Media3 leaves the two SDR transfers of BT.2020 open.
            transfer = merge(transfer, tc == 14 || tc == 15 ? C.COLOR_TRANSFER_SDR
                    : ColorInfo.isoTransferCharacteristicsToColorTransfer(tc));
            if (mc != 2) matrix = mc;
            if (v.length > at + 3 && range == UNSET)
                range = Integer.parseInt(v[at + 3]) == 1 ? C.COLOR_RANGE_FULL : C.COLOR_RANGE_LIMITED;
        } catch (NumberFormatException malformed) {
            conflict = true;
        }
    }

    private void configuration(byte[] b) {
        if (!vp9) {
            // AV1CodecConfigurationRecord: marker and version, profile and level, then tier, high depth, twelve bit
            if (b.length < 4 || (b[0] & 255) != 0x81) return;
            profile = merge(profile, (b[1] & 255) >> 5);
            depth = merge(depth, (b[2] & 0x40) == 0 ? 8 : (b[2] & 0x20) == 0 ? 10 : 12);
            return;
        }
        // VP9 CodecPrivate: id, length 1, value
        for (int i = 0; i + 2 < b.length && b[i + 1] == 1; i += 3) {
            if (b[i] == 1) profile = merge(profile, b[i + 2]);
            else if (b[i] == 3) depth = merge(depth, b[i + 2]);
        }
    }

    /** 8-bit video. Both codecs need 10 bits for PQ and HLG. */
    boolean cannotBeHdr() { return depth == 8 || (vp9 && (profile == 0 || profile == 1)); }

    /** AV1 Main or VP9 Profile 2, 4:2:0 with 10 bits. Most Matroska files do not say; the decoder refuses what it cannot do. */
    boolean profileFits() {
        return (profile == UNSET || profile == (vp9 ? 2 : 0)) && (depth == UNSET || depth == 10);
    }

    /** The sampler assumes BT.2020 non-constant luminance, matrix 9. ICtCp and constant luminance need another one. */
    boolean wrongMatrix() { return matrix != UNSET && matrix != 9; }
}
