package com.knikt.apltv;

/** Immutable snapshots. Only a single volatile reference crosses into the GL draw loop. */
final class ToneSettings {
    static final ToneSettings DEFAULT = new ToneSettings(true, 75, 0, 22, 0, false, 0, 0, 0, 0);
    final boolean adaptive, telemetry;
    final int white, shadows, gamma, mid;
    final int sdrDetail, sdrContrast, sdrVibrance, sdrDeband;
    private ToneSettings(boolean adaptive, int white, int shadows, int gamma, int mid, boolean telemetry,
                         int sdrDetail, int sdrContrast, int sdrVibrance, int sdrDeband) {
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
    }
    boolean sdrEnhanceActive() {
        return sdrDetail > 0 || sdrContrast > 0 || sdrVibrance > 0 || sdrDeband > 0;
    }
    static ToneSettings parse(String value) {
        try {
            String[] v = value.split(",");
            if (v.length == 3 || v.length == 6 || v.length == 10) return new ToneSettings(!"fixed".equals(v[0]),
                    Integer.parseInt(v[1]), Integer.parseInt(v[2]), v.length >= 6 ? Integer.parseInt(v[3]) : 22,
                    v.length >= 6 ? Integer.parseInt(v[4]) : 0, v.length >= 6 && "1".equals(v[5]),
                    v.length == 10 ? Integer.parseInt(v[6]) : 0,
                    v.length == 10 ? Integer.parseInt(v[7]) : 0,
                    v.length == 10 ? Integer.parseInt(v[8]) : 0,
                    v.length == 10 ? Integer.parseInt(v[9]) : 0);
        } catch (RuntimeException ignored) {}
        return DEFAULT;
    }
    @Override public String toString() {
        return "adaptive=" + adaptive + " white=" + white + " shadows=" + shadows
                + " gamma=" + gamma / 10f + " mid=" + mid
                + (sdrEnhanceActive() ? (" sdr=(" + sdrDetail + "," + sdrContrast + "," + sdrVibrance + "," + sdrDeband + ")") : "");
    }
}
