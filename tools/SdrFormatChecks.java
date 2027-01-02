package com.knikt.apltv;

import androidx.media3.common.C;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;

/** Host JVM smoke test. Classpath includes compiled app classes, Media3 and android.jar. */
public final class SdrFormatChecks {
    static void check(boolean expect, String mime, String codec, boolean protectedVideo, int space, int transfer) {
        if (SdrOutput.accepts(mime, codec, protectedVideo, space, transfer) != expect) {
            throw new AssertionError(codec + " " + space + "/" + transfer);
        }
    }
    static void assertEq(int actual, int expect, String label) {
        if (actual != expect) throw new AssertionError(label + ": got " + actual + " expected " + expect);
    }
    static void assertTrue(boolean cond, String label) {
        if (!cond) throw new AssertionError(label);
    }
    public static void main(String[] args) {
        String dv = MimeTypes.VIDEO_DOLBY_VISION, hevc = MimeTypes.VIDEO_H265;
        int wide = C.COLOR_SPACE_BT2020, pq = C.COLOR_TRANSFER_ST2084, unknown = Format.NO_VALUE;
        check(true, hevc, "hvc1.2.4.L150.90", false, wide, pq);
        check(true, dv, "dvhe.07.06", false, unknown, unknown);
        check(true, dv, "dvh1.07.06", false, wide, pq);
        check(true, dv, "hev1.08.05", false, wide, pq);
        check(true, dv, "dvhe.08.06", false, wide, pq);
        check(false, dv, "hev1.08.06", false, unknown, unknown);
        check(false, dv, "dvhe.08.06", false, wide, C.COLOR_TRANSFER_HLG);
        check(false, dv, "dvhe.05.06", false, wide, pq);
        check(false, dv, null, false, wide, pq);
        check(false, dv, "dvhe.07.06", false, wide, C.COLOR_TRANSFER_SDR);
        check(false, hevc, "hvc1.2.4.H150.B0", false, C.COLOR_SPACE_BT709, C.COLOR_TRANSFER_SDR);
        check(false, hevc, null, true, wide, pq);
        check(false, hevc, null, false, unknown, pq);
        check(false, MimeTypes.VIDEO_AV1, "av01", false, wide, pq);

        // Verify Android DataSpace constants and SdrWindow mode mappings.
        assertTrue(SdrWindow.isLinearDataspace(SdrWindow.DS_BT2020_LINEAR), "linear full");
        assertTrue(SdrWindow.isLinearDataspace(SdrWindow.DS_BT2020_LINEAR_EXT), "linear ext");
        assertTrue(!SdrWindow.isLinearDataspace(SdrWindow.DS_BT2020_SMPTE170M), "smpte170m not linear");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_BT2020_SMPTE170M), SdrWindow.MODE_BT2020_SMPTE170M, "mode 170m");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_BT2020_G22), SdrWindow.MODE_BT2020_G22, "mode g22");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_BT2020_LINEAR), SdrWindow.MODE_BT2020_LINEAR, "mode lin");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_BT2020_LINEAR_EXT), SdrWindow.MODE_BT2020_LINEAR, "mode lin ext");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_UNKNOWN), SdrWindow.MODE_BT709_G22, "mode fallback");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_DISPLAY_P3), SdrWindow.MODE_DISPLAY_P3_SRGB, "mode p3 srgb default");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_DISPLAY_P3, false), SdrWindow.MODE_DISPLAY_P3_SRGB, "mode p3 srgb");
        assertEq(SdrWindow.modeForDataspace(SdrWindow.DS_DISPLAY_P3, true), SdrWindow.MODE_DISPLAY_P3_LINEAR, "mode p3 hw srgb");
        assertTrue(SdrWindow.isLinearMode(SdrWindow.MODE_BT2020_LINEAR), "isLinear bt2020");
        assertTrue(SdrWindow.isLinearMode(SdrWindow.MODE_DISPLAY_P3_LINEAR), "isLinear p3");
        assertTrue(!SdrWindow.isLinearMode(SdrWindow.MODE_DISPLAY_P3_SRGB), "p3 srgb not linear");
        assertTrue(!SdrWindow.isLinearMode(SdrWindow.MODE_BT2020_SMPTE170M), "2020 170m not linear");
        assertTrue(!SdrWindow.isLinearMode(SdrWindow.MODE_BT2020_G22), "2020 g22 not linear");
        assertTrue(!SdrWindow.isLinearMode(SdrWindow.MODE_BT709_G22), "709 not linear");
        assertEq(SdrWindow.parseGamut(null), SdrWindow.GAMUT_BT709, "gamut null");
        assertEq(SdrWindow.parseGamut("bt709"), SdrWindow.GAMUT_BT709, "gamut bt709");
        assertEq(SdrWindow.parseGamut("p3"), SdrWindow.GAMUT_DISPLAY_P3, "gamut p3");
        assertEq(SdrWindow.parseGamut("Display-P3"), SdrWindow.GAMUT_DISPLAY_P3, "gamut display-p3");
        assertEq(SdrWindow.parseGamut("bt2020"), SdrWindow.GAMUT_BT2020, "gamut bt2020");
        assertEq(SdrWindow.parseGamut("1"), SdrWindow.GAMUT_BT2020, "gamut legacy 1");
        assertTrue("P3".equals(SdrWindow.gamutName(SdrWindow.GAMUT_DISPLAY_P3)), "gamutName p3");
        assertTrue("BT2020".equals(SdrWindow.gamutName(SdrWindow.GAMUT_BT2020)), "gamutName 2020");
        assertTrue("BT709".equals(SdrWindow.gamutName(SdrWindow.GAMUT_BT709)), "gamutName 709");
        assertTrue("p3".equals(SdrWindow.dsName(SdrWindow.DS_DISPLAY_P3)), "dsName p3");
        assertTrue(!SdrWindow.hasEglExt("EGL_EXT_gl_colorspace_display_p3_passthrough,EGL_EXT_gl_colorspace_bt2020_linear", "EGL_EXT_gl_colorspace_display_p3"), "exact egl token no false positive");
        assertTrue(SdrWindow.hasEglExt("EGL_EXT_gl_colorspace_display_p3_passthrough,EGL_EXT_gl_colorspace_display_p3", "EGL_EXT_gl_colorspace_display_p3"), "exact egl token match");
        assertTrue("BT2020_LINEAR".equals(SdrWindow.modeName(SdrWindow.MODE_BT2020_LINEAR)), "modeName");
        assertTrue("DISPLAY_P3_SRGB".equals(SdrWindow.modeName(SdrWindow.MODE_DISPLAY_P3_SRGB)), "modeName p3 srgb");
        assertTrue("BT.2020 Linear".equals(SdrWindow.modeLabel(SdrWindow.MODE_BT2020_LINEAR)), "modeLabel");

        // Verify cropped-4K UHD input detection (e.g. 3832x1596 scope, 2880x2160 4:3) vs 1440p/1080p.
        assertTrue(SdrOutput.isUhdInput(3840, 2160), "4k full");
        assertTrue(SdrOutput.isUhdInput(3832, 1596), "4k scope cropped");
        assertTrue(SdrOutput.isUhdInput(3680, 1536), "4k ultrawide");
        assertTrue(SdrOutput.isUhdInput(2880, 2160), "4k 4:3 pillarboxed");
        assertTrue(!SdrOutput.isUhdInput(2560, 1440), "1440p not 4k");
        assertTrue(!SdrOutput.isUhdInput(2048, 1080), "2k dci not 4k");
        assertTrue(!SdrOutput.isUhdInput(1920, 1080), "1080p not 4k");
        assertTrue(!SdrOutput.isUhdInput(0, 0), "0x0 not 4k");
        assertTrue(!SdrOutput.isUhdInput(-1, -1), "unset not 4k");

        // Verify FP16 linear surface disables 8-bit linear dithering even if GL_RED_BITS reports 8.
        SdrWindow fp16Win = new SdrWindow(true);
        fp16Win.eglConfigLabel = "fp16";
        fp16Win.setColorFormat(8, 8, 8, 8, 16, true);
        assertTrue(fp16Win.isFloatSurface(), "fp16 float flag");
        assertEq(fp16Win.effectiveBits(), 16, "fp16 effective bits");
        assertTrue(fp16Win.linearDitherSteps() == 0f, "fp16 no linear dither");
        assertTrue(fp16Win.outputDitherSteps(SdrWindow.MODE_DISPLAY_P3_SRGB, true) == 0f, "fp16 no output dither");
        assertTrue("16F".equals(fp16Win.bitDepthLabel()), "fp16 label");
        assertTrue("16F".equals(fp16Win.shortBitTag()), "fp16 tag");

        SdrWindow tenBitWin = new SdrWindow(true);
        tenBitWin.eglConfigLabel = "1010102";
        tenBitWin.setColorFormat(10, 10, 10, 2, 10, false);
        assertTrue(!tenBitWin.isFloatSurface(), "10-bit fixed");
        assertEq(tenBitWin.effectiveBits(), 10, "10-bit effective");
        assertTrue(tenBitWin.linearDitherSteps() == 1023f, "10-bit dither steps");
        assertTrue(tenBitWin.outputDitherSteps(SdrWindow.MODE_DISPLAY_P3_SRGB, true) == 1023f, "10-bit p3 dither steps");
        assertTrue(tenBitWin.outputDitherSteps(SdrWindow.MODE_DISPLAY_P3_LINEAR, true) == 0f, "10-bit hw srgb no shader dither");
        assertTrue("10-bit".equals(tenBitWin.bitDepthLabel()), "10-bit label");

        SdrWindow eightBitWin = new SdrWindow(true);
        eightBitWin.eglConfigLabel = "8888";
        eightBitWin.setColorFormat(8, 8, 8, 8, 8, false);
        assertTrue(!eightBitWin.isFloatSurface(), "8-bit fixed");
        assertEq(eightBitWin.effectiveBits(), 8, "8-bit effective");
        assertTrue(eightBitWin.linearDitherSteps() == 255f, "8-bit dither steps");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_DISPLAY_P3_SRGB, true) == 255f, "8-bit p3 srgb dither");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_DISPLAY_P3_SRGB, false) == 0f, "8-bit no hpFbo no dither");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_DISPLAY_P3_LINEAR, true) == 0f, "8-bit p3 hw srgb no dither");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_BT2020_SMPTE170M, true) == 255f, "8-bit 2020 170m dither");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_BT2020_G22, true) == 255f, "8-bit 2020 g22 dither");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_BT2020_LINEAR, true) == 0f, "8-bit 2020 linear no dither");
        assertTrue(eightBitWin.outputDitherSteps(SdrWindow.MODE_BT709_G22, true) == 0f, "8-bit bt709 no dither");
        assertTrue("8-bit".equals(eightBitWin.bitDepthLabel()), "8-bit label");

        // SDR Cinema Enhancement ToneSettings parsing & clamping + SDR stream eligibility
        ToneSettings offTone = ToneSettings.parse("auto,75,0,22,0,0");
        assertTrue(!offTone.sdrEnhanceActive(), "6-field tone keeps SDR enhancement off");
        ToneSettings projector = ToneSettings.parse("fixed,85,2,20,1,0,90,0,20,0,perf,60");
        assertTrue(projector.sdrBrightness == 60 && projector.sdrQuality == ToneSettings.QUALITY_PERF
            && projector.sdrDetail == 90 && projector.sdrDeband == 0, "Projector controls reach Performance mode");
        assertTrue(!projector.adaptive && projector.white == 85 && projector.shadows == 2
            && projector.gamma == 20 && projector.mid == 1, "Projector control retains separate HDR parameters");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,0,0,0,0,auto,60").sdrEnhanceActive(), "Brightness alone activates SDR");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,0,0,0,0,perf,999").sdrBrightness == 100, "SDR brightness capped");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,100,100,100,100,perf").sdrBrightness == 0, "Legacy custom values retain neutral brightness");
        ToneSettings cinemaTone = ToneSettings.parse("auto,75,0,22,0,0,30,30,20,40");
        assertTrue(cinemaTone.sdrEnhanceActive(), "10-field cinema tone activates SDR enhancement");
        assertTrue(cinemaTone.sdrDetail == 30 && cinemaTone.sdrContrast == 30 && cinemaTone.sdrVibrance == 20 && cinemaTone.sdrDeband == 40, "10-field values parsed");
        ToneSettings clampedTone = ToneSettings.parse("auto,75,0,22,0,0,-10,150,20,40");
        assertTrue(clampedTone.sdrDetail == 0 && clampedTone.sdrContrast == 100, "SDR enhancement values clamped 0..100");
        assertTrue(SdrOutput.isEnhanceableSdr(new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H264).build()), "Plain H.264 SDR is enhanceable");
        assertTrue(!SdrOutput.isEnhanceableSdr(new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_DOLBY_VISION).build()), "Dolby Vision is not routed to SDR enhance");
        assertTrue(!SdrOutput.isEnhanceableSdr(new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT2020)
                        .setColorTransfer(C.COLOR_TRANSFER_ST2084).build()).build()), "HDR10 PQ is not routed to SDR enhance");
        assertTrue(!SdrOutput.isEnhanceableSdr(new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT2020)
                        .setColorTransfer(C.COLOR_TRANSFER_HLG).build()).build()), "HLG is not routed to SDR enhance");
        assertTrue(!SdrOutput.isEnhanceableSdr(new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265).build()), "Untagged HEVC (potential hidden HDR10) must probe before SDR enhance");
        assertTrue(SdrOutput.isEnhanceableSdr(new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT709)
                        .setColorTransfer(C.COLOR_TRANSFER_SDR).build()).build()), "Explicit BT.709 SDR HEVC is enhanceable");

        // GPU tier auto-detection (Shield/flagships -> full 9-tap, TV SoCs -> lean 5-tap)
        assertTrue(RgbToneMap.isHighTierGpu("NVIDIA Tegra"), "Shield TV uses full shader");
        assertTrue(RgbToneMap.isHighTierGpu("Adreno (TM) 750"), "Flagship Adreno 7xx uses full shader");
        assertTrue(RgbToneMap.isHighTierGpu("Mali-G715"), "Flagship Mali-G715 uses full shader");
        assertTrue(RgbToneMap.isHighTierGpu("Immortalis-G720"), "Immortalis uses full shader");
        assertTrue(!RgbToneMap.isHighTierGpu("Mali-G52"), "Hisense 100L9G / TCL Mali-G52 uses lean 5-tap shader");
        assertTrue(!RgbToneMap.isHighTierGpu("Mali-G57 MC2"), "Mali-G57 TV SoC uses lean 5-tap shader");
        assertTrue(!RgbToneMap.isHighTierGpu("Mali-G31"), "Chromecast / Onn Mali-G31 uses lean 5-tap shader");
        assertTrue(!RgbToneMap.isHighTierGpu("PowerVR Rogue GE8300"), "Fire TV Stick PowerVR uses lean 5-tap shader");
        assertTrue(!RgbToneMap.isHighTierGpu("PowerVR B-Series BXM-8-256"), "Google TV Streamer IMG uses lean 5-tap shader");
        assertTrue(!RgbToneMap.isHighTierGpu(null), "Unknown GPU safely defaults to lean 5-tap shader");

        // 3-tier SDR processing quality parsing & Auto resolver (GPU + resolution + fps)
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60").sdrQuality == ToneSettings.QUALITY_AUTO, "10-field defaults to Auto");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60,perf").sdrQuality == ToneSettings.QUALITY_PERF, "11-field perf parsed");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60,high").sdrQuality == ToneSettings.QUALITY_HIGH, "11-field high parsed");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60,pro").sdrQuality == ToneSettings.QUALITY_PRO, "11-field pro parsed");
        assertTrue(SdrOutput.resolveTier(ToneSettings.QUALITY_AUTO, false, 1920, 1080, 24f) == ToneSettings.QUALITY_PERF, "Auto + TV SoC -> Performance");
        assertTrue(SdrOutput.resolveTier(ToneSettings.QUALITY_AUTO, true, 1920, 1080, 60f) == ToneSettings.QUALITY_PRO, "Auto + Shield 1080p60 -> Cinema Pro");
        assertTrue(SdrOutput.resolveTier(ToneSettings.QUALITY_AUTO, true, 3840, 2160, 23.976f) == ToneSettings.QUALITY_PRO, "Auto + Shield 4K24 -> Cinema Pro");
        assertTrue(SdrOutput.resolveTier(ToneSettings.QUALITY_AUTO, true, 3840, 2160, 60f) == ToneSettings.QUALITY_HIGH, "Auto + Shield 4K60 -> High headroom");
        assertTrue(SdrOutput.resolveTier(ToneSettings.QUALITY_PRO, false, 1920, 1080, 24f) == ToneSettings.QUALITY_PRO, "Manual Cinema Pro override respected");

        // DebandGuard adaptive frame-drop state machine
        SdrOutput.DebandGuard g = new SdrOutput.DebandGuard();
        g.noteDisruption(1000L); // ignore startup/seek until 4000ms
        assertTrue(!g.observe(2500L, 10, 8, 24f, true) && !g.isSuspended(), "Drops during settle window ignored");
        // Establish baseline after settle window
        assertTrue(!g.observe(4100L, 100, 10, 24f, true) && !g.isSuspended(), "Baseline captured");
        // First bad 2s window (3 drops / 48 frames = 6.25% > 3%) does not suspend yet
        assertTrue(!g.observe(6200L, 145, 13, 24f, true) && !g.isSuspended(), "Single bad window waits for confirmation");
        // Second consecutive bad 2s window suspends de-banding
        assertTrue(g.observe(8300L, 190, 16, 24f, true) && g.isSuspended(), "Two consecutive bad windows suspend de-banding");
        assertTrue(g.state() == SdrOutput.DebandGuard.STATE_SUSPENDED && !g.statusText().isEmpty(), "Suspended status reported");
        // 30s of verified smooth playback (15 x 2s windows) triggers single automatic retry
        long simT = 8300L;
        int simR = 190;
        for (int w = 0; w < 14; w++) {
            simT += 2000L; simR += 48;
            assertTrue(!g.observe(simT, simR, 16, 24f, true) && g.isSuspended(), "Still suspended before 30s smooth play (" + w + ")");
        }
        simT += 2000L; simR += 48;
        assertTrue(g.observe(simT, simR, 16, 24f, true) && !g.isSuspended() && g.state() == SdrOutput.DebandGuard.STATE_RETRYING, "Single retry after 30s smooth playback");
        // Drops return on retry -> disabled for remainder of video
        simT += 1100L; simR += 26;
        assertTrue(!g.observe(simT, simR, 16, 24f, true), "Retry baseline captured after 1s settle");
        simT += 2100L; simR += 46;
        assertTrue(g.observe(simT, simR, 20, 24f, true) && g.isSuspended() && g.state() == SdrOutput.DebandGuard.STATE_DISABLED, "Returning drops disable de-banding for video");
        // Manual edit resets cleanly to ACTIVE
        g.resetForManualChange(50000L);
        assertTrue(!g.isSuspended() && g.state() == SdrOutput.DebandGuard.STATE_ACTIVE, "Manual slider edit resets guard");

        // Issue 1 regression: drops late in the 3s startup settle window must NOT bleed into first evaluation window
        SdrOutput.DebandGuard gStart = new SdrOutput.DebandGuard();
        gStart.noteDisruption(0L); // ignore until 3000ms
        assertTrue(!gStart.observe(1000L, 24, 0, 24f, true), "t=1s settle");
        assertTrue(!gStart.observe(2500L, 54, 6, 24f, true), "t=2.5s settle with 6 startup drops");
        assertTrue(!gStart.observe(3000L, 66, 6, 24f, true), "t=3.0s fresh baseline after settle");
        assertTrue(!gStart.observe(4500L, 102, 6, 24f, true) && !gStart.isSuspended(), "t=4.5s must not suspend from startup drops");
        assertTrue(!gStart.observe(5100L, 116, 6, 24f, true) && !gStart.isSuspended(), "t=5.1s zero post-settle drops keeps deband active");

        // Issue 2 regression: pausing 60s must NOT count toward 30s smooth recovery (both paused ticks & timestamp jump)
        SdrOutput.DebandGuard gPause = new SdrOutput.DebandGuard();
        gPause.observe(0L, 0, 0, 24f, true);
        assertTrue(gPause.observe(2000L, 40, 8, 24f, true) && gPause.isSuspended(), "Suspended at 2s");
        // Simulate 60s pause (no frames rendered while paused, then 4.5s smooth play after resume)
        assertTrue(!gPause.observe(62000L, 40, 8, 24f, true) && gPause.isSuspended(), "60s pause jump does not credit smooth time");
        assertTrue(!gPause.observe(64000L, 88, 8, 24f, true) && gPause.isSuspended(), "2s post-resume still suspended");
        assertTrue(!gPause.observe(66500L, 148, 8, 24f, true) && gPause.isSuspended(), "4.5s post-resume still suspended");
        // Also test active ticks with 0 rendered frames during pause
        for (int p = 0; p < 15; p++) {
            assertTrue(!gPause.observe(68500L + p * 2000L, 148, 8, 24f, true) && gPause.isSuspended(), "Paused ticks credit 0ms");
        }

        // Issue 3 regression: retryUsed persists after successful 10s retry -> second drop disables permanently
        SdrOutput.DebandGuard gOnce = new SdrOutput.DebandGuard();
        gOnce.observe(0L, 0, 0, 24f, true);
        assertTrue(gOnce.observe(2000L, 40, 8, 24f, true) && gOnce.state() == SdrOutput.DebandGuard.STATE_SUSPENDED, "First suspend");
        long t1 = 2000L; int r1 = 40;
        for (int w = 0; w < 15; w++) { t1 += 2000L; r1 += 48; gOnce.observe(t1, r1, 8, 24f, true); }
        assertEq(gOnce.state(), SdrOutput.DebandGuard.STATE_RETRYING, "Entered single retry");
        t1 += 1000L; r1 += 24; gOnce.observe(t1, r1, 8, 24f, true); // baseline after 1s settle
        for (int w = 0; w < 5; w++) { t1 += 2000L; r1 += 48; gOnce.observe(t1, r1, 8, 24f, true); }
        assertEq(gOnce.state(), SdrOutput.DebandGuard.STATE_ACTIVE, "Retry succeeded after 10s smooth play");
        // Drops return later in the same video -> straight to STATE_DISABLED, never retries again
        t1 += 2000L; r1 += 40;
        assertTrue(gOnce.observe(t1, r1, 16, 24f, true) && gOnce.state() == SdrOutput.DebandGuard.STATE_DISABLED, "Second drop disables for rest of video");
        for (int w = 0; w < 20; w++) {
            t1 += 2000L; r1 += 48;
            assertTrue(!gOnce.observe(t1, r1, 16, 24f, true) && gOnce.state() == SdrOutput.DebandGuard.STATE_DISABLED, "Never retries a second time");
        }

        // Auto adaptive quality fallback: Cinema Pro -> Cinema Pro (no deband) -> High -> Performance; manual untouched
        SdrOutput.DebandGuard gAuto = new SdrOutput.DebandGuard();
        gAuto.observe(0L, 0, 0, 24f, true, true, ToneSettings.QUALITY_PRO);
        assertTrue(gAuto.observe(2000L, 40, 8, 24f, true, true, ToneSettings.QUALITY_PRO)
                && gAuto.isSuspended() && gAuto.autoTierCap() == ToneSettings.QUALITY_PRO, "Step 1 suspends deband first");
        assertTrue(gAuto.observe(4000L, 80, 16, 24f, true, true, ToneSettings.QUALITY_PRO)
                && gAuto.autoTierCap() == ToneSettings.QUALITY_HIGH, "Step 2 drops Auto Cinema Pro -> High");
        assertTrue(!gAuto.observe(7000L, 152, 16, 24f, true, true, ToneSettings.QUALITY_HIGH), "Baseline after tier step settle");
        assertTrue(gAuto.observe(9000L, 192, 24, 24f, true, true, ToneSettings.QUALITY_HIGH)
                && gAuto.autoTierCap() == ToneSettings.QUALITY_PERF, "Step 3 drops Auto High -> Performance");
        SdrOutput.DebandGuard gManual = new SdrOutput.DebandGuard();
        gManual.observe(0L, 0, 0, 24f, true, false, ToneSettings.QUALITY_PRO);
        assertTrue(gManual.observe(2000L, 40, 8, 24f, true, false, ToneSettings.QUALITY_PRO) && gManual.isSuspended(), "Manual suspends deband");
        assertTrue(!gManual.observe(4000L, 80, 16, 24f, true, false, ToneSettings.QUALITY_PRO)
                && gManual.autoTierCap() == ToneSettings.QUALITY_PRO, "Manual quality selection is never downgraded");

        // Severe burst (>=10% & >=5 drops in one window) suspends immediately
        SdrOutput.DebandGuard g2 = new SdrOutput.DebandGuard();
        g2.observe(1000L, 100, 0, 24f, true);
        assertTrue(g2.observe(3100L, 140, 8, 24f, true) && g2.isSuspended(), "Severe burst suspends immediately");

        // v154 Finding 1 regression: GL video-graph drops already counted in renderedOutputBufferCount
        // 48 frames enter graph, 5 dropped in graph -> true drop rate 5/48 = 10.42% (>=10% severe -> immediate suspend)
        SdrOutput.DebandGuard gGraph = new SdrOutput.DebandGuard();
        gGraph.observe(0L, 0, 0, 0, 24f, true, true, ToneSettings.QUALITY_PRO);
        assertTrue(gGraph.observe(2000L, 48, 5, 5, 24f, true, true, ToneSettings.QUALITY_PRO) && gGraph.isSuspended(),
                "Graph-level 5/48 (10.42%) drops trigger immediate severe protection without double-counting");
        // Mixed 3 decoder drops + 2 graph drops across 48 total frames (dR=45, dD=5, dGraph=2 -> total=48, 10.42%)
        SdrOutput.DebandGuard gMixed = new SdrOutput.DebandGuard();
        gMixed.observe(0L, 0, 0, 0, 24f, true, false, ToneSettings.QUALITY_PRO);
        assertTrue(gMixed.observe(2000L, 45, 5, 2, 24f, true, false, ToneSettings.QUALITY_PRO) && gMixed.isSuspended(),
                "Mixed decoder+graph drops compute accurate denominator");

        // v154 Finding 2a regression: two isolated bad windows separated by an unreported 60s interruption must NOT suspend
        SdrOutput.DebandGuard gIso = new SdrOutput.DebandGuard();
        gIso.observe(0L, 0, 0, 24f, true);
        assertTrue(!gIso.observe(2000L, 45, 3, 24f, true) && !gIso.isSuspended(), "First isolated bad window");
        assertTrue(!gIso.observe(62000L, 47, 3, 24f, true) && !gIso.isSuspended(), "60s unreported interruption clears streak");
        assertTrue(!gIso.observe(64000L, 92, 6, 24f, true) && !gIso.isSuspended(), "Second isolated bad window after 60s does not suspend");

        // v154 Finding 2b regression: 28s smooth play + severely degraded low-frame window + 2s smooth play must NOT retry
        SdrOutput.DebandGuard gLow = new SdrOutput.DebandGuard();
        gLow.observe(0L, 0, 0, 24f, true);
        assertTrue(gLow.observe(2000L, 40, 8, 24f, true) && gLow.isSuspended(), "Suspended before recovery test");
        long tLow = 2000L; int rLow = 40;
        for (int w = 0; w < 14; w++) {
            tLow += 2000L; rLow += 48;
            assertTrue(!gLow.observe(tLow, rLow, 8, 24f, true) && gLow.isSuspended(), "28s smooth play (" + w + ")");
        }
        // Severely degraded low-frame window (only 8 frames total, 5 dropped -> resets smooth recovery timer)
        tLow += 2000L; rLow += 3;
        assertTrue(!gLow.observe(tLow, rLow, 13, 24f, true) && gLow.isSuspended(), "Degraded low-frame window restarts recovery");
        // Next 2s smooth window must NOT push smoothPlayMs over 30s
        tLow += 2000L; rLow += 48;
        assertTrue(!gLow.observe(tLow, rLow, 13, 24f, true) && gLow.isSuspended(), "2s after degraded window stays suspended");

        // Hisense regression: Auto can already be at Performance with de-banding off.
        ToneSettings hisense = ToneSettings.parse("auto,75,0,22,0,0,100,100,10,0,auto");
        int mask = SdrOutput.DebandGuard.effects(hisense);
        SdrOutput.DebandGuard tv = new SdrOutput.DebandGuard();
        tv.observe(0, 0, 0, 0, 24f, mask, true, 1);
        assertTrue(tv.observe(2000, 32, 16, 0, 24f, mask, true, 1)
                && tv.pausedMask() == SdrOutput.DebandGuard.VIBRANCE && !tv.isSuspended(),
                "Auto Performance suspends Vibrance before Detail and Contrast");
        assertTrue("Vibrance".equals(tv.otherPaused()) && hisense.sdrVibrance == 10,
                "Only the rendering path changes, saved controls remain intact");
        for (int k = 1; k <= 15; k++) tv.observe(2000 + k*2000, 32 + k*48, 16, 0, 24f, mask, true, 1);
        assertEq(tv.pausedMask(), 0, "Vibrance gets one smooth-play retry");
        tv.observe(33000, 776, 16, 0, 24f, mask, true, 1);
        tv.observe(35000, 808, 32, 0, 24f, mask, true, 1);
        assertEq(tv.pausedMask(), SdrOutput.DebandGuard.VIBRANCE, "Failed retry suspends Vibrance again");
        tv.observe(37000, 840, 48, 0, 24f, mask, true, 1);
        assertEq(tv.pausedMask(), SdrOutput.DebandGuard.VIBRANCE | SdrOutput.DebandGuard.DETAIL,
                "Further drops can suspend Detail without restoring Vibrance");
        tv.resetForManualChange(38000);
        tv.observe(42000, 0, 0, 0, 24f, mask, false, 1);
        tv.observe(44000, 30, 18, 0, 24f, mask, false, 1);
        assertEq(tv.pausedMask(), 0, "Manual mode retains user choices after reset");
        assertTrue(RgbToneMap.useCinemaPlus(true, 3, 1920, 1080), "Shield HD upgraded Cinema Pro");
        assertTrue(!RgbToneMap.useCinemaPlus(true, 3, 3840, 1600)
                && !RgbToneMap.useCinemaPlus(true, 2, 1920, 1080)
                && !RgbToneMap.useCinemaPlus(false, 3, 1920, 1080), "Preserve UHD, High and lightweight paths");

        // v162 Hisense 4K SDR native bypass: 1080p-UI non-Shield TVs keep 4K SDR on native 4K video layer,
        // while keeping 1080p SDR enhancement on Hisense and 4K SDR Cinema Pro on Shield TV & phones.
        assertTrue(!SdrOutput.shouldAllowUhdSdrEnhance(true, false, false), "Hisense 1080p-UI TV bypasses 4K SDR GL");
        assertTrue(SdrOutput.shouldAllowUhdSdrEnhance(true, true, true), "Shield 4K keeps 4K SDR GL");
        assertTrue(SdrOutput.shouldAllowUhdSdrEnhance(true, false, true), "Shield 1080p keeps 4K SDR GL");
        assertTrue(SdrOutput.shouldAllowUhdSdrEnhance(true, true, false), "4K-UI Android TV keeps 4K SDR GL");
        assertTrue(SdrOutput.shouldAllowUhdSdrEnhance(false, false, false), "Pixel / mobile keeps 4K SDR GL");

        // v163 4K SDR Supersampled 1080p policy & exact aspect-preserving Presentation sizing
        assertEq(SdrOutput.resolveUhdSdrPolicy(true, false, false, false), SdrOutput.UHD_SDR_NATIVE, "Hisense default -> Native 4K");
        assertEq(SdrOutput.resolveUhdSdrPolicy(true, false, false, true), SdrOutput.UHD_SDR_SUPERSAMPLE, "Hisense supersample -> Enhanced 1080p");
        assertEq(SdrOutput.resolveUhdSdrPolicy(true, true, true, true), SdrOutput.UHD_SDR_FULL, "Shield 4K never supersamples");
        assertEq(SdrOutput.resolveUhdSdrPolicy(true, false, true, true), SdrOutput.UHD_SDR_FULL, "Shield 1080p stays full policy");
        assertEq(SdrOutput.resolveUhdSdrPolicy(true, true, false, true), SdrOutput.UHD_SDR_FULL, "4K-UI TV stays full policy");
        assertEq(SdrOutput.resolveUhdSdrPolicy(false, false, false, true), SdrOutput.UHD_SDR_FULL, "Pixel / mobile stays full policy");
        int[] ss169 = SdrOutput.supersampleSize(3840, 2160);
        assertTrue(ss169 != null && ss169[0] == 1920 && ss169[1] == 1080, "3840x2160 -> 1920x1080");
        int[] ssScope = SdrOutput.supersampleSize(3840, 1600);
        assertTrue(ssScope != null && ssScope[0] == 1920 && ssScope[1] == 800, "3840x1600 -> 1920x800");
        int[] ssCrop = SdrOutput.supersampleSize(3832, 1596);
        assertTrue(ssCrop != null && ssCrop[0] == 1920 && ssCrop[1] == 800, "3832x1596 -> 1920x800");
        int[] ss43 = SdrOutput.supersampleSize(2880, 2160);
        assertTrue(ss43 != null && ss43[0] == 1440 && ss43[1] == 1080, "2880x2160 -> 1440x1080");
        assertTrue(SdrOutput.supersampleSize(1920, 1080) == null, "1080p returns null");
        assertTrue(SdrOutput.supersampleSize(0, 0) == null, "0x0 returns null");

        Format uhdSdrHevc = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265).setWidth(3840).setHeight(2160)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT709)
                        .setColorTransfer(C.COLOR_TRANSFER_SDR).build()).build();
        Format uhdHdr10 = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265).setWidth(3840).setHeight(2160)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT2020)
                        .setColorTransfer(C.COLOR_TRANSFER_ST2084).build()).build();
        Format uhdDvP8 = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_DOLBY_VISION).setCodecs("dvhe.08.06").setWidth(3840).setHeight(2160)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT2020)
                        .setColorTransfer(C.COLOR_TRANSFER_ST2084).build()).build();
        Format uhdDvP7 = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_DOLBY_VISION).setCodecs("dvhe.07.06").setWidth(3840).setHeight(2160).build();
        Format hdSdrH264 = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H264).setWidth(1920).setHeight(1080).build();
        Format hdHdr10 = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_H265).setWidth(1920).setHeight(1080)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT2020)
                        .setColorTransfer(C.COLOR_TRANSFER_ST2084).build()).build();
        Format hdDvP8 = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(MimeTypes.VIDEO_DOLBY_VISION).setCodecs("dvhe.08.06").setWidth(1920).setHeight(1080)
                .setColorInfo(new androidx.media3.common.ColorInfo.Builder()
                        .setColorSpace(C.COLOR_SPACE_BT2020)
                        .setColorTransfer(C.COLOR_TRANSFER_ST2084).build()).build();
        HdrEvidence uhdEv = HdrEvidence.inspect(uhdSdrHevc);
        HdrEvidence hdEv = HdrEvidence.inspect(hdSdrH264);
        assertTrue(!SdrOutput.allowsSdrEnhance(uhdSdrHevc, uhdEv, cinemaTone, false), "Hisense skips GL for 4K SDR");
        assertTrue(SdrOutput.allowsSdrEnhance(hdSdrH264, hdEv, cinemaTone, false), "Hisense keeps GL for 1080p SDR");
        assertTrue(SdrOutput.allowsSdrEnhance(uhdSdrHevc, uhdEv, cinemaTone, true), "Shield/Pixel keeps GL for 4K SDR");
        // v165: On 1080p-UI TVs (allowUhdGl=false), ALL 4K (SDR, HDR10, DV P7/P8) route to default native 4K player,
        // while <=1080p (SDR, HDR10, DV) stay in experimental GL mode; Shield/Pixel (allowUhdGl=true) keep all 4K.
        assertTrue(!SdrOutput.allowsFormat(uhdSdrHevc, uhdEv, cinemaTone, false), "1080p TV routes 4K SDR to native player");
        assertTrue(!SdrOutput.allowsFormat(uhdHdr10, HdrEvidence.inspect(uhdHdr10), offTone, false), "1080p TV routes 4K HDR10 to native player");
        assertTrue(!SdrOutput.allowsFormat(uhdDvP8, HdrEvidence.inspect(uhdDvP8), offTone, false), "1080p TV routes 4K DV P8 to native player");
        assertTrue(!SdrOutput.allowsFormat(uhdDvP7, HdrEvidence.inspect(uhdDvP7), offTone, false), "1080p TV routes 4K DV P7 to native player");
        assertTrue(SdrOutput.allowsFormat(hdSdrH264, hdEv, cinemaTone, false), "1080p TV keeps 1080p SDR in experimental mode");
        assertTrue(SdrOutput.allowsFormat(hdHdr10, HdrEvidence.inspect(hdHdr10), offTone, false), "1080p TV keeps 1080p HDR10 in experimental mode");
        assertTrue(SdrOutput.allowsFormat(hdDvP8, HdrEvidence.inspect(hdDvP8), offTone, false), "1080p TV keeps 1080p DV P8 in experimental mode");
        assertTrue(SdrOutput.allowsFormat(uhdSdrHevc, uhdEv, cinemaTone, true), "Shield/Pixel keeps 4K SDR in experimental mode");
        assertTrue(SdrOutput.allowsFormat(uhdHdr10, HdrEvidence.inspect(uhdHdr10), offTone, true), "Shield/Pixel keeps 4K HDR10 in experimental mode");
        assertTrue(SdrOutput.allowsFormat(uhdDvP8, HdrEvidence.inspect(uhdDvP8), offTone, true), "Shield/Pixel keeps 4K DV P8 in experimental mode");
        assertTrue(SdrOutput.allowsFormat(uhdDvP7, HdrEvidence.inspect(uhdDvP7), offTone, true), "Shield/Pixel keeps 4K DV P7 in experimental mode");

        // v162 DebandGuard GPU collapse safety fallback (backpressured 2.4 fps slideshow with full media buffer)
        SdrOutput.DebandGuard gCollapse = new SdrOutput.DebandGuard();
        int allFx = SdrOutput.DebandGuard.effects(cinemaTone); // deband+vibrance+detail+contrast
        gCollapse.observe(0L, 0, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true);
        // Shed deband, vibrance, detail, contrast first (4 windows of 5 frames / 2s = 2.5 fps)
        assertTrue(gCollapse.observe(2000L, 5, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && !gCollapse.isFallbackPending(), "Collapse step 1 sheds deband");
        assertTrue(gCollapse.observe(4000L, 10, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && !gCollapse.isFallbackPending(), "Collapse step 2 sheds vibrance");
        assertTrue(gCollapse.observe(6000L, 15, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && !gCollapse.isFallbackPending(), "Collapse step 3 sheds detail");
        assertTrue(gCollapse.observe(8000L, 20, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && !gCollapse.isFallbackPending(), "Collapse step 4 sheds contrast");
        // Now all optional effects are shed; 3 consecutive collapse windows trigger one-shot native fallback
        assertTrue(!gCollapse.observe(10000L, 25, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && !gCollapse.isFallbackPending(), "Post-shed collapse 1/3");
        assertTrue(!gCollapse.observe(12000L, 30, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && !gCollapse.isFallbackPending(), "Post-shed collapse 2/3");
        assertTrue(gCollapse.observe(14000L, 35, 0, 0, 24f, allFx, true, ToneSettings.QUALITY_PERF, true) && gCollapse.isFallbackPending(), "Post-shed collapse 3/3 triggers native fallback");
        assertTrue(gCollapse.consumeNativeFallback(), "Native fallback consumed once");
        assertTrue(!gCollapse.consumeNativeFallback(), "Native fallback is strictly one-shot");

        // Manual mode GPU collapse (no tier stepping, only deband shed) still falls back after 3 sustained collapse windows
        SdrOutput.DebandGuard gManCollapse = new SdrOutput.DebandGuard();
        gManCollapse.observe(0L, 0, 0, 0, 24f, allFx, false, ToneSettings.QUALITY_HIGH, true);
        assertTrue(gManCollapse.observe(2000L, 5, 0, 0, 24f, allFx, false, ToneSettings.QUALITY_HIGH, true) && gManCollapse.isSuspended(), "Manual collapse sheds deband first");
        assertTrue(!gManCollapse.observe(4000L, 10, 0, 0, 24f, allFx, false, ToneSettings.QUALITY_HIGH, true) && !gManCollapse.isFallbackPending(), "Manual collapse 1/3");
        assertTrue(!gManCollapse.observe(6000L, 15, 0, 0, 24f, allFx, false, ToneSettings.QUALITY_HIGH, true) && !gManCollapse.isFallbackPending(), "Manual collapse 2/3");
        assertTrue(gManCollapse.observe(8000L, 20, 0, 0, 24f, allFx, false, ToneSettings.QUALITY_HIGH, true) && gManCollapse.consumeNativeFallback(), "Manual collapse 3/3 triggers native fallback");

        // Network starvation (hasHealthyBuffer=false) must NOT trigger GPU perf fallback
        SdrOutput.DebandGuard gNet = new SdrOutput.DebandGuard();
        gNet.observe(0L, 0, 0, 0, 24f, 0, false, ToneSettings.QUALITY_PERF, false);
        for (int k = 1; k <= 5; k++) {
            assertTrue(!gNet.observe(k * 2000L, k * 5, 0, 0, 24f, 0, false, ToneSettings.QUALITY_PERF, false) && !gNet.isFallbackPending(),
                    "Low buffer never triggers GPU fallback (" + k + ")");
        }

        SdrOutput.DebandGuard hdr = new SdrOutput.DebandGuard();
        hdr.observeHdr(0, 0, 0, 0, 24, true, false, true);
        assertTrue(hdr.observeHdr(2000, 40, 8, 0, 24, true, false, true)
                && hdr.pausedMask() == SdrOutput.DebandGuard.HDR_METER, "HDR pauses only the scene meter");
        for (int k = 1; k <= 16; k++)
            hdr.observeHdr(2000 + k * 2000, 40 + k * 48, 8, 0, 24, true, false, true);
        assertEq(hdr.pausedMask(), 0, "Smooth HDR restores adaptive mode");
        SdrOutput.DebandGuard fixed = new SdrOutput.DebandGuard();
        fixed.observeHdr(0, 0, 0, 0, 24, false, false, true);
        for (int k = 1; k <= 3; k++)
            fixed.observeHdr(k * 2000, k * 40, k * 8, 0, 24, false, false, true);
        assertTrue(fixed.consumeNativeFallback() && !fixed.consumeNativeFallback(), "HDR fallback once after sustained drops");
        SdrOutput.DebandGuard starved = new SdrOutput.DebandGuard();
        for (int k = 0; k <= 6; k++)
            starved.observeHdr(k * 2000, k * 5, k * 40, 0, 24, true, false, false);
        assertTrue(starved.pausedMask() == 0 && !starved.consumeNativeFallback(), "No HDR fallback during starvation");

        SdrOutput.DebandGuard uhd = new SdrOutput.DebandGuard();
        uhd.observeHdr(0, 0, 0, 0, 24, true, true, true);
        uhd.observeHdr(2000, 40, 8, 0, 24, true, true, true);
        assertEq(uhd.pausedMask(), SdrOutput.DebandGuard.HDR_METER, "The scene meter goes before the 4K buffer");
        assertTrue(uhd.observeHdr(4000, 80, 16, 0, 24, true, true, true)
                && uhd.pausedMask() == (SdrOutput.DebandGuard.HDR_METER | SdrOutput.DebandGuard.HDR_BUFFER)
                && !uhd.consumeNativeFallback(), "The 4K buffer goes before the native player");
        // The caller has lowered the buffer. Drops while it resizes are not counted.
        for (int k = 1; k <= 2; k++)
            assertTrue(!uhd.observeHdr(4000 + k * 1000, 80 + k * 10, 16 + k * 10, 0, 24, true, false, true), "Resize settles");
        for (int k = 0; k <= 16; k++)
            uhd.observeHdr(7000 + k * 2000, 100 + k * 48, 36, 0, 24, true, false, true);
        assertEq(uhd.pausedMask(), SdrOutput.DebandGuard.HDR_BUFFER, "Smooth 1080p restores adaptive mode, not the 4K buffer");
        assertTrue(!uhd.consumeNativeFallback(), "No native player once the smaller buffer is smooth");
        SdrOutput.DebandGuard mild = new SdrOutput.DebandGuard();
        mild.observeHdr(0, 0, 0, 0, 24, false, true, true);
        for (int k = 1; k <= 2; k++) mild.observeHdr(k * 2000, k * 46, k * 2, 0, 24, false, true, true);
        assertEq(mild.pausedMask(), SdrOutput.DebandGuard.HDR_BUFFER, "Steady mild drops also lower the 4K buffer");
        SdrOutput.DebandGuard stuck = new SdrOutput.DebandGuard();
        stuck.observeHdr(0, 0, 0, 0, 24, false, true, true);
        stuck.observeHdr(2000, 40, 8, 0, 24, false, true, true);
        for (int k = 0; k <= 3; k++) {
            assertTrue(!stuck.isFallbackPending(), "Smaller buffer gets a full trial");
            stuck.observeHdr(5000 + k * 2000, 100 + k * 40, 20 + k * 8, 0, 24, false, false, true);
        }
        assertTrue(stuck.consumeNativeFallback(), "Native player remains the last step");

        sdrPlanChecks(cinemaTone, uhdSdrHevc, uhdEv, uhdHdr10);
        tierRecoveryChecks();

        System.out.println("155+ SDR format, gamut, resolution, FP16, dither, dataspace, SDR cinema 2.0, GPU tier, Hisense 4K bypass & DebandGuard checks passed");
    }

    static SdrPlan plan(ToneSettings tone, int w, int h, float fps, int cap, int paused, float gamma, boolean meter) {
        return SdrPlan.decide(tone, true, w, h, fps, cap, paused, gamma, meter);
    }

    static void sdrPlanChecks(ToneSettings cinema, Format uhdSdr, HdrEvidence sdrEvidence, Format uhdHdr) {
        int pro = ToneSettings.QUALITY_PRO, high = ToneSettings.QUALITY_HIGH;
        // Serialized settings: every older length keeps SDR scene adaptation on, whatever the HDR field says.
        for (String old : new String[] { "fixed,75,0", "fixed,75,0,22,0,0", "fixed,75,0,22,0,0,50,50,40,60",
                "fixed,75,0,22,0,0,50,50,40,60,pro", "fixed,75,0,22,0,0,90,0,20,0,perf,60" })
            assertTrue(!ToneSettings.parse(old).sdrFixed && !ToneSettings.parse(old).adaptive, "Older tuple " + old);
        ToneSettings fixed = ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60,auto,0,fixed");
        assertTrue(fixed.sdrFixed && fixed.adaptive && fixed.sdrContrast == 50, "SDR Fixed leaves HDR adaptive");
        assertTrue(ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60,auto,0,auto,1") == ToneSettings.DEFAULT, "Unknown length rejected");

        ToneSettings off = ToneSettings.parse("auto,75,0,22,0,0"), lift = ToneSettings.parse("auto,75,0,22,0,0,0,0,0,0,auto,60");
        SdrPlan p = plan(cinema, 1920, 1080, 24f, pro, 0, 2.4f, true);
        assertTrue(p.meter && p.tier == pro && !p.bypass && "Auto \u00b7 running".equals(p.sceneLabel()), "Auto measures for contrast");
        assertTrue(!plan(fixed, 1920, 1080, 24f, pro, 0, 2.4f, true).meter, "Fixed never measures");
        p = plan(off, 1920, 1080, 24f, pro, 0, 2.4f, true);
        assertTrue(p.bypass && !p.meter, "No effect passes the picture through");
        p = plan(lift, 1920, 1080, 24f, pro, 0, 2.4f, true);
        assertTrue(!p.bypass && !p.meter, "Brightness alone needs no meter");
        p = plan(cinema, 1920, 1080, 24f, pro, SdrOutput.DebandGuard.CONTRAST, 2.4f, true);
        assertTrue(!p.meter && !p.contrast && !p.bypass, "Paused contrast takes its meter along");
        assertTrue(plan(cinema, 1920, 1080, 24f, pro, SdrOutput.DebandGuard.effects(cinema), 2.4f, true).bypass, "All effects paused is a bypass");
        assertTrue(!plan(cinema, 1920, 1080, 24f, pro, 0, 0f, true).meter, "Unknown transfer is not measured");
        assertTrue(!plan(cinema, 1920, 1080, 24f, pro, 0, 2.4f, false).meter, "A failed meter uses the fixed curve");

        assertEq(plan(cinema, 3840, 2160, 35f, pro, 0, 2.4f, true).tier, pro, "4K at 35 fps");
        assertEq(plan(cinema, 3840, 2160, 36f, pro, 0, 2.4f, true).tier, high, "4K at 36 fps");
        assertEq(plan(cinema, 3840, 2160, 23.976f, pro, 0, 2.4f, true).tier, pro, "4K film");
        assertEq(plan(cinema, 3840, 2160, 59.94f, pro, 0, 2.4f, true).tier, high, "4K60");
        assertTrue("4K above 35 fps".equals(plan(cinema, 3840, 2160, 60f, pro, 0, 2.4f, true).tierReason), "4K60 reason");
        assertTrue(!RgbToneMap.useCinemaPlus(true, pro, 3840, 2160) && RgbToneMap.useCinemaPlus(true, pro, 1920, 1080), "No structure samples at 4K");
        p = plan(cinema, 1920, 1080, 24f, high, 0, 2.4f, true);
        assertTrue(p.requestedTier == pro && p.tier == high && "lowered after dropped frames".equals(p.tierReason), "Asked for and running are separate");
        p = plan(ToneSettings.parse("auto,75,0,22,0,0,50,50,40,60,pro"), 3840, 2160, 60f, high, 0, 2.4f, true);
        assertTrue(p.tier == pro && "your choice".equals(p.tierReason), "A chosen quality wins");

        int none = Format.NO_VALUE;
        assertTrue(SdrPlan.Domain.of(none, none, 1080).gamma == 2.4f && SdrPlan.Domain.of(C.COLOR_TRANSFER_SDR, C.COLOR_SPACE_BT709, 1080).gamma == 2.4f
                && SdrPlan.Domain.of(C.COLOR_TRANSFER_SRGB, none, 1080).gamma == 2.2f && SdrPlan.Domain.of(C.COLOR_TRANSFER_GAMMA_2_2, none, 1080).gamma == 2.2f
                && SdrPlan.Domain.of(C.COLOR_TRANSFER_LINEAR, none, 1080).gamma == 0f && SdrPlan.Domain.of(C.COLOR_TRANSFER_HLG, none, 1080).gamma == 0f, "Source transfer");
        for (int space : new int[] { none, C.COLOR_SPACE_BT709, C.COLOR_SPACE_BT601, C.COLOR_SPACE_BT2020 }) for (int h : new int[] { 480, 576, 1080 }) {
            SdrPlan.Domain d = SdrPlan.Domain.of(none, space, h);
            assertTrue(Math.abs(d.r + d.g + d.b - 1) < 2e-4, "Luminance weights add up " + space + "/" + h);
        }

        // 4K SDR and 4K HDR are routed on their own.
        HdrEvidence hdrEvidence = HdrEvidence.inspect(uhdHdr);
        assertTrue(SdrOutput.allowsFormat(uhdSdr, sdrEvidence, cinema, true, false) && !SdrOutput.allowsFormat(uhdHdr, hdrEvidence, cinema, true, false),
                "Supersampled SDR leaves 4K HDR native");
        assertTrue(!SdrOutput.allowsFormat(uhdSdr, sdrEvidence, cinema, false, true) && SdrOutput.allowsFormat(uhdHdr, hdrEvidence, cinema, false, true),
                "Converted HDR leaves 4K SDR native");

        long min = Long.MIN_VALUE;
        assertTrue(SdrSceneMeter.restarts(min, 0) && SdrSceneMeter.restarts(5000000, 4000000) && SdrSceneMeter.restarts(0, 1000001)
                && !SdrSceneMeter.restarts(0, 1000000) && !SdrSceneMeter.restarts(40000, 40000), "Meter restarts on a seek only");
        assertTrue(SdrSceneMeter.step(0, 41708) == 41708 / 1e6 && SdrSceneMeter.step(0, 900000) == 0.1, "One late frame is bounded");
        for (double tau : new double[] { SdrSceneMeter.RISE, SdrSceneMeter.FALL }) for (int fps : new int[] { 24, 30, 60 })
            assertTrue(Math.abs(Math.pow(1 - SdrSceneMeter.blend(1.0 / fps, tau), fps) - Math.exp(-1 / tau)) < 1e-4, "Same speed at " + fps);
    }

    /** Auto quality comes back one step, once, after a smooth minute. */
    static void tierRecoveryChecks() {
        int pro = ToneSettings.QUALITY_PRO, high = ToneSettings.QUALITY_HIGH;
        for (boolean relapse : new boolean[] { false, true }) {
            SdrOutput.DebandGuard g = new SdrOutput.DebandGuard();
            long now = 0;
            int shown = 0, lost = 0;
            g.observe(now, 0, 0, 0, 24f, 0, true, pro, true);
            g.observe(now += 2000, shown = 40, lost = 8, 0, 24f, 0, true, pro, true);
            assertEq(g.autoTierCap(), high, "Dropped frames lower Auto by one step");
            long lowered = now;
            while (g.autoTierCap() == high && now < lowered + 120000) g.observe(now += 2000, shown += 48, lost, 0, 24f, 0, true, high, true);
            assertEq(g.autoTierCap(), pro, "A smooth minute brings the step back");
            assertTrue(now - lowered >= 60000, "Not before a minute: " + (now - lowered));
            g.observe(now += 2000, shown += 48, lost, 0, 24f, 0, true, pro, true);
            if (!relapse) {
                for (int i = 0; i < 90; i++) assertTrue(!g.observe(now += 2000, shown += 48, lost, 0, 24f, 0, true, pro, true), "Stays up while smooth");
                assertEq(g.autoTierCap(), pro, "Restored quality stays");
                continue;
            }
            g.observe(now += 2000, shown += 40, lost += 8, 0, 24f, 0, true, pro, true);
            assertEq(g.autoTierCap(), high, "Drops right after the retry undo it");
            for (int i = 0; i < 90; i++) g.observe(now += 2000, shown += 48, lost, 0, 24f, 0, true, high, true);
            assertEq(g.autoTierCap(), high, "One retry per video");
        }
    }
}
