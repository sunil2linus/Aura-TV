package com.knikt.apltv;

import android.app.ActivityManager;
import android.content.Context;
import android.os.Build;
import android.os.Handler;

import androidx.media3.common.C;
import androidx.media3.common.Format;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.decoder.CryptoConfig;
import androidx.media3.decoder.DecoderException;
import androidx.media3.decoder.DecoderInputBuffer;
import androidx.media3.decoder.SimpleDecoder;
import androidx.media3.decoder.SimpleDecoderOutputBuffer;
import androidx.media3.exoplayer.audio.AudioRendererEventListener;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.DecoderAudioRenderer;

import java.io.File;
import java.nio.ByteBuffer;

/* ARM64 Atmos headphone renderer. Local Shield builds can bundle the libraries.
   Standard builds use only the verified pack installed from Settings. Takes only tracks that
   carry Atmos objects (AtmosTracks); any other goes to the ordinary decoders. */
@UnstableApi
final class ObjectAudioRenderer extends DecoderAudioRenderer<ObjectAudioRenderer.Decoder> {
    static final class Capability {
        final boolean librariesReady;
        final boolean objectCapable;
        final boolean combinedSdrAndObjectCapable;
        final String reason;

        Capability(boolean librariesReady, boolean objectCapable, boolean combinedSdrAndObjectCapable, String reason) {
            this.librariesReady = librariesReady;
            this.objectCapable = objectCapable;
            this.combinedSdrAndObjectCapable = combinedSdrAndObjectCapable;
            this.reason = reason;
        }
    }

    private static volatile Boolean availableCache = null;
    private static volatile File importedDirectory;
    private static volatile String packState = "unavailable";
    private static volatile Capability capabilityCache = null;

    // Route-aware default A/V sync offset for object audio. Kept at 0 us by default across all
    // routes until measured acoustically per headphone transport (USB wireless docks and Bluetooth
    // A2DP each have their own transmission latency). Users can adjust live via Playback -> AV Sync.
    static long defaultSyncOffsetUs(boolean isShield, String routeKind) {
        return 0L;
    }

    // Both manual and automatic playback must fit the device budget.
    static Capability evaluateHardware(
            boolean librariesReady, int sdkInt, boolean hasArm64,
            int cpuCores, boolean lowRam, long totalMemMiB, boolean isShield) {
        if (!librariesReady) return new Capability(false, false, false, "libraries_unavailable");
        if (sdkInt < 29) return new Capability(true, false, false, "api_below_29");
        if (!hasArm64) return new Capability(true, false, false, "not_arm64");
        if (lowRam) return new Capability(true, false, false, "low_ram_device");
        if (cpuCores < 4) return new Capability(true, false, false, "fewer_than_4_cores");
        if (totalMemMiB > 0 && totalMemMiB < 2400) return new Capability(true, false, false, "ram_below_2400mib");
        // Simultaneous GPU HDR->SDR tone mapping + CPU object rendering requires Shield-class GPU/CPU
        // headroom (4+ cores on Tegra X1+) or 6+ cores / >= 3.5 GiB RAM on generic Android devices.
        boolean combined = isShield || cpuCores >= 6 || totalMemMiB >= 3500;
        return new Capability(true, true, combined, combined ? "capable_all" : "capable_audio_only");
    }

    static synchronized Capability probeCapability(Context ctx) {
        Capability cached = capabilityCache;
        if (cached != null) return cached;
        return capabilityCache = hardware(ctx, isAvailable(ctx));
    }

    private static Capability hardware(Context ctx, boolean libs) { return hardware(ctx, libs, false); }
    private static Capability hardware(Context ctx, boolean libs, boolean channelsOnly) {
        boolean hasArm64 = false;
        try {
            if (android.os.Process.is64Bit() && Build.SUPPORTED_64_BIT_ABIS != null) {
                for (String abi : Build.SUPPORTED_64_BIT_ABIS) {
                    if ("arm64-v8a".equals(abi)) { hasArm64 = true; break; }
                }
            }
        } catch (Throwable ignored) {}
        int cores = Math.max(1, Runtime.getRuntime().availableProcessors());
        boolean lowRam = false;
        long totalMiB = 0;
        try {
            ActivityManager am = ctx != null ? (ActivityManager) ctx.getSystemService(Context.ACTIVITY_SERVICE) : null;
            if (am != null) {
                lowRam = am.isLowRamDevice();
                ActivityManager.MemoryInfo mi = new ActivityManager.MemoryInfo();
                am.getMemoryInfo(mi);
                totalMiB = mi.totalMem >> 20;
            }
        } catch (Throwable ignored) {}
        boolean shield = "NVIDIA".equalsIgnoreCase(Build.MANUFACTURER)
            && Build.MODEL != null && Build.MODEL.toUpperCase(java.util.Locale.ROOT).contains("SHIELD");
        if (channelsOnly) return evaluateHardware(true, 29, true, cores, lowRam, Math.max(totalMiB, 2400), shield);
        return evaluateHardware(libs, Build.VERSION.SDK_INT, hasArm64, cores, lowRam, totalMiB, shield);
    }

    /** For Aura Surround, which needs none of the libraries and little memory: four cores, and room beside SDR processing. */
    private static volatile Capability surroundCache;
    static Capability surroundCapability(Context ctx) {
        Capability cached = surroundCache;
        if (cached != null) return cached;
        Capability cpu = hardware(ctx, true, true);
        return surroundCache = cpu;
    }

    static String packStatus(Context ctx) {
        return isAvailable(ctx) ? "ready" : packState;
    }

    /** Why this device cannot use the pack, or "" when it can. */
    static String packLimit(Context ctx) {
        Capability cap = hardware(ctx, true);
        return cap.objectCapable ? "" : cap.reason;
    }

    // Hash and load away from the UI. Playback keeps its ordinary route until ready.
    static void preparePack(Context ctx) {
        if (isAvailable(ctx)) {
            // A locally bundled Shield renderer still needs the optional room check.
            if (StudioRoom.status().isEmpty())
                new Thread(() -> StudioRoom.prepare(ctx), "aura-studio-check").start();
            return;
        }
        synchronized (ObjectAudioRenderer.class) {
            if (!"unavailable".equals(packState)) return;
            if (!hardware(ctx, true).objectCapable) { packState = "incapable"; return; }
            packState = "checking";
        }
        new Thread(() -> loadPack(ctx, false), "aura-object-pack").start();
    }

    /** Settings: downloads Aura TV's own pack, or tries again. */
    static synchronized boolean installPack(Context ctx) {
        if (isAvailable(ctx) || "installing".equals(packState) || "checking".equals(packState)
                || "incapable".equals(packState) || "unavailable".equals(packState)) return false;
        packState = "installing";
        new Thread(() -> loadPack(ctx, true), "aura-object-pack").start();
        return true;
    }

    private static void loadPack(Context ctx, boolean download) {
        if (!download) StudioRoom.prepare(ctx);
        String result = "ready";
        try {
            File root = ctx.getNoBackupFilesDir().getCanonicalFile();
            File dir = ObjectAudioPack.location(root);
            if (download) dir = ObjectAudioPack.download(root);
            else if (!dir.exists()) { packState = "available"; return; }
            if (!ObjectAudioPack.load(root, dir, download)) result = "unsupported";
            else synchronized (ObjectAudioRenderer.class) {
                importedDirectory = dir;
                capabilityCache = null;
                availableCache = true;
            }
        } catch (ObjectAudioPack.InvalidPack e) {
            result = "verification failed";
        } catch (Exception e) {
            result = download ? "download failed" : "verification failed";
            VodTrace.log("AUDIO", "object_pack " + e.getClass().getSimpleName());
        } catch (LinkageError e) {
            result = "unsupported";
        }
        VodTrace.log("AUDIO", "object_pack " + result);
        packState = result;
    }

    private static native long nativeOpen(String configPath, String bridgePath, boolean truehd, int bassDb);
    private static native void nativeSetBass(long ptr, int bassDb);
    private static native void nativeClose(long ptr);
    private static native int nativeProcess(
        long ptr, ByteBuffer src, int offset, int size, long ptsUs,
        ByteBuffer dst, boolean reset, long[] info);

    static boolean isAvailable(Context ctx) {
        Boolean cached = availableCache;
        if (cached != null) return cached;
        synchronized (ObjectAudioRenderer.class) {
            if (availableCache != null) return availableCache;
            boolean ok = false;
            try {
                if (ctx != null && Build.VERSION.SDK_INT >= 29) {
                    String libDir = ctx.getApplicationInfo().nativeLibraryDir;
                    if (libDir != null && !libDir.isEmpty()) {
                        File jni = new File(libDir, "libauraobjects.so");
                        File eng = new File(libDir, "liborender.so");
                        File br = new File(libDir, "libharletty_dolby_bridge.so");
                        if (jni.isFile() && eng.isFile() && br.isFile()) {
                            System.loadLibrary("auraobjects");
                            ok = true;
                        }
                    }
                }
            } catch (Throwable t) {
                VodTrace.log("AUDIO", "object_audio_unavailable " + t.getClass().getSimpleName());
                ok = false;
            }
            availableCache = ok;
            return ok;
        }
    }

    // Off: the player gives Atmos tracks to the ordinary decoder behind this one (Player.setAuraAtmos)
    private volatile boolean enabled;
    private final Context appCtx;
    private final String bridgePath;
    private volatile AndroidSoundstage.StageProfile stage;
    private volatile int bassDb;
    private volatile int oscPort = 0;
    private volatile String roomPath = "";          // as this decoder was opened: its speakers depend on it
    private volatile boolean active = false;
    // Why a decoder gave up (ObjectStream.failure), for the player's one change to the ordinary decoder
    private volatile String failure = "";
    private static final java.util.concurrent.atomic.AtomicInteger GENERATION = new java.util.concurrent.atomic.AtomicInteger();
    private volatile String activeCodec = "";
    private volatile Decoder currentDecoder = null;

    ObjectAudioRenderer(
            Context ctx, Handler eventHandler, AudioRendererEventListener listener,
            AudioSink sink, AndroidSoundstage.StageProfile initialStage, int initialBassDb, boolean enabled) {
        super(eventHandler, listener, sink);
        this.enabled = enabled;
        this.appCtx = ctx.getApplicationContext() != null ? ctx.getApplicationContext() : ctx;
        File directory = importedDirectory;
        if (directory == null) directory = new File(this.appCtx.getApplicationInfo().nativeLibraryDir);
        this.bridgePath = new File(directory, ObjectAudioPack.BRIDGE).getAbsolutePath();
        this.stage = initialStage != null ? initialStage : AndroidSoundstage.DEFAULT;
        this.bassDb = Math.max(0, Math.min(6, initialBassDb));
    }

    @Override public String getName() { return "AuraObjectAudio"; }

    boolean isActive() { return active; }
    void setEnabled(boolean on) { enabled = on; }
    String roomPath() { return active ? roomPath : ""; }
    boolean studioActive() { return stage.measuredRoom && !roomPath().isEmpty(); }
    // Each decoder holds one track of one playback: its evidence ends with it
    private ObjectStream.Evidence evidence() {
        Decoder d = currentDecoder;
        return active && d != null ? d.evidence : null;
    }
    /** Objects in the latest packet, -1 before the first one. Zero also happens in the middle of an Atmos film. */
    int getObjectCount() { ObjectStream.Evidence e = evidence(); return e == null ? -1 : e.count(); }
    boolean objectsConfirmed() { ObjectStream.Evidence e = evidence(); return e != null && e.confirmed(); }
    int generation() { Decoder d = currentDecoder; return active && d != null ? d.generation : 0; }
    String failure() { return failure; }
    String streamLog() {
        Decoder d = currentDecoder;
        return d == null ? "" : " damaged=" + d.stream.skippedPackets + " clipped=" + d.stream.clippedPackets;
    }
    String getActiveCodec() { return active ? activeCodec : ""; }

    void updateStage(AndroidSoundstage.StageProfile next) {
        if (next == null) return;
        this.stage = next;
        int port = oscPort;
        if (active && port > 0) {
            AndroidSoundstage.sendLiveOscAsync(port, next, roomPath);
        }
    }

    void updateBass(int db) {
        int clamped = Math.max(0, Math.min(6, db));
        this.bassDb = clamped;
        Decoder d = currentDecoder;
        if (d != null) d.setBass(clamped);
    }

    static boolean eligibleTrack(Format f) {
        return AtmosTracks.hasObjects(f) && f.drmInitData == null
            && (f.sampleRate == Format.NO_VALUE || f.sampleRate == 48000);
    }

    @Override protected int supportsFormatInternal(Format f) {
        if (!isAvailable(appCtx) || f == null) return C.FORMAT_UNSUPPORTED_TYPE;
        if (!enabled || !AtmosTracks.hasObjects(f)) return C.FORMAT_UNSUPPORTED_TYPE;
        if (!eligibleTrack(f)) {
            return C.FORMAT_UNSUPPORTED_SUBTYPE;
        }
        return C.FORMAT_HANDLED;
    }

    @Override protected Format getOutputFormat(Decoder decoder) {
        return new Format.Builder()
            .setSampleMimeType(MimeTypes.AUDIO_RAW)
            .setSampleRate(48000)
            .setChannelCount(2)
            .setPcmEncoding(C.ENCODING_PCM_16BIT)
            .build();
    }

    @Override protected Decoder createDecoder(Format f, CryptoConfig crypto) throws DecoderException {
        boolean thd = MimeTypes.AUDIO_TRUEHD.equals(f.sampleMimeType);
        int port = AndroidSoundstage.allocateLoopbackPort();
        File cfg;
        failure = "open_failed";
        roomPath = StudioRoom.path();
        try {
            cfg = AndroidSoundstage.writeStageConfig(appCtx.getFilesDir(), stage, port, roomPath);
        } catch (Exception e) {
            throw new DecoderException("Failed to write object audio config", e);
        }
        long ptr = nativeOpen(cfg.getAbsolutePath(), bridgePath, thd, bassDb);
        if (ptr == 0) {
            throw new DecoderException("Object renderer open failed for " + f.sampleMimeType);
        }
        oscPort = port;
        activeCodec = thd ? "truehd" : "eac3";
        failure = "";
        Decoder dec = new Decoder(ptr, this, thd);
        currentDecoder = dec;
        active = true;
        VodTrace.log("AUDIO", "object_renderer_open codec=" + activeCodec
            + " ch=" + f.channelCount + " hz=" + f.sampleRate + " oscPort=" + port
            + " bass=" + bassDb + " stage=" + AndroidSoundstage.formatSpec(stage) + " room=" + !roomPath.isEmpty());
        return dec;
    }

    private void onDecoderClosed(Decoder dec) {
        if (currentDecoder == dec) {
            currentDecoder = null;
            active = false;
            oscPort = 0;
        }
    }

    static final class Decoder extends SimpleDecoder<DecoderInputBuffer, SimpleDecoderOutputBuffer, DecoderException> {
        private final Object nativeLock = new Object();
        private volatile long ptr;
        private final ObjectAudioRenderer owner;
        private final ObjectStream stream;
        final ObjectStream.Evidence evidence = new ObjectStream.Evidence();
        final int generation = GENERATION.incrementAndGet();
        private int loggedDamage;

        Decoder(long ptr, ObjectAudioRenderer owner, boolean thd) {
            super(new DecoderInputBuffer[10], new SimpleDecoderOutputBuffer[10]);
            this.ptr = ptr;
            this.owner = owner;
            this.stream = new ObjectStream(thd);
            setInitialInputBufferSize(65536);
        }

        void setBass(int db) {
            synchronized (nativeLock) {
                if (ptr != 0) nativeSetBass(ptr, db);
            }
        }

        @Override public String getName() { return "AuraObjectDecoder"; }

        @Override protected DecoderInputBuffer createInputBuffer() {
            return new DecoderInputBuffer(DecoderInputBuffer.BUFFER_REPLACEMENT_MODE_DIRECT);
        }

        @Override protected SimpleDecoderOutputBuffer createOutputBuffer() {
            return new SimpleDecoderOutputBuffer(this::releaseOutputBuffer);
        }

        @Override protected DecoderException createUnexpectedDecodeException(Throwable t) {
            return new DecoderException(t);
        }

        @Override protected DecoderException decode(
                DecoderInputBuffer in, SimpleDecoderOutputBuffer out, boolean reset) {
            long p = ptr;
            if (p == 0) return new DecoderException("Object decoder closed");
            if (reset) evidence.seek();
            if (in.data == null || in.data.remaining() <= 0) {
                if (reset) stream.reset();
                out.shouldBeSkipped = true;
                return null;
            }
            ByteBuffer pcm = out.init(in.timeUs, 131072);
            int frames = stream.render(in.data, in.timeUs, pcm, reset, (offset, size, pts, restart, info) ->
                nativeProcess(p, in.data, offset, size, pts, pcm, restart, info));
            // One line for 1, 2, 4, 8... damaged packets: a bad file does not fill the log
            if (stream.skippedPackets > loggedDamage) {
                loggedDamage = Math.max(1, loggedDamage * 2);
                VodTrace.log("AUDIO", "object_damaged codec=" + owner.activeCodec + " packets=" + stream.skippedPackets);
            }
            if (frames < 0) {
                owner.failure = stream.failure();
                VodTrace.log("AUDIO", "object_decode_error codec=" + owner.activeCodec + " reason=" + stream.failure()
                    + " inARow=" + stream.damagedInARow());
                return new DecoderException("Object decoder: " + stream.failure());
            }
            pcm.limit(frames * 4);
            if (frames == 0) {
                out.shouldBeSkipped = true;
            } else {
                out.timeUs = stream.timeUs;
                evidence.frame(stream.objects);
            }
            return null;
        }

        @Override public void release() {
            // SimpleDecoder.release() joins its worker thread before returning, so decode() cannot
            // be in flight once super.release() completes. Holding nativeLock serializes with setBass().
            super.release();
            synchronized (nativeLock) {
                long p = ptr;
                ptr = 0;
                if (p != 0) nativeClose(p);
            }
            owner.onDecoderClosed(this);
        }
    }
}
