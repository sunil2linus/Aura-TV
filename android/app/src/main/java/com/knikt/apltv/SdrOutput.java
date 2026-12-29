package com.knikt.apltv;

import android.content.Context;
import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.GlUtil;
import androidx.media3.effect.DefaultVideoFrameProcessor;
import androidx.media3.effect.PreviewingSingleInputVideoGraph;
import androidx.media3.exoplayer.ExoPlaybackException;
import androidx.media3.exoplayer.video.PlaybackVideoGraphWrapper;
import androidx.media3.exoplayer.video.VideoFrameReleaseControl;
import androidx.media3.exoplayer.video.VideoSink;

/** One GL graph per experimental player. Media3 creates GL resources only when selected. */
final class SdrOutput implements VideoFrameReleaseControl.FrameTimingEvaluator {
    private static final java.util.concurrent.atomic.AtomicInteger SESSION = new java.util.concurrent.atomic.AtomicInteger();
    final int session = SESSION.incrementAndGet();
    volatile ToneSettings controls;
    final SampleTiming timing;
    final VideoSink sink;
    VideoFrameReleaseControl.FrameTimingEvaluator renderer;
    volatile boolean configured;
    volatile boolean sdrSource;
    volatile float inputFps;
    volatile int activeTier;
    volatile String input = "";
    final DebandGuard debandGuard = new DebandGuard();
    final java.util.concurrent.atomic.AtomicInteger graphDrops = new java.util.concurrent.atomic.AtomicInteger();
    private volatile boolean rgb;
    final SdrFrameCheck check = new SdrFrameCheck();
    final SdrWindow window;
    private final androidx.media3.effect.GlEffect effect;
    boolean usesRgb() { return rgb; }

    SdrOutput(Context context, long joiningMs, boolean wide) {
        this(context, joiningMs, wide ? SdrWindow.GAMUT_BT2020 : SdrWindow.GAMUT_BT709);
    }

    SdrOutput(Context context, long joiningMs, int gamut) {
        this(context, joiningMs, gamut, ToneSettings.DEFAULT);
    }

    SdrOutput(Context context, long joiningMs, int gamut, ToneSettings tone) {
        controls = tone;
        timing = tone.telemetry ? new SampleTiming() : null;
        window = new SdrWindow(gamut);
        effect = (ctx, useHdr) -> new RgbToneMap(check, window, this);
        VideoFrameReleaseControl timing = new VideoFrameReleaseControl(context, this, joiningMs);
        sink = new PlaybackVideoGraphWrapper.Builder(context, timing)
            .setPreviewingVideoGraphFactory((ctx, original, debug, listener, executor, effects, offset) -> {
                DefaultVideoFrameProcessor.Factory.Builder processor = new DefaultVideoFrameProcessor.Factory.Builder();
                ColorInfo sdr = ColorInfo.SDR_BT709_LIMITED;
                processor.setGlObjectsProvider(new SdrGlObjects(window, rgb));
                if (rgb) {
                    // Preserve PQ code values until our own shader has converted them to SDR.
                    processor.setSdrWorkingColorSpace(DefaultVideoFrameProcessor.WORKING_COLOR_SPACE_ORIGINAL);
                } else {
                    sdr = sdr.buildUpon().setColorTransfer(C.COLOR_TRANSFER_GAMMA_2_2).build();
                }
                PreviewingSingleInputVideoGraph.Factory factory = new PreviewingSingleInputVideoGraph.Factory(processor.build());
                return factory.create(ctx, sdr, debug, listener, executor, effects, offset);
            }).build().getSink();
    }

    void selectPath() {
        if (sink.isInitialized()) return;
        boolean yuv = GlUtil.isYuvTargetExtensionSupported();
        boolean shield = "NVIDIA".equalsIgnoreCase(android.os.Build.MANUFACTURER)
            && android.os.Build.MODEL.toUpperCase(java.util.Locale.ROOT).contains("SHIELD");
        // Always use RgbToneMap so live SDR picture controls (gamma, midtones, shadows,
        // paper white, adaptive scene brightness) work on phones and non-Shield devices too.
        rgb = true;
        VodTrace.log("SDR", "path=" + path() + " yuvTarget=" + yuv + " shield=" + shield + " requestWide=" + window.requestWide);
    }

    String path() { return rgb ? "RGB" : "YUV"; }

    // This format is for the texture importer only. Never send it to MediaCodec.
    Format graphInput(Format base) {
        if (!rgb) return base;
        sink.setPendingVideoEffects(java.util.Collections.singletonList(effect));
        return base.buildUpon().setColorInfo(ColorInfo.SDR_BT709_LIMITED).build();
    }

    // Match cropped 4K UHD releases (e.g. 3832x1596 scope, 2880x2160 4:3) while excluding 2560x1440 / 1080p.
    static boolean isUhdInput(int width, int height) {
        return width >= 3600 || height >= 2000;
    }

    /** Resolves effective SDR Cinema Enhancement tier (1=Performance, 2=High, 3=Cinema Pro).
     *  Auto accounts for GPU capability, input resolution, and frame rate (4K50/4K60 steps to High). */
    static int resolveTier(int requested, boolean highTierGpu, int width, int height, float fps) {
        if (requested == ToneSettings.QUALITY_PERF) return ToneSettings.QUALITY_PERF;
        if (requested == ToneSettings.QUALITY_HIGH) return ToneSettings.QUALITY_HIGH;
        if (requested == ToneSettings.QUALITY_PRO) return ToneSettings.QUALITY_PRO;
        if (!highTierGpu) return ToneSettings.QUALITY_PERF;
        if (isUhdInput(width, height) && fps > 35f) return ToneSettings.QUALITY_HIGH;
        return ToneSettings.QUALITY_PRO;
    }

    /** Adaptive frame-drop protection for 8-bit de-banding and Auto quality fallback.
     *  Ignores startup/seek/buffering/AFR; suspends de-banding on sustained drops (>3% across two 2s windows
     *  or severe >=10% burst); retries once after 30s of verified smooth playback; disables for the rest of
     *  the video if drops return; in Auto mode steps quality down (Cinema Pro -> High -> Performance) if
     *  sustained drops persist without de-banding. */
    static final class DebandGuard {
        static final int STATE_ACTIVE = 0;
        static final int STATE_SUSPENDED = 1;
        static final int STATE_RETRYING = 2;
        static final int STATE_DISABLED = 3;
        static final long SETTLE_MS = 3000L;
        static final long WINDOW_MS = 2000L;
        static final long MAX_CONTIGUOUS_WINDOW_MS = 4000L;
        static final long RETRY_MS = 30000L;
        static final long RETRY_CONFIRM_MS = 10000L;

        private int state = STATE_ACTIVE;
        private int consecutiveBad;
        private int tierBad;
        private boolean retryUsed;
        private int autoTierCap = ToneSettings.QUALITY_PRO;
        private boolean hasBaseline;
        private long windowStartMs, ignoreUntilMs;
        private long smoothPlayMs, retrySmoothMs;
        private int baseRendered, baseDropped, baseGraphDrops;

        synchronized void noteDisruption(long nowMs) {
            hasBaseline = false;
            consecutiveBad = 0;
            tierBad = 0;
            ignoreUntilMs = Math.max(ignoreUntilMs, nowMs + SETTLE_MS);
        }

        synchronized void resetForManualChange(long nowMs) {
            state = STATE_ACTIVE;
            consecutiveBad = 0;
            tierBad = 0;
            retryUsed = false;
            autoTierCap = ToneSettings.QUALITY_PRO;
            smoothPlayMs = 0L;
            retrySmoothMs = 0L;
            hasBaseline = false;
            ignoreUntilMs = nowMs + SETTLE_MS;
        }

        synchronized int state() { return state; }

        synchronized int autoTierCap() { return autoTierCap; }

        synchronized boolean isSuspended() {
            return state == STATE_SUSPENDED || state == STATE_DISABLED;
        }

        synchronized String statusText() {
            if (state == STATE_SUSPENDED) return "Temporarily suspended for smooth playback";
            if (state == STATE_DISABLED) return "Disabled for this video for smooth playback";
            return "";
        }

        synchronized boolean observe(long nowMs, int rendered, int dropped, float fps, boolean debandEnabled) {
            return observe(nowMs, rendered, dropped, 0, fps, debandEnabled, false, ToneSettings.QUALITY_PRO);
        }

        synchronized boolean observe(long nowMs, int rendered, int dropped, float fps, boolean debandEnabled,
                                     boolean autoQuality, int currentTier) {
            return observe(nowMs, rendered, dropped, 0, fps, debandEnabled, autoQuality, currentTier);
        }

        /** Returns true whenever the suspension state or Auto tier cap transitions so callers can log once.
         *  graphDropped tracks drops inside PlaybackVideoGraphWrapper/VideoSink whose frames already incremented
         *  renderedOutputBufferCount when submitted to the sink, preventing denominator double-counting. */
        synchronized boolean observe(long nowMs, int rendered, int dropped, int graphDropped, float fps,
                                     boolean debandEnabled, boolean autoQuality, int currentTier) {
            boolean canStepTier = autoQuality && currentTier > ToneSettings.QUALITY_PERF;
            if (!debandEnabled && !canStepTier) {
                hasBaseline = false;
                consecutiveBad = 0;
                tierBad = 0;
                return false;
            }
            if (nowMs < ignoreUntilMs) {
                hasBaseline = false;
                return false;
            }
            if (!hasBaseline) {
                windowStartMs = nowMs;
                baseRendered = rendered;
                baseDropped = dropped;
                baseGraphDrops = graphDropped;
                hasBaseline = true;
                return false;
            }
            long elapsed = nowMs - windowStartMs;
            if (elapsed < WINDOW_MS) return false;

            int dR = Math.max(0, rendered - baseRendered);
            int dD = Math.max(0, dropped - baseDropped);
            int dGraph = Math.min(dD, Math.max(0, graphDropped - baseGraphDrops));
            int dDecoderDrops = dD - dGraph;
            windowStartMs = nowMs;
            baseRendered = rendered;
            baseDropped = dropped;
            baseGraphDrops = graphDropped;

            int total = Math.max(dD, dR + dDecoderDrops);
            float effFps = fps > 1f ? fps : 24f;
            int minFrames = effFps >= 45f ? 24 : 12;
            long frameDurationMs = Math.round(total * 1000.0 / Math.max(15.0, effFps));
            boolean invalidGap = elapsed > MAX_CONTIGUOUS_WINDOW_MS && frameDurationMs * 2L < elapsed;
            if (total < minFrames || invalidGap) {
                // Invalid/interrupted windows break consecutive-drop streaks; if significant drops occurred
                // during a degraded low-frame window, also restart smooth recovery progress.
                consecutiveBad = 0;
                tierBad = 0;
                if (dD >= 2 && total > 0 && ((float) dD / (float) total) > 0.03f) {
                    smoothPlayMs = 0L;
                    retrySmoothMs = 0L;
                }
                return false;
            }
            long creditedMs = Math.min(elapsed, frameDurationMs);

            float dropRate = (float) dD / (float) total;
            boolean severe = dD >= 5 && dropRate >= 0.10f;
            boolean bad = dD >= 2 && dropRate > 0.03f;

            if (debandEnabled) {
                if (state == STATE_ACTIVE) {
                    if (severe) {
                        state = retryUsed ? STATE_DISABLED : STATE_SUSPENDED;
                        smoothPlayMs = 0L;
                        consecutiveBad = 0;
                        tierBad = 0;
                        return true;
                    }
                    if (bad) {
                        if (++consecutiveBad >= 2) {
                            state = retryUsed ? STATE_DISABLED : STATE_SUSPENDED;
                            smoothPlayMs = 0L;
                            consecutiveBad = 0;
                            tierBad = 0;
                            return true;
                        }
                    } else {
                        consecutiveBad = 0;
                    }
                    return false;
                }
                if (state == STATE_SUSPENDED) {
                    if (bad || severe) {
                        smoothPlayMs = 0L;
                    } else {
                        tierBad = 0;
                        smoothPlayMs += creditedMs;
                        if (smoothPlayMs >= RETRY_MS) {
                            state = STATE_RETRYING;
                            retryUsed = true;
                            retrySmoothMs = 0L;
                            consecutiveBad = 0;
                            tierBad = 0;
                            ignoreUntilMs = nowMs + 1000L;
                            hasBaseline = false;
                            return true;
                        }
                        return false;
                    }
                }
                if (state == STATE_RETRYING) {
                    if (bad || severe) {
                        state = STATE_DISABLED;
                        consecutiveBad = 0;
                        tierBad = 0;
                        return true;
                    }
                    retrySmoothMs += creditedMs;
                    if (retrySmoothMs >= RETRY_CONFIRM_MS) {
                        state = STATE_ACTIVE;
                        consecutiveBad = 0;
                    }
                    return false;
                }
            }

            if (canStepTier) {
                if (severe || (bad && ++tierBad >= 2)) {
                    int nextCap = Math.max(ToneSettings.QUALITY_PERF, Math.min(autoTierCap, currentTier) - 1);
                    if (nextCap < autoTierCap) {
                        autoTierCap = nextCap;
                        tierBad = 0;
                        smoothPlayMs = 0L;
                        hasBaseline = false;
                        ignoreUntilMs = nowMs + SETTLE_MS;
                        return true;
                    }
                } else if (!bad) {
                    tierBad = 0;
                }
            }
            return false;
        }
    }

    // P8 also covers HLG and SDR. Require explicit BT.2020 PQ for that profile.
    // Never reinterpret a proprietary P5 base layer, an encrypted stream or a missing HDR tag as HDR10.
    final HdrEvidence.Session evidence = new HdrEvidence.Session();
    static boolean isEnhanceableSdr(Format f) {
        if (f == null || f.drmInitData != null || f.cryptoType != C.CRYPTO_TYPE_NONE) return false;
        if (f.sampleMimeType == null || !MimeTypes.isVideo(f.sampleMimeType)) return false;
        if (MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType)) return false;
        ColorInfo c = f.colorInfo;
        if (c != null && (c.colorTransfer == C.COLOR_TRANSFER_ST2084 || c.colorTransfer == C.COLOR_TRANSFER_HLG)) {
            return false;
        }
        // Never hijack HEVC streams with missing color info before in-band SPS / decoder PQ probing.
        HdrEvidence e = HdrEvidence.inspect(f);
        if (e.convert || e.canProbe) return false;
        return true;
    }
    boolean accepts(Format f) {
        HdrEvidence e = evidence.get(f);
        if (e.convert) return true;
        if (e.canProbe) return false;
        return controls != null && controls.sdrEnhanceActive() && isEnhanceableSdr(f);
    }

    static boolean accepts(String mime, String codec, boolean encrypted, int space, int transfer) {
        if (encrypted) return false;
        boolean pq = space == C.COLOR_SPACE_BT2020 && transfer == C.COLOR_TRANSFER_ST2084;
        if (MimeTypes.VIDEO_DOLBY_VISION.equals(mime)) {
            if (codec == null) return false;
            if (codec.matches("(?i)^(dvhe|dvh1)\\.0?7(\\..*)?$")) {
                return (transfer == Format.NO_VALUE || transfer == C.COLOR_TRANSFER_ST2084)
                    && (space == Format.NO_VALUE || space == C.COLOR_SPACE_BT2020);
            }
            return pq && codec.matches("(?i)^(dvhe|dvh1|hev1|hvc1)\\.0?8(\\..*)?$");
        }
        return pq && MimeTypes.VIDEO_H265.equals(mime);
    }

    Format baseLayer(Format f) {
        if (!evidence.get(f).convert) return f;
        Format.Builder b = f.buildUpon();
        if (MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType)) {
            b.setSampleMimeType(MimeTypes.VIDEO_H265).setCodecs(null);
        }
        ColorInfo c = f.colorInfo;
        ColorInfo.Builder color = c == null ? new ColorInfo.Builder() : c.buildUpon();
        return b.setColorInfo(color.setColorSpace(C.COLOR_SPACE_BT2020)
            .setColorTransfer(C.COLOR_TRANSFER_ST2084)
            .setColorRange(evidence.get(f).range == Format.NO_VALUE ? C.COLOR_RANGE_LIMITED : evidence.get(f).range)
            .build()).build();
    }

    // Forward to the same codec renderer that owns the input buffers. It becomes available
    // only after the constructor that consumes this sink has returned.
    @Override public boolean shouldForceReleaseFrame(long early, long elapsed) {
        return renderer.shouldForceReleaseFrame(early, elapsed);
    }
    @Override public boolean shouldDropFrame(long early, long elapsed, boolean last) {
        boolean drop = renderer.shouldDropFrame(early, elapsed, last);
        if (drop) graphDrops.incrementAndGet();
        return drop;
    }
    @Override public boolean shouldIgnoreFrame(long early, long position, long elapsed, boolean last,
                                              boolean skipped) throws ExoPlaybackException {
        return renderer.shouldIgnoreFrame(early, position, elapsed, last, skipped);
    }
}
