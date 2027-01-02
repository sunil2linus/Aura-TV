package com.knikt.apltv;

/** Which HDR sources beyond HEVC HDR10 may be converted to SDR. Every one is its own choice and off until asked for. */
final class HdrPaths {
    static final HdrPaths NONE = new HdrPaths(false, false, false, false);
    /** hlg is a signal, vp9 and av1 are codecs: an AV1 film in HLG needs both. */
    final boolean hlg, vp9, av1;
    /** Use the brightest level the film declares instead of the full PQ range. */
    final boolean film;

    HdrPaths(boolean hlg, boolean vp9, boolean av1, boolean film) {
        this.hlg = hlg;
        this.vp9 = vp9;
        this.av1 = av1;
        this.film = film;
    }

    /** "hlg,av1,film". Names this version does not know are ignored. */
    static HdrPaths parse(String value) {
        java.util.List<String> v = value == null ? java.util.Collections.<String>emptyList()
                : java.util.Arrays.asList(value.split(","));
        return new HdrPaths(v.contains("hlg"), v.contains("vp9"), v.contains("av1"), v.contains("film"));
    }

    /** What was asked for and this device can do. */
    HdrPaths and(HdrPaths can) {
        return new HdrPaths(hlg && can.hlg, vp9 && can.vp9, av1 && can.av1, film && can.film);
    }

    private static volatile HdrPaths device;

    /** VP9 and AV1 need a hardware decoder that lists the 10-bit profile: one in software cannot keep up with 4K. */
    static HdrPaths device() {
        HdrPaths known = device;
        if (known != null) return known;
        boolean vp9 = false, av1 = false;
        try {
            for (android.media.MediaCodecInfo info
                    : new android.media.MediaCodecList(android.media.MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
                if (info.isEncoder() || !info.isHardwareAccelerated()) continue;
                for (String type : info.getSupportedTypes()) {
                    boolean isVp9 = "video/x-vnd.on2.vp9".equalsIgnoreCase(type), isAv1 = "video/av01".equalsIgnoreCase(type);
                    if (!isVp9 && !isAv1) continue;
                    for (android.media.MediaCodecInfo.CodecProfileLevel p : info.getCapabilitiesForType(type).profileLevels) {
                        if (isVp9) vp9 |= p.profile == android.media.MediaCodecInfo.CodecProfileLevel.VP9Profile2
                                || p.profile == android.media.MediaCodecInfo.CodecProfileLevel.VP9Profile2HDR
                                || p.profile == android.media.MediaCodecInfo.CodecProfileLevel.VP9Profile2HDR10Plus;
                        else av1 |= p.profile == android.media.MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10
                                || p.profile == android.media.MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10HDR10
                                || p.profile == android.media.MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10HDR10Plus;
                    }
                }
            }
        } catch (RuntimeException broken) {
            return new HdrPaths(true, false, false, true);   // asked again next time
        }
        return device = new HdrPaths(true, vp9, av1, true);
    }

    @Override public String toString() {
        return (hlg ? "hlg," : "") + (vp9 ? "vp9," : "") + (av1 ? "av1," : "") + (film ? "film," : "");
    }
}
