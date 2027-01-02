package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;

/** One decision for an SDR picture: what was asked for, what runs and why they differ. Pure and immutable, so the
 *  renderer, Stream Info and the host checks read the same answer. Windows has the same rules in WindowsSdrPlan.cs. */
final class SdrPlan {
    /** How the decoded code values turn into light. gamma 0: not known, so nothing may measure them. */
    static final class Domain {
        static final Domain BT709 = new Domain(2.4f, 0.2126f, 0.7152f, 0.0722f);
        final float gamma, r, g, b;
        private Domain(float gamma, float r, float g, float b) {
            this.gamma = gamma; this.r = r; this.g = g; this.b = b;
        }

        static Domain of(Format f) {
            ColorInfo c = f == null ? null : f.colorInfo;
            // Video without tags is Rec.709, as every native player assumes.
            return c == null ? of(Format.NO_VALUE, Format.NO_VALUE, f == null ? 0 : f.height)
                    : of(c.colorTransfer, c.colorSpace, f.height);
        }

        static Domain of(int transfer, int space, int height) {
            float gamma = transfer == Format.NO_VALUE || transfer == C.COLOR_TRANSFER_SDR ? 2.4f
                    : transfer == C.COLOR_TRANSFER_SRGB || transfer == C.COLOR_TRANSFER_GAMMA_2_2 ? 2.2f : 0f;
            if (space == C.COLOR_SPACE_BT2020) return new Domain(gamma, 0.2627f, 0.6780f, 0.0593f);
            if (space == C.COLOR_SPACE_BT601) return height == 576
                    ? new Domain(gamma, 0.2220f, 0.7067f, 0.0713f) : new Domain(gamma, 0.2124f, 0.7011f, 0.0865f);
            return new Domain(gamma, 0.2126f, 0.7152f, 0.0722f);
        }
    }

    final int requestedTier, tier;
    final String tierReason;
    /** Nothing to do: the source pixels go to the output unchanged. */
    final boolean bypass;
    final boolean contrast, meter;
    /** Empty while the meter runs, otherwise why the fixed curve is used. */
    final String scene;

    private SdrPlan(int requestedTier, int tier, String tierReason, boolean bypass, boolean contrast, String scene) {
        this.requestedTier = requestedTier;
        this.tier = tier;
        this.tierReason = tierReason;
        this.bypass = bypass;
        this.contrast = contrast;
        this.scene = scene;
        meter = scene.isEmpty();
    }

    static SdrPlan decide(ToneSettings want, boolean highTierGpu, int width, int height, float fps,
                          int autoTierCap, int paused, float gamma, boolean meterWorks) {
        int requested = SdrOutput.resolveTier(want.sdrQuality, highTierGpu, width, height, fps);
        boolean auto = want.sdrQuality == ToneSettings.QUALITY_AUTO;
        int tier = auto ? Math.min(requested, autoTierCap) : requested;
        String why = tier < requested ? "lowered after dropped frames" : !auto ? "your choice"
                : highTierGpu && requested == ToneSettings.QUALITY_HIGH ? "4K above 35 fps" : "for this GPU";
        boolean contrast = want.sdrContrast > 0 && (paused & SdrOutput.DebandGuard.CONTRAST) == 0;
        int running = SdrOutput.DebandGuard.effects(want) & ~paused;
        boolean bypass = running == 0 && want.sdrBrightness == 0;
        String scene = bypass ? "Off"
                : want.sdrContrast == 0 ? "Not used by these settings"
                : !contrast ? "Fixed \u00b7 paused for smooth playback"
                : want.sdrFixed ? "Fixed"
                : gamma <= 0f ? "Fixed \u00b7 source transfer not known"
                : !meterWorks ? "Fixed \u00b7 not supported by this GPU" : "";
        return new SdrPlan(requested, tier, why, bypass, contrast, scene);
    }

    String sceneLabel() { return meter ? "Auto \u00b7 running" : scene; }
}
