package com.knikt.apltv;

import android.content.Context;
import androidx.media3.common.C;
import androidx.media3.common.ColorInfo;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.GlUtil;
import androidx.media3.effect.DefaultVideoFrameProcessor;
import androidx.media3.effect.Presentation;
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
    /** What each frame in the graph means. The draw loop asks by timestamp. */
    final HdrSignal.Timeline signals = new HdrSignal.Timeline();
    volatile float inputFps;
    volatile int activeTier;
    volatile SdrPlan plan;
    volatile boolean splitPreview;
    volatile String input = "";
    final DebandGuard debandGuard = new DebandGuard();
    final java.util.concurrent.atomic.AtomicInteger graphDrops = new java.util.concurrent.atomic.AtomicInteger();
    static final int UHD_SDR_NATIVE = 0;
    static final int UHD_SDR_SUPERSAMPLE = 1;
    static final int UHD_SDR_FULL = 2;

    private volatile boolean rgb;
    final int uhdSdrPolicy, uhdHdrPolicy;
    final boolean allowUhdSdrEnhance, allowUhdHdrConvert;
    volatile boolean supersampled;
    volatile String supersampleLabel = "";
    final SdrFrameCheck check = new SdrFrameCheck();
    final SdrWindow window;
    private final androidx.media3.effect.GlEffect effect;
    boolean usesRgb() { return rgb; }

    SdrOutput(Context context, long joiningMs, boolean wide) {
        this(context, joiningMs, wide ? SdrWindow.GAMUT_BT2020 : SdrWindow.GAMUT_BT709);
    }

    SdrOutput(Context context, long joiningMs, int gamut) {
        this(context, joiningMs, gamut, ToneSettings.DEFAULT, UHD_SDR_FULL);
    }

    SdrOutput(Context context, long joiningMs, int gamut, ToneSettings tone) {
        this(context, joiningMs, gamut, tone, UHD_SDR_FULL);
    }

    SdrOutput(Context context, long joiningMs, int gamut, ToneSettings tone, boolean allowUhdSdrEnhance) {
        this(context, joiningMs, gamut, tone, allowUhdSdrEnhance ? UHD_SDR_FULL : UHD_SDR_NATIVE);
    }

    SdrOutput(Context context, long joiningMs, int gamut, ToneSettings tone, int uhdPolicy) {
        this(context, joiningMs, gamut, tone, uhdPolicy, uhdPolicy);
    }

    SdrOutput(Context context, long joiningMs, int gamut, ToneSettings tone, int uhdSdrPolicy, int uhdHdrPolicy) {
        this(context, joiningMs, gamut, tone, uhdSdrPolicy, uhdHdrPolicy, HdrPaths.NONE);
    }

    SdrOutput(Context context, long joiningMs, int gamut, ToneSettings tone, int uhdSdrPolicy, int uhdHdrPolicy, HdrPaths paths) {
        this.paths = paths;
        evidence = new HdrEvidence.Session(paths);
        this.uhdSdrPolicy = uhdSdrPolicy;
        this.uhdHdrPolicy = uhdHdrPolicy;
        this.allowUhdSdrEnhance = uhdSdrPolicy != UHD_SDR_NATIVE;
        this.allowUhdHdrConvert = uhdHdrPolicy != UHD_SDR_NATIVE;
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
    Format graphInput(Format base, boolean hdr) {
        if (!rgb) return base;
        int[] ss = ((hdr ? uhdHdrPolicy : uhdSdrPolicy) == UHD_SDR_SUPERSAMPLE && isUhdInput(base.width, base.height))
            ? supersampleSize(base.width, base.height) : null;
        if (ss != null) {
            supersampled = true;
            supersampleLabel = base.width + "x" + base.height + "->" + ss[0] + "x" + ss[1];
            // Prepending Presentation (a MatrixTransformation) fuses the 4K->1080p downscale into
            // Media3's OES-to-RGB sampler pass so SceneMeter and RgbToneMap only process ~2.1M pixels.
            Presentation downscale = Presentation.createForWidthAndHeight(
                ss[0], ss[1], Presentation.LAYOUT_STRETCH_TO_FIT);
            sink.setPendingVideoEffects(java.util.Arrays.asList(downscale, effect));
            VodTrace.log("SDR", "uhd_supersample " + supersampleLabel);
        } else {
            supersampled = false;
            supersampleLabel = "";
            sink.setPendingVideoEffects(java.util.Collections.singletonList(effect));
        }
        return base.buildUpon().setColorInfo(ColorInfo.SDR_BT709_LIMITED).build();
    }

    // Match cropped 4K UHD releases (e.g. 3832x1596 scope, 2880x2160 4:3) while excluding 2560x1440 / 1080p.
    static boolean isUhdInput(int width, int height) {
        return width >= 3600 || height >= 2000;
    }

    /** Compute even aspect-preserving target dimensions fitting inside 1920x1080 for 4K-to-1080p
     *  supersampling (e.g. 3840x2160 -> 1920x1080, 3840x1600 -> 1920x800, 2880x2160 -> 1440x1080).
     *  Returns null when already <= 1920x1080 or dimensions are invalid. */
    static int[] supersampleSize(int width, int height) {
        if (width <= 0 || height <= 0) return null;
        if (width <= 1920 && height <= 1080) return null;
        double scale = Math.min(1920.0 / width, 1080.0 / height);
        int tw = Math.max(2, ((int) Math.round(width * scale) + 1) & ~1);
        int th = Math.max(2, ((int) Math.round(height * scale) + 1) & ~1);
        if (tw > 1920) tw = 1920;
        if (th > 1080) th = 1080;
        return new int[] { tw, th };
    }

    /** Resolves the 4K policy, once for SDR and once for HDR converted to SDR: 4K-mode TVs (Shield TV), Shield hardware, and phones/tablets always
     *  keep full 4K shader processing. On 1080p-UI Android TVs (e.g. Hisense 100L9G), users can choose
     *  between native 4K hardware video plane (default) or 4K-supersampled 1080p enhancement. */
    static int resolveUhdSdrPolicy(boolean isTv, boolean is4kDisplayMode, boolean isShield, boolean preferSupersample) {
        if (!isTv || is4kDisplayMode || isShield) return UHD_SDR_FULL;
        return preferSupersample ? UHD_SDR_SUPERSAMPLE : UHD_SDR_NATIVE;
    }

    static boolean shouldAllowUhdSdrEnhance(boolean isTv, boolean is4kDisplayMode, boolean isShield) {
        return resolveUhdSdrPolicy(isTv, is4kDisplayMode, isShield, false) != UHD_SDR_NATIVE;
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

    /** Suspend de-banding first, then reduce Auto quality and finally trim optional
     * SDR effects. Retry one effect at a time after verified smooth playback. The
     * masks belong to this graph only. Manual quality keeps all other controls. */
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

        static final int DEBAND = 1, VIBRANCE = 2, DETAIL = 4, CONTRAST = 8;
        // HDR steps, in the order they are taken: scene meter, then the 4K output buffer.
        static final int HDR_METER = 16, HDR_BUFFER = 32;
        static final int COLLAPSE_WINDOWS_FOR_FALLBACK = 3;
        private volatile int paused;
        private int retried, verifying, consecutiveBad, severeCollapseWindows;
        private boolean fallbackPending, fallbackConsumed;
        int pausedMask() { return paused; }

        static int effects(ToneSettings tone) {
            return (tone.sdrDeband > 0 ? DEBAND : 0)
                | (tone.sdrVibrance > 0 ? VIBRANCE : 0)
                | (tone.sdrDetail > 0 ? DETAIL : 0)
                | (tone.sdrContrast > 0 ? CONTRAST : 0);
        }
        static final long TIER_RETRY_MS = 60000L;
        private int autoTierCap = ToneSettings.QUALITY_PRO;
        // The quality before the first step down, and whether one step back up was tried or is being watched.
        private int fullTier;
        private boolean tierRetried, tierVerifying;
        private boolean hasBaseline;
        private long windowStartMs, ignoreUntilMs;
        private long smoothPlayMs, retrySmoothMs;
        private int baseRendered, baseDropped, baseGraphDrops;

        synchronized void noteDisruption(long nowMs) {
            hasBaseline = false;
            consecutiveBad = 0;
            severeCollapseWindows = 0;
            ignoreUntilMs = Math.max(ignoreUntilMs, nowMs + SETTLE_MS);
        }

        synchronized void resetForManualChange(long nowMs) {
            paused = retried = verifying = 0;
            consecutiveBad = 0;
            severeCollapseWindows = 0;
            fallbackPending = false;
            autoTierCap = ToneSettings.QUALITY_PRO;
            fullTier = 0;
            tierRetried = tierVerifying = false;
            smoothPlayMs = 0L;
            retrySmoothMs = 0L;
            hasBaseline = false;
            ignoreUntilMs = nowMs + SETTLE_MS;
        }

        synchronized boolean consumeNativeFallback() {
            if (!fallbackPending || fallbackConsumed) return false;
            fallbackPending = false;
            fallbackConsumed = true;
            return true;
        }

        synchronized boolean isFallbackPending() { return fallbackPending; }

        synchronized int state() {
            if (verifying == DEBAND) return STATE_RETRYING;
            if (!isSuspended()) return STATE_ACTIVE;
            return (retried & DEBAND) == 0 ? STATE_SUSPENDED : STATE_DISABLED;
        }

        synchronized int autoTierCap() { return autoTierCap; }
        boolean isSuspended() { return (paused & DEBAND) != 0; }

        synchronized String statusText() {
            if (!isSuspended()) return "";
            return state() == STATE_DISABLED ? "Disabled for this video for smooth playback"
                    : "Temporarily suspended for smooth playback";
        }

        synchronized String otherPaused() {
            java.util.ArrayList<String> names = new java.util.ArrayList<>();
            if ((paused & VIBRANCE) != 0) names.add("Vibrance");
            if ((paused & DETAIL) != 0) names.add("Detail");
            if ((paused & CONTRAST) != 0) names.add("Contrast");
            return String.join(", ", names);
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
            return observe(nowMs, rendered, dropped, graphDropped, fps,
                    debandEnabled ? DEBAND : 0, autoQuality, currentTier);
        }

        synchronized boolean observe(long nowMs, int rendered, int dropped, int graphDropped, float fps,
                                     int enabled, boolean autoQuality, int currentTier) {
            return observe(nowMs, rendered, dropped, graphDropped, fps, enabled, autoQuality, currentTier, false);
        }

        synchronized boolean observe(long nowMs, int rendered, int dropped, int graphDropped, float fps,
                                     int enabled, boolean autoQuality, int currentTier, boolean hasHealthyBuffer) {
            return observeWindow(nowMs, rendered, dropped, graphDropped, fps, enabled, autoQuality,
                    currentTier, hasHealthyBuffer, false);
        }

        synchronized boolean observeHdr(long nowMs, int rendered, int dropped, int graphDropped,
                                        float fps, boolean adaptive, boolean canLowerBuffer, boolean hasHealthyBuffer) {
            return observeWindow(nowMs, rendered, dropped, graphDropped, fps,
                    (adaptive ? HDR_METER : 0) | (canLowerBuffer ? HDR_BUFFER : 0),
                    true, 0, hasHealthyBuffer, true);
        }

        private boolean observeWindow(long nowMs, int rendered, int dropped, int graphDropped, float fps,
                                      int enabled, boolean autoQuality, int currentTier, boolean hasHealthyBuffer, boolean hdr) {
            // HDR keeps the tone curve and gamut. Only the optional scene meter and the
            // 4K output buffer can go. Do not mistake a draining network buffer for GPU load.
            if (hdr && !hasHealthyBuffer) {
                noteDisruption(nowMs);
                return false;
            }
            boolean canStepTier = autoQuality && currentTier > ToneSettings.QUALITY_PERF;
            if (!autoQuality) enabled &= DEBAND;
            boolean canObserveCollapse = hasHealthyBuffer && !fallbackConsumed;
            boolean canRaiseTier = autoQuality && !tierRetried && autoTierCap < fullTier;
            if (enabled == 0 && !canStepTier && !canRaiseTier && !tierVerifying && !canObserveCollapse) {
                hasBaseline = false;
                consecutiveBad = 0;
                severeCollapseWindows = 0;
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
            float expectedFrames = effFps * (elapsed / 1000f);
            // Backpressured GPU slideshow (e.g. 2.4 fps on a 24 fps stream) while media buffer is full:
            // rendered frames crawl slowly (<40% of source fps) even if MediaCodec didn't log many drops.
            boolean backpressuredCollapse = hasHealthyBuffer && elapsed <= MAX_CONTIGUOUS_WINDOW_MS
                    && dR > 0 && dR < expectedFrames * 0.40f;
            if ((total < minFrames || invalidGap) && !backpressuredCollapse) {
                // Invalid/interrupted windows break consecutive-drop streaks; if significant drops occurred
                // during a degraded low-frame window, also restart smooth recovery progress.
                consecutiveBad = 0;
                severeCollapseWindows = 0;
                if (dD >= 2 && total > 0 && ((float) dD / (float) total) > 0.03f) {
                    smoothPlayMs = 0L;
                    retrySmoothMs = 0L;
                }
                return false;
            }
            long creditedMs = Math.min(elapsed, frameDurationMs);

            float dropRate = total > 0 ? (float) dD / (float) total : 0f;
            boolean severeCollapse = backpressuredCollapse || (dD >= 5 && dropRate >= (hdr ? 0.10f : 0.40f));
            boolean severe = severeCollapse || (dD >= 5 && dropRate >= 0.10f);
            boolean bad = dD >= 2 && dropRate > 0.03f;

            if (bad || severe) {
                smoothPlayMs = retrySmoothMs = 0L;
                if (tierVerifying) {
                    tierVerifying = false;
                    autoTierCap = Math.max(ToneSettings.QUALITY_PERF, autoTierCap - 1);
                    noteDisruption(nowMs);
                    return true;
                }
                if (verifying != 0) {
                    paused |= verifying;
                    verifying = consecutiveBad = 0;
                    severeCollapseWindows = 0;
                    return true;
                }
                if (!severe && ++consecutiveBad < 2) return false;
                consecutiveBad = 0;
                int available = enabled & ~paused;
                if ((available & DEBAND) != 0) {
                    paused |= DEBAND;
                    severeCollapseWindows = 0;
                } else if (canStepTier) {
                    fullTier = Math.max(fullTier, currentTier);
                    autoTierCap = Math.max(ToneSettings.QUALITY_PERF, Math.min(autoTierCap, currentTier) - 1);
                    noteDisruption(nowMs);
                } else if (available != 0) {
                    // Bit order gives Vibrance, Detail, then Contrast (including its scene meter).
                    int step = Integer.lowestOneBit(available);
                    paused |= step;
                    severeCollapseWindows = 0;
                    // The surface resizes: let it settle before judging the smaller buffer.
                    if (step == HDR_BUFFER) noteDisruption(nowMs);
                } else if (severeCollapse && canObserveCollapse) {
                    if (++severeCollapseWindows >= COLLAPSE_WINDOWS_FOR_FALLBACK) {
                        fallbackPending = true;
                        severeCollapseWindows = 0;
                        return true;
                    }
                    return false;
                } else {
                    if (!severeCollapse) severeCollapseWindows = 0;
                    return false;
                }
                return true;
            }

            consecutiveBad = 0;
            severeCollapseWindows = 0;
            if (verifying != 0 || tierVerifying) {
                retrySmoothMs += creditedMs;
                if (retrySmoothMs >= RETRY_CONFIRM_MS) {
                    verifying = 0;
                    tierVerifying = false;
                }
                return false;
            }
            int candidates = paused & enabled & ~retried;
            if (candidates != 0) {
                smoothPlayMs += creditedMs;
                if (smoothPlayMs >= RETRY_MS) {
                    // Bring the most recently suspended control back first, once per video.
                    verifying = Integer.highestOneBit(candidates);
                    retried |= verifying;
                    paused &= ~verifying;
                    smoothPlayMs = retrySmoothMs = 0L;
                    hasBaseline = false;
                    ignoreUntilMs = nowMs + 1000L;
                    return true;
                }
            } else if (canRaiseTier) {
                // Quality comes last, one step, once per video and only after a full smooth minute.
                smoothPlayMs += creditedMs;
                if (smoothPlayMs >= TIER_RETRY_MS) {
                    tierRetried = tierVerifying = true;
                    autoTierCap++;
                    smoothPlayMs = retrySmoothMs = 0L;
                    hasBaseline = false;
                    ignoreUntilMs = nowMs + 1000L;
                    return true;
                }
            }
            return false;
        }
    }

    // P8 also covers HLG and SDR. Require explicit BT.2020 PQ for that profile.
    // Never reinterpret a proprietary P5 base layer, an encrypted stream or a missing HDR tag as HDR10.
    final HdrPaths paths;
    final HdrEvidence.Session evidence;

    /** decoded: HDR metadata of the running decoder, which also knows what only the bitstream says. */
    HdrSignal signalOf(Format f, byte[] decoded) {
        HdrEvidence e = evidence.get(f);
        if (!e.convert) return HdrSignal.sdr(SdrPlan.Domain.of(f));
        if (e.signal == HdrEvidence.Signal.HLG) return HdrSignal.hlg();
        HdrMetadata film = HdrMetadata.parse(f.colorInfo == null ? null : f.colorInfo.hdrStaticInfo);
        if (film.peakSource().equals("default")) film = HdrMetadata.parse(decoded);
        return HdrSignal.pq(film, paths.film);
    }

    /** The name of a converted source, as Stream Info shows it. */
    String inputName(Format f) {
        HdrEvidence e = evidence.get(f);
        boolean hlg = e.signal == HdrEvidence.Signal.HLG;
        return !e.convert ? "SDR Cinema"
                : MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType) ? hlg ? "DV HLG base layer" : "DV base layer"
                : (MimeTypes.VIDEO_VP9.equals(f.sampleMimeType) ? "VP9 " : MimeTypes.VIDEO_AV1.equals(f.sampleMimeType) ? "AV1 " : "")
                    + (hlg ? "HLG" : "HDR10");
    }

    static boolean isEnhanceableSdr(Format f) {
        return f != null && isEnhanceableSdr(f, HdrEvidence.inspect(f));
    }

    static boolean isEnhanceableSdr(Format f, HdrEvidence evidence) {
        if (f.drmInitData != null || f.cryptoType != C.CRYPTO_TYPE_NONE) return false;
        if (f.sampleMimeType == null || !MimeTypes.isVideo(f.sampleMimeType)) return false;
        if (MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType)) return false;
        ColorInfo c = f.colorInfo;
        if (c != null && (c.colorTransfer == C.COLOR_TRANSFER_ST2084 || c.colorTransfer == C.COLOR_TRANSFER_HLG)) {
            return false;
        }
        // An HDR codec string without container tags, or sources that disagree: not SDR.
        if (!MimeTypes.VIDEO_H265.equals(f.sampleMimeType) && evidence.maybeHdr()) return false;
        // Re-inspecting the container here loses colour evidence obtained from the first keyframe.
        return !MimeTypes.VIDEO_H265.equals(f.sampleMimeType) || evidence.confirmedSdr;
    }
    static boolean allowsSdrEnhance(Format f, HdrEvidence e, ToneSettings controls, boolean allowUhdGl) {
        if (controls == null || !controls.sdrEnhanceActive() || !isEnhanceableSdr(f, e)) return false;
        if (!allowUhdGl && isUhdInput(f.width, f.height)) return false;
        return true;
    }

    static boolean allowsFormat(Format f, HdrEvidence e, ToneSettings controls, boolean allowUhdGl) {
        return allowsFormat(f, e, controls, allowUhdGl, allowUhdGl);
    }

    static boolean allowsFormat(Format f, HdrEvidence e, ToneSettings controls, boolean allowUhdSdr, boolean allowUhdHdr) {
        if (f == null || e == null) return false;
        boolean allowUhdGl = e.convert ? allowUhdHdr : allowUhdSdr;
        // On 1080p-UI / lightweight TVs (UHD_SDR_NATIVE), keep all 4K (SDR, HDR10, and DV) on the
        // native 4K hardware video plane by default; only <=1080p uses the experimental GL graph.
        if (!allowUhdGl && isUhdInput(f.width, f.height)) return false;
        if (e.convert) return true;
        if (e.canProbe) return false;
        return allowsSdrEnhance(f, e, controls, allowUhdGl);
    }

    boolean allowsProbe(Format f) {
        return f != null && (allowUhdSdrEnhance || allowUhdHdrConvert || !isUhdInput(f.width, f.height));
    }

    boolean accepts(Format f) {
        if (f == null) return false;
        return allowsFormat(f, evidence.get(f), controls, allowUhdSdrEnhance, allowUhdHdrConvert);
    }

    String skipReason(Format f, HdrEvidence e) {
        boolean hdr = e != null && e.convert;
        if (!(hdr ? allowUhdHdrConvert : allowUhdSdrEnhance) && f != null && isUhdInput(f.width, f.height)) {
            if (hdr) return "4K HDR/DV preserved on native 4K video layer";
            return "4K SDR preserved on native 4K video layer";
        }
        return e != null ? e.reason : "unknown";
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
            .setColorTransfer(evidence.get(f).signal == HdrEvidence.Signal.HLG ? C.COLOR_TRANSFER_HLG : C.COLOR_TRANSFER_ST2084)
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
