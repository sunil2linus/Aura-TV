package com.knikt.apltv;

/** Immutable snapshots. Only a single volatile reference crosses into the GL draw loop. */
final class ToneSettings {
    static final int QUALITY_AUTO = 0;
    static final int QUALITY_PERF = 1;
    static final int QUALITY_HIGH = 2;
    static final int QUALITY_PRO  = 3;

    static final ToneSettings DEFAULT = new ToneSettings(true, 75, 0, 22, 0, false, 0, 0, 0, 0, QUALITY_AUTO, 0, false);
    final boolean adaptive, telemetry;
    /** SDR only. The first field stays the HDR choice and never decides this one. */
    final boolean sdrFixed;
    final int white, shadows, gamma, mid;
    final int sdrDetail, sdrContrast, sdrVibrance, sdrDeband, sdrQuality, sdrBrightness;
    private ToneSettings(boolean adaptive, int white, int shadows, int gamma, int mid, boolean telemetry,
                         int sdrDetail, int sdrContrast, int sdrVibrance, int sdrDeband, int sdrQuality, int sdrBrightness,
                         boolean sdrFixed) {
        this.sdrFixed = sdrFixed;
        this.adaptive = adaptive;
        this.white = Math.max(55, Math.min(90, white));
        this.shadows = Math.max(0, Math.min(3, shadows));
        this.gamma = Math.max(18, Math.min(25, gamma));
        this.mid = Math.max(-3, Math.min(3, mid));
        this.telemetry = telemetry;
        this.sdrDetail = Math.max(0, Math.min(100, sdrDetail));
        this.sdrContrast = Math.max(0, Math.min(100, sdrContrast));
        this.sdrVibrance = Math.max(0, Math.min(100, sdrVibrance));
        this.sdrDeband = Math.max(0, Math.min(100, sdrDeband));
        this.sdrQuality = Math.max(QUALITY_AUTO, Math.min(QUALITY_PRO, sdrQuality));
        this.sdrBrightness = Math.max(0, Math.min(100, sdrBrightness));
    }
    boolean sdrEnhanceActive() {
        return sdrDetail > 0 || sdrContrast > 0 || sdrVibrance > 0 || sdrDeband > 0 || sdrBrightness > 0;
    }
    static int parseQuality(String s) {
        if (s == null || s.isEmpty() || "auto".equalsIgnoreCase(s)) return QUALITY_AUTO;
        if ("perf".equalsIgnoreCase(s) || "performance".equalsIgnoreCase(s)) return QUALITY_PERF;
        if ("high".equalsIgnoreCase(s)) return QUALITY_HIGH;
        if ("pro".equalsIgnoreCase(s) || "cinemapro".equalsIgnoreCase(s)) return QUALITY_PRO;
        try { return Math.max(QUALITY_AUTO, Math.min(QUALITY_PRO, Integer.parseInt(s))); }
        catch (RuntimeException ignored) { return QUALITY_AUTO; }
    }
    static String qualityName(int q) {
        switch (q) {
            case QUALITY_PERF: return "Performance";
            case QUALITY_HIGH: return "High";
            case QUALITY_PRO:  return "Cinema Pro";
            default:           return "Auto";
        }
    }
    static ToneSettings parse(String value) {
        try {
            String[] v = value.split(",");
            // A 13th field, "fixed", turns scene adaptation off for SDR. Every older length keeps it on, as before.
            if (v.length == 3 || v.length == 6 || (v.length >= 10 && v.length <= 13)) return new ToneSettings(!"fixed".equals(v[0]),
                    Integer.parseInt(v[1]), Integer.parseInt(v[2]), v.length >= 6 ? Integer.parseInt(v[3]) : 22,
                    v.length >= 6 ? Integer.parseInt(v[4]) : 0, v.length >= 6 && "1".equals(v[5]),
                    v.length >= 10 ? Integer.parseInt(v[6]) : 0,
                    v.length >= 10 ? Integer.parseInt(v[7]) : 0,
                    v.length >= 10 ? Integer.parseInt(v[8]) : 0,
                    v.length >= 10 ? Integer.parseInt(v[9]) : 0,
                    v.length >= 11 ? parseQuality(v[10]) : QUALITY_AUTO,
                    v.length >= 12 ? Integer.parseInt(v[11]) : 0,
                    v.length == 13 && "fixed".equals(v[12]));
        } catch (RuntimeException ignored) {}
        return DEFAULT;
    }
    @Override public String toString() {
        return "adaptive=" + adaptive + " white=" + white + " shadows=" + shadows
                + " gamma=" + gamma / 10f + " mid=" + mid
                + (sdrEnhanceActive() ? (" sdr=(" + sdrDetail + "," + sdrContrast + "," + sdrVibrance + "," + sdrDeband
                    + ",q=" + qualityName(sdrQuality) + ",brightness=" + sdrBrightness + (sdrFixed ? ",scene=fixed" : "") + ")") : "");
    }
}
