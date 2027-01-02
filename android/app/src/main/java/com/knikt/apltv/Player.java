package com.knikt.apltv;

import android.app.Activity;
import android.graphics.Color;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.view.View;
import android.webkit.WebView;
import android.widget.FrameLayout;

import androidx.media3.common.AudioAttributes;
import androidx.media3.common.C;
import androidx.media3.common.Format;
import androidx.media3.common.MediaItem;
import androidx.media3.common.MimeTypes;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Tracks;
import androidx.media3.common.TrackSelectionOverride;
import androidx.media3.common.text.Cue;
import androidx.media3.common.text.CueGroup;
import androidx.media3.common.util.UnstableApi;
import androidx.media3.datasource.DefaultHttpDataSource;
import androidx.media3.exoplayer.DecoderCounters;
import androidx.media3.exoplayer.DefaultLoadControl;
import androidx.media3.exoplayer.DefaultRenderersFactory;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector;
import androidx.media3.exoplayer.upstream.DefaultBandwidthMeter;
import androidx.media3.extractor.DefaultExtractorsFactory;
import androidx.media3.extractor.ts.DefaultTsPayloadReaderFactory;
import androidx.media3.ui.AspectRatioFrameLayout;
import androidx.media3.ui.PlayerView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;

/* The video, under the page: ExoPlayer (HLS, DASH, MPEG-TS, MP4, MKV…), driven by the page with the
   same calls as Samsung's AVPlay (js/android.js turns them into these). Events go back to the page as
   __aplEvent(name, …): prepared, buffering, time, ended, error, subtitle, seeked. */
@UnstableApi
final class Player {
    private final Activity act;
    private final FrameLayout root;
    private final Handler ui = new Handler(Looper.getMainLooper());
    private PlayerView view;
    private ExoPlayer exo;
    private static final class VideoSelector extends DefaultTrackSelector {
        VideoSelector(android.content.Context ctx) { super(ctx); }
        void recheck() { invalidate(); }
    }
    private volatile VideoSelector selector;
    private volatile String bypassReason = "";
    private WebView web;
    private String url = null;
    private boolean prepared = false, wantPlay = false, suspended = false;
    private volatile double durationMs = 0, positionMs = 0;
    private volatile String tracksJson = "[]", currentJson = "[]", statsJson = "{}", videoJson = "{}";
    private volatile long statsWanted = 0;
    private volatile int videoOverride = -1;
    private DefaultBandwidthMeter meter;
    private final List<int[]> audio = new ArrayList<>(), text = new ArrayList<>(), video = new ArrayList<>();
    private double[] lastRect = {0, 0, 1920, 1080};
    private Object audioListener = null;
    private boolean lastIsHeadphones = false;
    private String lastRouteKind = "";
    private int objUnderrunBase = -1;
    private long objUnderrunWindowStart = 0L;
    private volatile java.lang.ref.WeakReference<android.media.AudioTrack> audioTrack =
            new java.lang.ref.WeakReference<>(null);

    private static String routeType(android.media.AudioDeviceInfo device) {
        if (device == null) return "unrouted";
        switch (device.getType()) {
            case android.media.AudioDeviceInfo.TYPE_HDMI: return "HDMI";
            case android.media.AudioDeviceInfo.TYPE_HDMI_ARC: return "HDMI_ARC";
            case android.media.AudioDeviceInfo.TYPE_HDMI_EARC: return "HDMI_eARC";
            case android.media.AudioDeviceInfo.TYPE_USB_DEVICE:
            case android.media.AudioDeviceInfo.TYPE_USB_ACCESSORY:
            case android.media.AudioDeviceInfo.TYPE_USB_HEADSET: return "USB";
            case android.media.AudioDeviceInfo.TYPE_BLUETOOTH_A2DP:
            case android.media.AudioDeviceInfo.TYPE_BLE_HEADSET:
            case android.media.AudioDeviceInfo.TYPE_BLE_SPEAKER: return "Bluetooth";
            case android.media.AudioDeviceInfo.TYPE_WIRED_HEADPHONES:
            case android.media.AudioDeviceInfo.TYPE_WIRED_HEADSET: return "Wired";
            case android.media.AudioDeviceInfo.TYPE_LINE_DIGITAL: return "Digital";
            case android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER: return "speaker";
            default: return "type_" + device.getType();
        }
    }

    // Query the live sink, since the diagnostic export's standalone route probe can differ.
    private static String encodingName(int encoding) {
        switch (encoding) {
            case android.media.AudioFormat.ENCODING_AC3: return "Dolby Digital";
            case android.media.AudioFormat.ENCODING_E_AC3: return "Dolby Digital Plus";
            case android.media.AudioFormat.ENCODING_E_AC3_JOC: return "Dolby Digital Plus JOC";
            case android.media.AudioFormat.ENCODING_DOLBY_TRUEHD: return "TrueHD";
            case android.media.AudioFormat.ENCODING_DTS: return "DTS";
            case android.media.AudioFormat.ENCODING_DTS_HD: return "DTS-HD";
            case android.media.AudioFormat.ENCODING_IEC61937: return "IEC 61937";
            case android.media.AudioFormat.ENCODING_PCM_16BIT: return "PCM 16-bit";
            case android.media.AudioFormat.ENCODING_PCM_FLOAT: return "PCM float";
            case android.media.AudioFormat.ENCODING_PCM_24BIT_PACKED: return "PCM 24-bit";
            case android.media.AudioFormat.ENCODING_PCM_32BIT: return "PCM 32-bit";
            default: return "Encoding " + encoding;
        }
    }

    private void audioStats(JSONObject o, Format source) {
        try {
            ObjectAudioRenderer obj = activeObjectRenderer;
            boolean objActive = obj != null && obj.isActive();
            int objCount = objActive ? obj.getObjectCount() : -1;    // -1: nothing measured yet
            boolean atmos = AtmosTracks.hasObjects(source) ||
                (source.label != null && source.label.toLowerCase(java.util.Locale.ROOT).contains("atmos")) ||
                (objActive && objCount > 0);
            if (atmos) o.put("audioAtmos", true);
            // A track title or a plain Dolby codec alone cannot enable the switch.
            o.put("atmosEligible", ObjectAudioRenderer.eligibleTrack(source));
            if (objActive) {
                if (objCount >= 0) o.put("audioObjects", objCount);
                o.put("objectsConfirmed", obj.objectsConfirmed());
                o.put("objectStatus", objCount > 0 ? ("Binaural · " + objCount + " objects")
                    : objCount < 0 ? "Binaural · Starting"
                    : obj.objectsConfirmed() ? "Binaural · No objects at this moment" : "Binaural · Channel bed");
                o.put("objectStage", AndroidSoundstage.displayLabel(audioStage, obj.roomPath()));
                if ("ready".equals(StudioRoom.status())) {
                    o.put("studioRoom", obj.studioActive() ? "Selected for this decoder" :
                            obj.roomPath().isEmpty() ? "Installed for next playback" : "Loaded, using Virtual Room");
                }
                o.put("audioBass", headphoneBass > 0 ? ("+" + headphoneBass + " dB at 90 Hz") : "Reference");
                o.put("audioProcessing", comparingObjects ? "Headphone comparison" : ("objects".equals(audioMode) ? "Manual · Atmos objects" : "Automatic · Atmos objects"));
            } else {
                ObjectAudioRenderer.Capability cap = ObjectAudioRenderer.probeCapability(act);
                boolean limited = sdrRequested && cap.objectCapable && !cap.combinedSdrAndObjectCapable;
                if (limited && atmos && ("objects".equals(audioMode) || ("auto".equals(audioMode) && AudioRouter.getCached(act).isHeadphones)))
                    o.put("objectStatus", "Standard decoding while SDR processing is enabled");
                else if (!objectFailure.isEmpty()) o.put("objectStatus", "Standard decoding · " + objectFailureText(objectFailure));
                o.put("audioProcessing", ("stereo".equals(audioMode) ? "Manual · Stereo" :
                    "pcm".equals(audioMode) ? "Manual · PCM" :
                    "objects".equals(audioMode) ? "Manual · Atmos objects" : "Automatic") + (obj != null && !auraAtmos ? " · Aura Atmos off" : "") + (forcePcmDecode ? " · PCM retry" : ""));
            }
            JSONObject around = surroundJson();
            o.put("surround", around);
            boolean surrounds = around.getBoolean("running");
            if (surrounds) {
                o.put("audioProcessing", "Automatic · Aura Surround" + (atmos ? " · Atmos bed" : ""));
                o.put("audioBass", surroundSettings.bassDb > 0 ? "+" + surroundSettings.bassDb + " dB at 90 Hz" : "Reference");
            }
            android.media.AudioTrack track = audioTrack.get();
            if (track == null || track.getState() != android.media.AudioTrack.STATE_INITIALIZED) return;
            android.media.AudioDeviceInfo route = track.getRoutedDevice();
            if (route != null) o.put("audioEndpoint", routeType(route) + " · " + route.getProductName());
            String format = encodingName(track.getAudioFormat());
            boolean pcm = format.startsWith("PCM");
            o.put("audioOutput", format + (pcm ? " · " + track.getChannelCount() + " ch" : "") +
                " · " + track.getSampleRate() + " Hz");
            if (objActive) {
                o.put("audioDelivery", "Object render → headphone PCM");
                o.put("audioMetadata", obj.objectsConfirmed() ? "Rendered in Aura" : (atmos ? "Bed binauralized in Aura" : ""));
            } else if (pcm) {
                o.put("audioDelivery", surrounds ? "Aura Surround → headphone PCM" : source.channelCount > track.getChannelCount() ? "PCM downmix" : "PCM");
                if (atmos) o.put("audioMetadata", surrounds ? "Channel bed only, without the Atmos objects" : "PCM · Object delivery unverified");
            } else if (vadPassthrough) {
                o.put("audioDelivery", "Encoded to Android · Receiver unverified");
                if (atmos) o.put("audioMetadata", "Downstream decoding unverified");
            }
        } catch (RuntimeException | org.json.JSONException ignored) { /* Route may be changing. */ }
    }

    private long lastCpuSampleWallMs = 0L;
    private long lastCpuSampleProcMs = 0L;
    private long nextAudioPerfTrace = Long.MAX_VALUE;

    private String sampleProcCpuPct() {
        long nowWall = android.os.SystemClock.elapsedRealtime();
        long nowCpu = android.os.Process.getElapsedCpuTime();
        String pct = "na";
        if (lastCpuSampleWallMs > 0L && nowWall > lastCpuSampleWallMs) {
            double p = ((nowCpu - lastCpuSampleProcMs) * 100.0) / (double) (nowWall - lastCpuSampleWallMs);
            pct = String.format(java.util.Locale.US, "%.1f%%", Math.max(0.0, p));
        }
        lastCpuSampleWallMs = nowWall;
        lastCpuSampleProcMs = nowCpu;
        return pct;
    }

    private void traceAudio(String when) {
        try {
            android.media.AudioTrack track = audioTrack.get();
            android.media.AudioManager manager = act.getSystemService(android.media.AudioManager.class);
            int music = android.media.AudioManager.STREAM_MUSIC;
            ObjectAudioRenderer obj = activeObjectRenderer;
            boolean objActive = obj != null && obj.isActive();
            int xruns = -1;
            if (android.os.Build.VERSION.SDK_INT >= 24 && track != null
                    && track.getState() == android.media.AudioTrack.STATE_INITIALIZED) {
                xruns = track.getUnderrunCount();
            }
            DecoderCounters dc = exo != null ? exo.getVideoDecoderCounters() : null;
            if (dc != null) dc.ensureUpdated();
            int vRendered = dc != null ? dc.renderedOutputBufferCount : 0;
            int vDrops = dc != null ? dc.droppedBufferCount : 0;
            AudioRouter.Profile prof = AudioRouter.getCached(act);
            long objSyncUs = objActive ? ObjectAudioRenderer.defaultSyncOffsetUs(isShieldDevice(), prof.routeKind) : 0L;
            VodTrace.log("AUDIO", when + (track == null ? " no_track" :
                    " route=" + routeType(track.getRoutedDevice()) + "(" + prof.routeKind + ") playState=" + track.getPlayState()
                    + " head=" + Integer.toUnsignedLong(track.getPlaybackHeadPosition())
                    + " ch=" + track.getChannelCount() + " hz=" + track.getSampleRate()
                    + " encoding=" + track.getAudioFormat()
                    + " xruns=" + xruns)
                    + " objActive=" + objActive + " objs=" + (objActive ? obj.getObjectCount() : 0)
                    + (objActive ? obj.streamLog() : "") + (objectFailure.isEmpty() ? "" : " objFallback=" + objectFailure)
                    + " surround=" + (surround != null && surround.isRunning() ? "on" : surroundNow.reason)
                    + " bass=" + headphoneBass + " syncMs=" + ((audioOffsetUs + objSyncUs) / 1000L)
                    + " sdr=" + isSdrActive()
                    + " vFrames=" + vRendered + " vDrops=" + vDrops
                    + " procCpu=" + sampleProcCpuPct()
                    + " playerVolume=" + (exo == null ? -1 : exo.getVolume())
                    + " musicMute=" + manager.isStreamMute(music) + " musicVolume="
                    + manager.getStreamVolume(music) + "/" + manager.getStreamMaxVolume(music));
        } catch (RuntimeException e) {
            VodTrace.log("AUDIO", when + " route unavailable " + e.getClass().getSimpleName());
        }
    }
    private volatile String afrMode = "off";
    private boolean afrApplied = false;
    private volatile long initialStartMs = 0L;
    private volatile long openMonoMs = 0L;
    private volatile long readyMonoMs = 0L;
    private volatile boolean loggedPostReadyStats = false;
    private volatile String lastLoggedDecoderKey = "";
    private volatile boolean forcePcmDecode = false;
    private volatile String requestedAudioMode = "auto";
    private volatile String audioMode = "auto";
    private volatile boolean requestedIsLive = false;
    private volatile boolean isLiveStream = false;
    private volatile AndroidSoundstage.StageProfile audioStage = AndroidSoundstage.DEFAULT;
    private volatile int headphoneBass = 0;
    private volatile ObjectAudioRenderer activeObjectRenderer = null;
    private boolean engineUsedObjects = false;
    // Why this playback went on without the object renderer, "" while it did not. Kept until the next open():
    // no other event, a route change included, starts the renderer again by itself.
    private volatile String objectFailure = "";
    private static String objectFailureText(String reason) {
        return "underruns".equals(reason) ? "this device could not keep up"
            : "damaged_audio".equals(reason) ? "damaged Atmos sound" : "the Atmos renderer stopped";
    }

    /* "Aura Atmos" On / Off. While a file plays, both decoders are in the player: the track only changes hands, at the
       same moment, and the picture goes on. False: this player has no object renderer, the page opens the file again. */
    private volatile boolean auraAtmos = true;
    private volatile boolean requestedComparison, comparingObjects;
    private boolean engineProbesAtmos;
    void setAuraAtmosPref(String value) {
        requestedComparison = "compare".equals(value);
        auraAtmos = !"off".equals(value);
    }
    boolean setAuraAtmos(boolean on) {
        auraAtmos = on;
        if (activeObjectRenderer == null) return false;
        ui.post(() -> {
            ObjectAudioRenderer obj = activeObjectRenderer;
            VideoSelector s = selector;
            if (obj == null || s == null || exo == null) return;
            objUnderrunBase = -1;
            obj.setEnabled(auraAtmos);
            surroundBed = false;
            refreshSurround();
            VodTrace.log("AUDIO", "aura_atmos=" + (auraAtmos ? "on" : "off") + " atMs=" + exo.getCurrentPosition());
            s.recheck();
        });
        return true;
    }
    void setAudioMode(String mode) {
        if ("objects".equals(mode) && ObjectAudioRenderer.isAvailable(act)) requestedAudioMode = "objects";
        else requestedAudioMode = "pcm".equals(mode) || "stereo".equals(mode) ? mode : "auto";
    }
    void setIsLive(boolean live) { requestedIsLive = live; }
    void setAudioStage(String spec) {
        AndroidSoundstage.StageProfile next = AndroidSoundstage.parse(spec);
        audioStage = next;
        ObjectAudioRenderer obj = activeObjectRenderer;
        if (obj != null) obj.updateStage(next);
    }
    boolean adjustAudioStage(String spec) {
        setAudioStage(spec);
        return true;
    }
    void setHeadphoneBass(int db) {
        int clamped = Math.max(0, Math.min(6, db));
        headphoneBass = clamped;
        ObjectAudioRenderer obj = activeObjectRenderer;
        if (obj != null) obj.updateBass(clamped);
    }
    static boolean allowObjects(ObjectAudioRenderer.Capability cap, String mode, boolean comparison,
                                boolean headphones, boolean live, boolean sdr, boolean pcmRetry) {
        if (pcmRetry || !cap.objectCapable || (sdr && !cap.combinedSdrAndObjectCapable)) return false;
        // Only the explicit Settings override can force a non-headphone output.
        return "objects".equals(mode) || (!live && headphones && (comparison || "auto".equals(mode)));
    }

    private boolean useObjectAudio() {
        return allowObjects(ObjectAudioRenderer.probeCapability(act), audioMode, comparingObjects,
                AudioRouter.getCached(act).isHeadphones, isLiveStream, sdrRequested, forcePcmDecode || !objectFailure.isEmpty());
    }

    static boolean monitorObjectAudio(boolean active, boolean pcmRetry, boolean ready) {
        return active && !pcmRetry && ready;
    }

    private boolean pcmOnly() {
        return forcePcmDecode || !"auto".equals(audioMode) || AudioRouter.getCached(act).isHeadphones || useObjectAudio();
    }
    // Only treat genuine audio/object-renderer errors as object-audio fallback triggers;
    // never intercept video decoder errors (e.g. Dolby Vision Profile 7 init failure).
    static boolean isObjectAudioFallbackError(
            boolean engineUsedObjects, boolean forcePcmDecode, String codeName,
            boolean isRendererError, String rendererName, String rendererMime) {
        if (!engineUsedObjects || forcePcmDecode || !isRendererError) return false;
        if ("AuraObjectAudio".equals(rendererName)) return true;
        return rendererMime != null && rendererMime.startsWith("audio/")
            && codeName != null && (codeName.contains("DECOD") || codeName.contains("AUDIO_TRACK"));
    }
    String audioStatusJson() {
        try {
            ObjectAudioRenderer.Capability cap = ObjectAudioRenderer.probeCapability(act);
            AudioRouter.Profile prof = AudioRouter.getCached(act);
            ObjectAudioRenderer obj = activeObjectRenderer;
            boolean objActive = obj != null && obj.isActive();
            long autoSyncUs = objActive ? ObjectAudioRenderer.defaultSyncOffsetUs(isShieldDevice(), prof.routeKind) : 0L;
            JSONObject o = new JSONObject();
            o.put("mode", requestedAudioMode);
            o.put("endpointName", prof.deviceName);
            o.put("routeKind", prof.routeKind);
            o.put("isHeadphones", prof.isHeadphones);
            o.put("objectPack", ObjectAudioRenderer.packStatus(act));
            o.put("objectPackLimit", ObjectAudioRenderer.packLimit(act));
            o.put("autoCapable", cap.objectCapable);
            o.put("combinedCapable", cap.combinedSdrAndObjectCapable);
            o.put("capabilityReason", cap.reason);
            o.put("brirPack", StudioRoom.status());
            o.put("brirLoaded", obj != null && !obj.roomPath().isEmpty());
            o.put("brirActive", obj != null && obj.studioActive());
            // The renderer that stopped may be asked for again by hand (the page opens the file again)
            o.put("atmosAllowed", cap.objectCapable
                    && (!sdrRequested || cap.combinedSdrAndObjectCapable));
            o.put("atmosCompare", comparingObjects);
            o.put("activeMode", objActive ? "objects" : audioMode);
            o.put("objectActive", objActive);
            o.put("atmosSwitch", obj != null);
            o.put("atmosOn", auraAtmos);
            // Four separate facts: what the file's track says, a decoder that runs, objects seen in it, and how many now
            o.put("trackEvidence", trackHasObjects);
            o.put("rendererReady", objActive);
            o.put("objectsConfirmed", objActive && obj.objectsConfirmed());
            int objectsNow = objActive ? obj.getObjectCount() : 0;
            o.put("audioObjects", objectsNow < 0 ? JSONObject.NULL : objectsNow);
            o.put("objectGeneration", objActive ? obj.generation() : 0);
            o.put("objectFallback", objectFailure);
            o.put("bassRequested", headphoneBass);
            o.put("bassApplied", objActive ? headphoneBass : 0);
            o.put("syncOffsetMs", (audioOffsetUs + autoSyncUs) / 1000L);
            o.put("audioStage", AndroidSoundstage.formatSpec(audioStage));
            o.put("audioStageLabel", AndroidSoundstage.displayLabel(audioStage, obj == null ? "" : obj.roomPath()));
            o.put("surround", surroundJson());
            return o.toString();
        } catch (Throwable ignored) {
            return "{\"objectPack\":\"unavailable\"}";
        }
    }
    private volatile boolean trackHasObjects;

    /* Aura Surround (AuraSurround.java) for ordinary 5.1 and 7.1 on headphones. Armed: this output may have it, so the
       processor takes such tracks. What is heard is decided again whenever something changes, without opening anything. */
    private volatile AuraSurround.Settings surroundSettings = AuraSurround.Settings.OFF;
    private volatile boolean surroundBed;               // the Atmos renderer stopped earlier in this video: its bed qualifies
    private volatile String surroundAllowed = "";       // the output the viewer vouches for (spatial_unknown)
    private volatile String surroundFailure = "";
    private volatile boolean surroundArmed;
    private volatile AuraSurround.Decision surroundNow = new AuraSurround.Decision("ordinary", "off");
    private volatile SurroundProcessor surround;
    private long nextSurroundCheck;
    private static AuraSurround.Kernels surroundKernels;
    private synchronized AuraSurround.Kernels loadSurroundKernels() throws java.io.IOException {
        if (surroundKernels == null)
            try (java.io.InputStream in = act.getAssets().open("surround-kernels.bin")) { surroundKernels = new AuraSurround.Kernels(in); }
        return surroundKernels;
    }

    private AuraSurround.Facts surroundFacts() {
        AudioRouter.Profile prof = AudioRouter.getCached(act);
        ObjectAudioRenderer.Capability cpu = ObjectAudioRenderer.surroundCapability(act);
        AuraSurround.Facts f = new AuraSurround.Facts();
        f.on = surroundSettings.on;
        f.mode = audioMode;
        f.route = prof.isHeadphones ? "headphones" : "hdmi".equals(prof.routeKind) ? "hdmi"
            : "other".equals(prof.routeKind) ? "unknown" : "speaker";
        f.spatial = prof.isHeadphones ? AudioRouter.stereoSpatializer(act) : "off";
        f.allowed = prof.deviceName.equals(surroundAllowed);
        f.live = isLiveStream;
        f.failed = surroundFailure;
        f.capable = cpu.objectCapable;
        f.capableWithSdr = cpu.combinedSdrAndObjectCapable;
        f.sdr = sdrRequested;
        return f;
    }
    // UI thread
    private void refreshSurround() {
        AuraSurround.Facts f = surroundFacts();
        f.source = 6;
        surroundArmed = "surround".equals(AuraSurround.decide(f).processor);
        SurroundProcessor p = surround;
        if (p != null && p.broken() && surroundFailure.isEmpty()) f.failed = surroundFailure = "renderer_error";
        ObjectAudioRenderer obj = activeObjectRenderer;
        Format source = exo == null ? null : exo.getAudioFormat();
        f.objects = obj != null && (obj.isActive() || (auraAtmos && trackHasObjects));
        f.dry = trackHasObjects && !auraAtmos && !surroundBed && ObjectAudioRenderer.isAvailable(act);
        f.source = source == null ? 0 : Math.max(0, source.channelCount);
        f.decoded = p == null || f.source == 0 ? 0 : p.decodedChannels();
        f.rate = p == null ? 0 : p.decodedRate();
        // AAC has two meanings for eight channels, one of them with five in front
        f.knownLayout = source == null || f.source != 8 || !MimeTypes.AUDIO_AAC.equals(source.sampleMimeType);
        AuraSurround.Decision before = surroundNow, now = surroundNow = AuraSurround.decide(f);
        if (p != null) p.want(surroundSettings, "surround".equals(now.processor));
        if (!before.processor.equals(now.processor) || !before.reason.equals(now.reason))
            VodTrace.log("AUDIO", "surround=" + now.processor + (now.reason.isEmpty() ? "" : " reason=" + now.reason)
                + " source=" + f.source + "ch decoded=" + f.decoded + "ch hz=" + f.rate + " inPath=" + (p != null && p.inPath()));
    }
    /** "auto,wide,direct,4" and ",bed" at the end when the page knows that Atmos stopped in this video. */
    void setSurround(String spec) {
        AuraSurround.Settings next = AuraSurround.Settings.parse(spec);
        boolean bed = spec != null && spec.trim().endsWith(",bed");
        ui.post(() -> {
            boolean turnedOn = next.on && !surroundSettings.on;
            surroundSettings = next;
            surroundBed = bed;
            if (turnedOn) surroundFailure = "";
            applySurround();
        });
    }
    void setSurroundAllowed(String output) {
        ui.post(() -> {
            surroundAllowed = output == null ? "" : output;
            applySurround();
        });
    }
    // While a file plays, the processor can only join the sound path of a new engine. Leaving and coming back need none.
    private void applySurround() {
        refreshSurround();
        SurroundProcessor p = surround;
        if (exo != null && prepared && url != null && "surround".equals(surroundNow.processor)
                && p != null && !p.inPath() && p.decodedChannels() > 2) rebuildHere();
    }
    private JSONObject surroundJson() throws org.json.JSONException {
        SurroundProcessor p = surround;
        // With nothing open, what Settings may promise for the next film on this output
        AuraSurround.Decision d = surroundNow;
        if (exo == null) {
            AuraSurround.Facts next = surroundFacts();
            next.live = next.sdr = false;
            next.failed = "";
            d = AuraSurround.decide(next);
        }
        JSONObject o = new JSONObject();
        o.put("requested", surroundSettings.on);
        o.put("output", AudioRouter.getCached(act).deviceName);
        o.put("eligible", "surround".equals(d.processor));
        o.put("running", p != null && p.isRunning());
        o.put("processor", d.processor);
        o.put("reason", d.reason);
        o.put("channels", p == null ? 0 : p.decodedChannels());
        o.put("bass", surroundSettings.bassDb);
        o.put("latencyUs", AuraSurround.LATENCY_US);
        return o;
    }
    private volatile boolean dvP7Fallback = false;
    // This title's native Profile 7 decoder would not start: its HDR10 base layer is used instead
    private volatile boolean dvP7Failed = false;
    private volatile Boolean dvDecoderPresent = null;
    private volatile boolean sdrRequested;
    private boolean requestUhd, requestWide, requestWcgWin, requestUhdSdrSupersample, requestUhdHdrSupersample, fixedUhd, wcgWinApplied;
    private int fixedUhdW = 0, fixedUhdH = 0;
    private int currentResizeMode = AspectRatioFrameLayout.RESIZE_MODE_FIT;
    private volatile float lastVideoAspect = 0f;
    private ToneSettings tone = ToneSettings.DEFAULT;
    private int requestGamut = SdrWindow.GAMUT_BT709;
    private HdrPaths hdrPaths = HdrPaths.NONE;
    private int savedWinColorMode = android.content.pm.ActivityInfo.COLOR_MODE_DEFAULT;
    private long nextOutputTrace = Long.MAX_VALUE;
    private int traceFrames, traceDrops;
    private volatile SdrOutput sdrOutput;
    private boolean sdrFirstFrame;
    private volatile String activeVideoDecoder = "";
    private static final String UA = "APL TV (Android)";
    /* AV Sync (Settings > Playback): the picture follows the sound's clock; that clock is shifted by this much.
       + = the sound later than the picture, - = earlier. Changed while playing, the picture catches up at once. */
    static volatile long audioOffsetUs = 0;
    /* Speech-energy ring buffer (100 ms buckets, 120 s history = ~9.6 KB) for on-demand subtitle Auto Sync. */
    private static final int VAD_STEP_MS = 100;
    private static final int VAD_CAP = 1200;
    private final Object vadLock = new Object();
    private final long[] vadTime = new long[VAD_CAP];
    private final int[] vadVal = new int[VAD_CAP];
    private int vadHead = 0, vadCount = 0;
    private volatile boolean vadPassthrough = false;
    private long vadLastPtsUs = Long.MIN_VALUE;
    private float vadPrevSample = 0f;

    private void vadReset() {
        synchronized (vadLock) {
            vadHead = 0;
            vadCount = 0;
            vadPassthrough = false;
            vadLastPtsUs = Long.MIN_VALUE;
            vadPrevSample = 0f;
        }
    }

    private void vadRecord(long bucketMs, int energy) {
        synchronized (vadLock) {
            if (vadCount > 0) {
                int lastIdx = (vadHead + VAD_CAP - 1) % VAD_CAP;
                if (vadTime[lastIdx] == bucketMs) {
                    if (energy > vadVal[lastIdx]) vadVal[lastIdx] = energy;
                    return;
                }
            }
            vadTime[vadHead] = bucketMs;
            vadVal[vadHead] = energy;
            vadHead = (vadHead + 1) % VAD_CAP;
            if (vadCount < VAD_CAP) vadCount++;
        }
    }

    private void vadTapPcm(java.nio.ByteBuffer buf, long ptsUs, int pcmEnc, int ch) {
        if (buf == null || ptsUs < 0) return;
        float prev;
        synchronized (vadLock) {
            if (ptsUs == vadLastPtsUs) return;
            vadLastPtsUs = ptsUs;
            prev = vadPrevSample;
        }
        int pos = buf.position(), lim = buf.limit();
        if (lim <= pos) return;
        int channels = Math.max(1, ch);
        double sumSq = 0.0;
        int n = 0;
        if (pcmEnc == C.ENCODING_PCM_16BIT) {
            int frameBytes = channels * 2;
            int step = frameBytes * 4;
            for (int off = pos; off + 1 < lim; off += step) {
                float s = buf.getShort(off) / 32768.0f;
                float hp = s - prev;
                prev = s;
                sumSq += hp * hp;
                n++;
            }
        } else if (pcmEnc == C.ENCODING_PCM_FLOAT) {
            int frameBytes = channels * 4;
            int step = frameBytes * 4;
            for (int off = pos; off + 3 < lim; off += step) {
                float s = buf.getFloat(off);
                float hp = s - prev;
                prev = s;
                sumSq += hp * hp;
                n++;
            }
        } else {
            return;
        }
        synchronized (vadLock) {
            vadPrevSample = prev;
        }
        if (n <= 0) return;
        double rms = Math.sqrt(sumSq / n);
        int energy = (int) Math.min(255, Math.round(rms * 900.0));
        long bucketMs = (ptsUs / (VAD_STEP_MS * 1000L)) * VAD_STEP_MS;
        vadRecord(bucketMs, energy);
    }

    String audioVadJson() {
        long[] ts;
        int[] vs;
        int cnt;
        boolean pt;
        synchronized (vadLock) {
            cnt = vadCount;
            pt = vadPassthrough;
            ts = new long[cnt];
            vs = new int[cnt];
            int start = (vadHead + VAD_CAP - cnt) % VAD_CAP;
            for (int i = 0; i < cnt; i++) {
                int idx = (start + i) % VAD_CAP;
                ts[i] = vadTime[idx];
                vs[i] = vadVal[idx];
            }
        }
        try {
            JSONObject o = new JSONObject();
            o.put("step", VAD_STEP_MS);
            o.put("passthrough", pt);
            o.put("posMs", (long) positionMs);
            JSONArray bins = new JSONArray();
            for (int i = 0; i < cnt; i++) {
                JSONArray pair = new JSONArray();
                pair.put(ts[i]);
                pair.put(vs[i]);
                bins.put(pair);
            }
            o.put("bins", bins);
            return o.toString();
        } catch (Exception e) {
            return "{}";
        }
    }
    /* fork: downmix 3/4/5/6(5.1)/7(6.1)/8(7.1) decoded PCM to 2ch Stereo when headphones are the active output —
       pass 1ch/2ch (mono/stereo) and any unsupported PCM format straight through instead of throwing ConfigurationException */
    private static final class SafeStereoDownmixer implements androidx.media3.common.audio.AudioProcessor {
        private final android.content.Context ctx;
        private final boolean forceDownmix;
        private final androidx.media3.common.audio.ChannelMixingAudioProcessor inner = new androidx.media3.common.audio.ChannelMixingAudioProcessor();
        private boolean active = false;
        SafeStereoDownmixer(android.content.Context ctx, boolean forceDownmix) {
            this.ctx = ctx.getApplicationContext() != null ? ctx.getApplicationContext() : ctx;
            this.forceDownmix = forceDownmix;
            inner.putChannelMixingMatrix(new androidx.media3.common.audio.ChannelMixingMatrix(3, 2, new float[] {
                0.6f, 0f,  0f, 0.6f,  0.42f, 0.42f
            }));
            inner.putChannelMixingMatrix(new androidx.media3.common.audio.ChannelMixingMatrix(4, 2, new float[] {
                0.5f, 0f,  0f, 0.5f,  0.5f, 0f,  0f, 0.5f
            }));
            inner.putChannelMixingMatrix(new androidx.media3.common.audio.ChannelMixingMatrix(5, 2, new float[] {
                0.5f, 0f,  0f, 0.5f,  0.354f, 0.354f,  0.354f, 0f,  0f, 0.354f
            }));
            inner.putChannelMixingMatrix(new androidx.media3.common.audio.ChannelMixingMatrix(6, 2, new float[] {
                0.5f, 0f,  0f, 0.5f,  0.354f, 0.354f,  0f, 0f,  0.354f, 0f,  0f, 0.354f
            }));
            inner.putChannelMixingMatrix(new androidx.media3.common.audio.ChannelMixingMatrix(7, 2, new float[] {
                0.45f, 0f,  0f, 0.45f,  0.32f, 0.32f,  0f, 0f,  0.32f, 0.32f,  0.32f, 0f,  0f, 0.32f
            }));
            inner.putChannelMixingMatrix(new androidx.media3.common.audio.ChannelMixingMatrix(8, 2, new float[] {
                0.45f, 0f,  0f, 0.45f,  0.32f, 0.32f,  0f, 0f,  0.32f, 0f,  0f, 0.32f,  0.32f, 0f,  0f, 0.32f
            }));
        }
        @Override public AudioFormat configure(AudioFormat inputAudioFormat) {
            if ((!forceDownmix && !AudioRouter.getCached(ctx).isHeadphones) || inputAudioFormat.channelCount <= 2) {
                active = false;
                return AudioFormat.NOT_SET;
            }
            try {
                AudioFormat out = inner.configure(inputAudioFormat);
                active = !AudioFormat.NOT_SET.equals(out);
                return out;
            } catch (UnhandledAudioFormatException e) {
                active = false;
                return AudioFormat.NOT_SET;
            }
        }
        @Override public boolean isActive() { return active && inner.isActive(); }
        @Override public void queueInput(java.nio.ByteBuffer inputBuffer) { if (active) inner.queueInput(inputBuffer); }
        @Override public void queueEndOfStream() { if (active) inner.queueEndOfStream(); }
        @Override public java.nio.ByteBuffer getOutput() { return active ? inner.getOutput() : EMPTY_BUFFER; }
        @Override public boolean isEnded() { return !active || inner.isEnded(); }
        @Override public void flush() { if (active) inner.flush(); }
        @Override public void reset() { active = false; inner.reset(); }
    }
    private static boolean isDvProfile7(Format f) {
        if (f == null || !MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType)) return false;
        if (f.codecs == null || !f.codecs.matches("(?i)^dv[ha][e1v]\\.0?7(\\b|\\.).*")) return false;
        return f.colorInfo == null || f.colorInfo.colorTransfer != C.COLOR_TRANSFER_SDR;
    }

    /* Media3 finds an HEVC decoder by itself for Profile 4 and 8, never for Profile 7: without a Dolby Vision
       decoder (most phones) the picture was left out and only the sound played. Any Dolby Vision decoder keeps
       the native path, whatever profiles it lists: the list is not proof that Profile 7 fails, and onPlayerError covers one
       that will not start. */
    private boolean hasDolbyVisionDecoder() {
        Boolean known = dvDecoderPresent;
        if (known != null) return known;
        try {
            known = !androidx.media3.exoplayer.mediacodec.MediaCodecUtil
                .getDecoderInfos(MimeTypes.VIDEO_DOLBY_VISION, false, false).isEmpty();
        } catch (androidx.media3.exoplayer.mediacodec.MediaCodecUtil.DecoderQueryException e) {
            return true;   // unknown: as before, asked again next time
        }
        dvDecoderPresent = known;
        VodTrace.log("EXO", "dolbyVisionDecoder=" + known);
        return known;
    }

    private boolean usesP7BaseLayer(Format f) {
        return isDvProfile7(f) && (dvP7Fallback || dvP7Failed || !hasDolbyVisionDecoder());
    }

    private Format effectiveVideoFormat(Format f) {
        if (usesP7BaseLayer(f)) {
            return f.buildUpon()
                .setSampleMimeType(MimeTypes.VIDEO_H265)
                .setCodecs(null)
                .build();
        }
        return f;
    }

    int toneSession() {
        SdrOutput g = sdrOutput;
        return g != null && g.configured && g.usesRgb() ? g.session : 0;
    }

    String toneMode() {
        SdrOutput g = sdrOutput;
        if (g == null || !g.configured || !g.usesRgb()) return "";
        return g.sdrSource ? "sdr" : "hdr";
    }

    boolean isNativeHdr() {
        if (exo == null) return false;
        if (sdrOutput != null && sdrOutput.configured) return false;
        Format v = exo.getVideoFormat();
        if (v == null) return false;
        boolean isDv = MimeTypes.VIDEO_DOLBY_VISION.equals(v.sampleMimeType)
            || (v.codecs != null && v.codecs.matches("(?i)^dv(h|a)[e1v].*"));
        if (isDv) return true;
        return v.colorInfo != null
            && (v.colorInfo.colorTransfer == C.COLOR_TRANSFER_ST2084
                || v.colorInfo.colorTransfer == C.COLOR_TRANSFER_HLG);
    }

    boolean adjustTone(int session, String values) {
        return adjustTone(session, values, false);
    }

    boolean adjustTone(int session, String values, boolean split) {
        SdrOutput g = sdrOutput;
        if (g == null || session != g.session || !g.configured || !g.usesRgb()) return false;
        ToneSettings prev = g.controls;
        ToneSettings next = ToneSettings.parse(values);
        g.splitPreview = split && g.sdrSource;
        g.controls = next;
        if (prev == null || prev.sdrDeband != next.sdrDeband || prev.sdrQuality != next.sdrQuality
                || prev.sdrVibrance != next.sdrVibrance || prev.sdrDetail != next.sdrDetail
                || prev.sdrContrast != next.sdrContrast || prev.sdrBrightness != next.sdrBrightness) {
            g.debandGuard.resetForManualChange(android.os.SystemClock.elapsedRealtime());
        }
        return true;
    }

    private String sdrStatus() {
        if (sdrOutput == null || !sdrOutput.configured) return "Native (SDR skipped: " + (bypassReason.isEmpty() ? "pending" : bypassReason) + ")";
        if (!sdrFirstFrame) return "Starting SDR conversion";
        SdrWindow w = sdrOutput.window;
        String bitTag = w.shortBitTag();
        String passTag = "passthrough".equals(w.pathKind) ? " passthrough" : "";
        String color = w.wide
            ? SdrWindow.modeLabel(w.mode) + (bitTag.isEmpty() ? "" : " " + bitTag) + passTag
            : "BT.709 " + (bitTag.isEmpty() ? "8b" : bitTag);
        return "SDR " + color + " (" + sdrOutput.path() + ", " + sdrOutput.input + ")";
    }

    private android.view.SurfaceView surfaceView() {
        View v = view == null ? null : view.getVideoSurfaceView();
        return v instanceof android.view.SurfaceView ? (android.view.SurfaceView) v : null;
    }

    private void resetBufferSize() {
        if (!fixedUhd) return;
        fixedUhd = false;
        fixedUhdW = 0;
        fixedUhdH = 0;
        android.view.SurfaceView v = surfaceView();
        if (v != null) v.getHolder().setSizeFromLayout();
        VodTrace.log("SDR", "surface_reset layout");
    }

    // True 4K Buffer is worth giving up only where the layout is smaller than it.
    private boolean canLowerHdrBuffer() {
        android.view.SurfaceView v = surfaceView();
        return requestUhd && fixedUhd && v != null && v.getWidth() > 0
            && (long) v.getWidth() * v.getHeight() < (long) fixedUhdW * fixedUhdH;
    }

    private AspectRatioFrameLayout contentFrame() {
        if (view == null) return null;
        View sv = view.getVideoSurfaceView();
        if (sv != null && sv.getParent() instanceof AspectRatioFrameLayout) {
            return (AspectRatioFrameLayout) sv.getParent();
        }
        for (int i = 0; i < view.getChildCount(); i++) {
            View child = view.getChildAt(i);
            if (child instanceof AspectRatioFrameLayout) return (AspectRatioFrameLayout) child;
        }
        return null;
    }

    private void applyContentAspectRatio() {
        if (view == null) return;
        view.setResizeMode(currentResizeMode);
        AspectRatioFrameLayout cf = contentFrame();
        if (cf != null) {
            // A reused PlayerView must forget the old crop while the new decoder starts.
            cf.setAspectRatio(lastVideoAspect);
            cf.setResizeMode(currentResizeMode);
            cf.requestLayout();
        }
    }

    // Media3 1.5.1 MediaCodecVideoRenderer suppresses maybeNotifyVideoSizeChanged() when a custom
    // VideoSink (SdrOutput) is attached, leaving PlayerView's AspectRatioFrameLayout stuck at 0f
    // (which causes AspectRatioFrameLayout.onMeasure to short-circuit and ignore RESIZE_MODE_ZOOM/FIT).
    private void updateVideoAspect(VideoSelector owner, int w, int h, float sar, int rotationDegrees) {
        if (w <= 0 || h <= 0) return;
        float ratio = sar > 0f ? sar : 1f;
        int dw = w, dh = h;
        if (rotationDegrees == 90 || rotationDegrees == 270) {
            dw = h;
            dh = w;
            ratio = 1f / ratio;
        }
        final int fw = dw, fh = dh;
        final float aspect = (dw * ratio) / (float) dh;
        if (!(aspect > 0.1f && aspect < 10f)) return;
        final int session = playbackSession;
        ui.post(() -> {
            // Codec callbacks can be queued behind a switch to a new player.
            if (owner != selector || session != playbackSession || exo == null || url == null) return;
            lastKnownW = fw;
            lastKnownH = fh;
            lastVideoAspect = aspect;
            applyContentAspectRatio();
            pipChanged.run();
        });
    }

    void onConfigChanged() {
        ui.post(() -> {
            placeView();
            applyContentAspectRatio();
        });
    }

    private void resetWindowColorMode() {
        if (!wcgWinApplied) return;
        wcgWinApplied = false;
        try {
            if (act.getWindow() != null) {
                act.getWindow().setColorMode(savedWinColorMode);
                VodTrace.log("SDR", "win_color_reset mode=" + savedWinColorMode);
            }
        } catch (RuntimeException e) {
            VodTrace.log("SDR", "win_color_reset_err " + e.getClass().getSimpleName());
        }
    }

    private void applyWindowColorMode(boolean eligible) {
        // Only apply COLOR_MODE_WIDE_COLOR_GAMUT for Display-P3 Wide SDR.
        // Untagged BT.2020 SDR passthrough must keep Window ColorMode at Default so SurfaceFlinger
        // passes raw BT.2020 pixels 1:1 untouched instead of treating tag=0 as sRGB and clamping.
        boolean wcgAllowed = requestGamut == SdrWindow.GAMUT_DISPLAY_P3;
        if (!sdrRequested || !requestWide || !requestWcgWin || !eligible || !wcgAllowed) {
            if (sdrRequested && requestWide && requestWcgWin && eligible && !wcgAllowed) {
                VodTrace.log("SDR", "win_color_skip bt2020_keeps_default_window");
            }
            resetWindowColorMode();
            return;
        }
        android.view.Display d = act.getWindowManager().getDefaultDisplay();
        boolean isWideDisplay = d != null && d.isWideColorGamut();
        if (!isWideDisplay) {
            resetWindowColorMode();
            VodTrace.log("SDR", "win_color_skip display_not_wide_gamut");
            return;
        }
        if (wcgWinApplied) return;
        try {
            android.view.Window win = act.getWindow();
            if (win == null) return;
            savedWinColorMode = win.getColorMode();
            win.setColorMode(android.content.pm.ActivityInfo.COLOR_MODE_WIDE_COLOR_GAMUT);
            wcgWinApplied = true;
            VodTrace.log("SDR", "win_color_set old=" + savedWinColorMode + " now=" + win.getColorMode()
                    + " isWideDisplay=true hdmi=unverified");
        } catch (RuntimeException e) {
            VodTrace.log("SDR", "win_color_err " + e.getClass().getSimpleName());
        }
    }

    private boolean isTvDevice() {
        try {
            android.app.UiModeManager umm = (android.app.UiModeManager) act.getSystemService(android.content.Context.UI_MODE_SERVICE);
            if (umm != null && umm.getCurrentModeType() == android.content.res.Configuration.UI_MODE_TYPE_TELEVISION) return true;
        } catch (Throwable ignored) {}
        try {
            android.content.pm.PackageManager pm = act.getPackageManager();
            if (pm != null && (pm.hasSystemFeature(android.content.pm.PackageManager.FEATURE_LEANBACK)
                    || pm.hasSystemFeature(android.content.pm.PackageManager.FEATURE_TELEVISION))) return true;
        } catch (Throwable ignored) {}
        return false;
    }

    private static boolean isShieldDevice() {
        return "NVIDIA".equalsIgnoreCase(android.os.Build.MANUFACTURER)
            && android.os.Build.MODEL != null
            && android.os.Build.MODEL.toUpperCase(java.util.Locale.ROOT).contains("SHIELD");
    }

    private boolean is4kDisplayMode() {
        android.view.SurfaceView v = surfaceView();
        android.view.Display d = v != null && v.getDisplay() != null ? v.getDisplay() : act.getWindowManager().getDefaultDisplay();
        android.view.Display.Mode mode = d == null ? null : d.getMode();
        return mode != null
            && Math.max(mode.getPhysicalWidth(), mode.getPhysicalHeight()) >= 3840
            && Math.min(mode.getPhysicalWidth(), mode.getPhysicalHeight()) >= 2160;
    }

    private void selectBufferSize(Format f) {
        if (!sdrRequested || sdrOutput == null || f == null) return;
        boolean accepts = sdrOutput.accepts(f);
        applyWindowColorMode(accepts);
        // 4K SDR routed through SDR Cinema Enhancement must keep a 4K SurfaceHolder buffer
        // on a physical 4K display so 4K SDR never silently drops to 1080p.
        boolean isSdrEnhance = accepts && !sdrOutput.evidence.get(f).convert;
        if (!requestUhd && !isSdrEnhance) return;
        android.view.SurfaceView v = surfaceView();
        boolean is4kInput = SdrOutput.isUhdInput(f.width, f.height);
        boolean is4kMode = is4kDisplayMode();
        if (!accepts || !is4kInput || !is4kMode || v == null) {
            resetBufferSize();
            VodTrace.log("SDR", "surface_layout input=" + f.width + "x" + f.height
                    + " accepts=" + accepts + " is4kIn=" + is4kInput + " is4kMode=" + is4kMode
                    + " display=" + displayBrief());
            return;
        }
        int bw = 3840, bh = 2160;
        if (f.width > 0 && f.height > 0) {
            float sar = f.pixelWidthHeightRatio > 0f ? f.pixelWidthHeightRatio : 1f;
            float ar = (f.width * sar) / (float) f.height;
            if (Math.abs(ar - (16f / 9f)) > 0.02f) {
                if (ar > (16f / 9f)) {
                    bw = 3840;
                    bh = Math.max(2, (Math.round(3840f / ar) + 1) & ~1);
                } else {
                    bh = 2160;
                    bw = Math.max(2, (Math.round(2160f * ar) + 1) & ~1);
                }
            }
        }
        if (fixedUhd && fixedUhdW == bw && fixedUhdH == bh) return;
        try {
            // Change only the backing buffer while preserving the video's exact aspect ratio.
            v.getHolder().setFixedSize(bw, bh);
            fixedUhd = true;
            fixedUhdW = bw;
            fixedUhdH = bh;
            VodTrace.log("SDR", "surface_request=" + bw + "x" + bh + " input=" + f.width + "x" + f.height
                    + " layout=" + v.getWidth() + "x" + v.getHeight()
                    + " display=" + displayBrief());
        } catch (RuntimeException e) {
            VodTrace.log("SDR", "surface_request_failed " + e.getClass().getSimpleName());
        }
    }

    private String bufferSize() {
        android.view.SurfaceView v = surfaceView();
        if (v == null) return "unknown";
        android.graphics.Rect r = v.getHolder().getSurfaceFrame();
        return r.width() + "x" + r.height();
    }

    private static int processPssMiB() {
        try {
            android.os.Debug.MemoryInfo mi = new android.os.Debug.MemoryInfo();
            android.os.Debug.getMemoryInfo(mi);
            return mi.getTotalPss() >> 10;
        } catch (Throwable ignored) {
            return -1;
        }
    }

    private void traceOutput(String phase) {
        if (exo == null || !sdrRequested || sdrOutput == null || url == null) return;
        try {
            DecoderCounters dc = exo.getVideoDecoderCounters();
            if (dc != null) dc.ensureUpdated();
            int rendered = dc == null ? 0 : dc.renderedOutputBufferCount;
            int dropped = dc == null ? 0 : dc.droppedBufferCount;
            Runtime rt = Runtime.getRuntime();
            android.view.SurfaceView v = surfaceView();
            VodTrace.log("SDR", phase + " posMs=" + exo.getCurrentPosition()
                    + " output=" + sdrStatus()
                    + " " + sdrOutput.controls
                    + (sdrOutput.timing == null ? "" : " " + sdrOutput.timing.summary())
                    + " req4k=" + requestUhd + " reqWide=" + requestWide + " reqWcgWin=" + requestWcgWin
                    + " fixed=" + fixedUhd + " wcgApplied=" + wcgWinApplied
                    + " holder=" + bufferSize()
                    + (v == null ? "" : " view=" + v.getWidth() + "x" + v.getHeight())
                    + (sdrOutput.configured ? " " + sdrOutput.window.description() : " path=native")
                    + " display=" + displayBrief()
                    + " rendered=" + rendered + " drops=" + dropped
                    + " interval=" + (rendered - traceFrames) + "/" + (dropped - traceDrops)
                    + " bufferedMs=" + exo.getTotalBufferedDuration()
                    + " javaMiB=" + ((rt.totalMemory() - rt.freeMemory()) >> 20)
                    + " nativeMiB=" + (android.os.Debug.getNativeHeapAllocatedSize() >> 20)
                    + " pssMiB=" + processPssMiB()
                    + " hdmi=unverified");
            traceFrames = rendered;
            traceDrops = dropped;
        } catch (RuntimeException e) {
            VodTrace.log("SDR", "output_trace_error " + e.getClass().getSimpleName());
        }
    }

    private long elapsedMs() {
        long t0 = openMonoMs;
        return t0 > 0L ? (android.os.SystemClock.elapsedRealtime() - t0) : 0L;
    }

    private static String colorSummary(androidx.media3.common.ColorInfo ci) {
        if (ci == null) return "null";
        String sp = ci.colorSpace == C.COLOR_SPACE_BT2020 ? "BT2020"
            : ci.colorSpace == C.COLOR_SPACE_BT709 ? "BT709"
            : ci.colorSpace == C.COLOR_SPACE_BT601 ? "BT601"
            : String.valueOf(ci.colorSpace);
        String rg = ci.colorRange == C.COLOR_RANGE_LIMITED ? "LIM"
            : ci.colorRange == C.COLOR_RANGE_FULL ? "FULL"
            : String.valueOf(ci.colorRange);
        String tr = ci.colorTransfer == C.COLOR_TRANSFER_ST2084 ? "PQ(ST2084)"
            : ci.colorTransfer == C.COLOR_TRANSFER_HLG ? "HLG"
            : ci.colorTransfer == C.COLOR_TRANSFER_SDR ? "SDR"
            : ci.colorTransfer == C.COLOR_TRANSFER_GAMMA_2_2 ? "G2.2"
            : ci.colorTransfer == C.COLOR_TRANSFER_SRGB ? "SRGB"
            : ci.colorTransfer == C.COLOR_TRANSFER_LINEAR ? "LIN"
            : String.valueOf(ci.colorTransfer);
        return sp + "/" + rg + "/" + tr
            + "/bit=" + ci.lumaBitdepth + "," + ci.chromaBitdepth
            + "/hdrStatic=" + (ci.hdrStaticInfo != null ? (ci.hdrStaticInfo.length + "B") : "no");
    }

    private static String formatSummary(Format f) {
        if (f == null) return "null";
        return "mime=" + f.sampleMimeType
            + " codecs=" + f.codecs
            + " " + f.width + "x" + f.height
            + " fps=" + String.format(java.util.Locale.US, "%.2f", f.frameRate)
            + " color={" + colorSummary(f.colorInfo) + "}";
    }

    private static byte[] staticInfo(android.media.MediaFormat mf) {
        try {
            java.nio.ByteBuffer b = mf == null ? null : mf.getByteBuffer(android.media.MediaFormat.KEY_HDR_STATIC_INFO);
            if (b == null) return null;
            byte[] out = new byte[b.remaining()];
            b.duplicate().get(out);
            return out;
        } catch (RuntimeException ignored) { return null; }
    }

    private static int colorKey(android.media.MediaFormat mf, String key) {
        try { return mf.getInteger(key, Format.NO_VALUE); }
        catch (RuntimeException ignored) { return Format.NO_VALUE; }
    }

    private static String mediaFormatSummary(android.media.MediaFormat mf) {
        if (mf == null) return "null";
        StringBuilder sb = new StringBuilder();
        try { if (mf.containsKey(android.media.MediaFormat.KEY_MIME)) sb.append("mime=").append(mf.getString(android.media.MediaFormat.KEY_MIME)); } catch (Throwable ignored) {}
        try { if (mf.containsKey(android.media.MediaFormat.KEY_COLOR_STANDARD)) sb.append(" cs=").append(mf.getInteger(android.media.MediaFormat.KEY_COLOR_STANDARD)); } catch (Throwable ignored) {}
        try { if (mf.containsKey(android.media.MediaFormat.KEY_COLOR_TRANSFER)) sb.append(" ct=").append(mf.getInteger(android.media.MediaFormat.KEY_COLOR_TRANSFER)); } catch (Throwable ignored) {}
        try { if (mf.containsKey(android.media.MediaFormat.KEY_COLOR_RANGE)) sb.append(" cr=").append(mf.getInteger(android.media.MediaFormat.KEY_COLOR_RANGE)); } catch (Throwable ignored) {}
        try { if (mf.containsKey(android.media.MediaFormat.KEY_PROFILE)) sb.append(" prof=").append(mf.getInteger(android.media.MediaFormat.KEY_PROFILE)); } catch (Throwable ignored) {}
        try { if (mf.containsKey(android.media.MediaFormat.KEY_LEVEL)) sb.append(" lvl=").append(mf.getInteger(android.media.MediaFormat.KEY_LEVEL)); } catch (Throwable ignored) {}
        try { sb.append(" hdrStatic=").append(mf.containsKey(android.media.MediaFormat.KEY_HDR_STATIC_INFO)); } catch (Throwable ignored) {}
        try { if (mf.containsKey("hdr10-plus-info")) sb.append(" hdr10Plus=true"); } catch (Throwable ignored) {}
        return sb.toString().trim();
    }

    private String displayBrief() {
        try {
            android.view.Display d = act.getWindowManager().getDefaultDisplay();
            android.view.Display.Mode m = d != null ? d.getMode() : null;
            String modeStr = m != null
                ? (m.getPhysicalWidth() + "x" + m.getPhysicalHeight() + "@" + String.format(java.util.Locale.US, "%.2f", m.getRefreshRate()) + "Hz")
                : "?";
            boolean hdr = d != null && d.isHdr();
            int cm = act.getWindow() != null ? act.getWindow().getColorMode() : -1;
            String cmStr = cm == android.content.pm.ActivityInfo.COLOR_MODE_HDR ? "HDR"
                : cm == android.content.pm.ActivityInfo.COLOR_MODE_WIDE_COLOR_GAMUT ? "WIDE_GAMUT"
                : cm == android.content.pm.ActivityInfo.COLOR_MODE_DEFAULT ? "DEFAULT"
                : String.valueOf(cm);
            return modeStr + " isHdr=" + hdr + " winColor=" + cmStr;
        } catch (Throwable t) {
            return "err";
        }
    }

    private final class DvFallbackVideoRenderer extends androidx.media3.exoplayer.video.MediaCodecVideoRenderer {
        private final SdrOutput output;
        private final VideoSelector owner = selector;
        DvFallbackVideoRenderer(
            android.content.Context context,
            androidx.media3.exoplayer.mediacodec.MediaCodecAdapter.Factory codecAdapterFactory,
            androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
            long allowedJoiningTimeMs,
            boolean enableDecoderFallback,
            Handler eventHandler,
            androidx.media3.exoplayer.video.VideoRendererEventListener eventListener,
            int maxDroppedFramesToNotify, SdrOutput output) {
            super(context, codecAdapterFactory, mediaCodecSelector, allowedJoiningTimeMs,
                  enableDecoderFallback, eventHandler, eventListener, maxDroppedFramesToNotify,
                  30f, output == null ? null : output.sink);
            this.output = output;
            if (output != null) output.renderer = this;
        }
        private Format routed(Format format) {
            return output == null ? effectiveVideoFormat(format) : output.baseLayer(format);
        }
        @Override protected void onReadyToInitializeCodec(Format format) throws androidx.media3.exoplayer.ExoPlaybackException {
            if (output != null && !output.accepts(format)) {
                throw createRendererException(new IllegalArgumentException("SDR input changed"), format,
                    PlaybackException.ERROR_CODE_VIDEO_FRAME_PROCESSOR_INIT_FAILED);
            }
            if (output != null) output.selectPath();
            super.onReadyToInitializeCodec(output == null ? routed(format) : output.graphInput(routed(format), output.evidence.get(format).convert));
            if (output != null) {
                // The first picture. Later ones start with their own first frame, see processOutputBuffer.
                if (output.signals.last() == null) output.signals.begin(Long.MIN_VALUE, output.signalOf(format, null));
                output.sdrSource = !output.evidence.get(format).convert;
                if (format.frameRate > 0f) output.inputFps = format.frameRate;
                output.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
                output.input = output.inputName(format);
                output.configured = true;
                VodTrace.log("SDR", "graph_ready path=" + output.path() + " sdrSource=" + output.sdrSource
                    + " input=" + formatSummary(format)
                    + " req4k=" + requestUhd + " reqGamut=" + SdrWindow.gamutName(requestGamut)
                    + " reqWide=" + requestWide + " reqWcgWin=" + requestWcgWin);
            }
        }
        private Format probe;
        private int probeSamples;
        @Override protected androidx.media3.exoplayer.DecoderReuseEvaluation onInputFormatChanged(
                androidx.media3.exoplayer.FormatHolder holder) throws androidx.media3.exoplayer.ExoPlaybackException {
            if (output != null && output.timing != null) {
                Format f = holder.format;
                output.timing.format(f != null && f.drmInitData == null && f.cryptoType == C.CRYPTO_TYPE_NONE
                        && MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType) && f.codecs != null
                        && f.codecs.matches("(?i)^(dvhe|dvh1|hev1|hvc1)[.]0?8([.].*)?$") && output.accepts(f));
            }
            probe = null;
            SdrOutput graph = sdrOutput;
            if (output == null && owner == selector && graph != null && holder.format != null
                    && graph.allowsProbe(holder.format) && graph.evidence.needsSample(holder.format)) {
                probe = holder.format;
                probeSamples = 2;
            }
            return super.onInputFormatChanged(holder);
        }

        @Override protected void onPositionReset(long positionUs, boolean joining)
                throws androidx.media3.exoplayer.ExoPlaybackException {
            if (output != null && output.timing != null) output.timing.flush();
            if (output != null) output.signals.flush();
            super.onPositionReset(positionUs, joining);
        }

        @Override protected void onQueueInputBuffer(androidx.media3.decoder.DecoderInputBuffer buffer)
                throws androidx.media3.exoplayer.ExoPlaybackException {
            super.onQueueInputBuffer(buffer);
            if (output != null && output.timing != null && buffer.data != null && !buffer.isEncrypted()
                    && getCodecInfo() != null && !getCodecInfo().secure) {
                output.timing.observe(buffer.data, buffer.timeUs + getBufferTimestampAdjustmentUs());
            }
            SdrOutput graph = sdrOutput;
            if (probe == null || owner != selector || graph == null || buffer.isEncrypted()
                    || buffer.data == null || !buffer.isKeyFrame()) return;
            if (graph.evidence.sample(probe, buffer.data)) {
                if (graph.accepts(probe)) reselect(graph, graph.evidence.get(probe).reason);
                probe = null;
            } else if (--probeSamples <= 0 || !graph.evidence.needsSample(probe)) {
                VodTrace.log("SDR", "in-band result=" + graph.evidence.get(probe).reason);
                probe = null;
            }
        }

        private void reselect(SdrOutput graph, String source) {
            ui.post(() -> {
                if (owner != selector || graph != sdrOutput || exo == null || url == null) return;
                VodTrace.log("SDR", source + " confirmed; reselect once");
                owner.recheck();
            });
        }

        private HdrSignal nextSignal;
        // The frames of the format before may still wait in the graph, so a new meaning begins at a timestamp.
        @Override protected boolean processOutputBuffer(long positionUs, long elapsedRealtimeUs,
                androidx.media3.exoplayer.mediacodec.MediaCodecAdapter codec, java.nio.ByteBuffer buffer, int bufferIndex,
                int bufferFlags, int sampleCount, long bufferPresentationTimeUs, boolean isDecodeOnlyBuffer,
                boolean isLastBuffer, Format format) throws androidx.media3.exoplayer.ExoPlaybackException {
            if (nextSignal != null) {
                output.signals.begin(bufferPresentationTimeUs + getBufferTimestampAdjustmentUs(), nextSignal);
                nextSignal = null;
            }
            return super.processOutputBuffer(positionUs, elapsedRealtimeUs, codec, buffer, bufferIndex, bufferFlags,
                sampleCount, bufferPresentationTimeUs, isDecodeOnlyBuffer, isLastBuffer, format);
        }

        @Override protected void onOutputFormatChanged(Format format, android.media.MediaFormat mediaFormat) {
            if (output != null) {
                nextSignal = output.signalOf(format, staticInfo(mediaFormat));
                int transfer = colorKey(mediaFormat, android.media.MediaFormat.KEY_COLOR_TRANSFER);
                if (owner == selector && output == sdrOutput && output.evidence.contradicts(format, transfer)) {
                    VodTrace.log("SDR", "decoder output differs transfer=" + transfer + " expected=" + nextSignal.kind);
                    event("error", JSONObject.quote("SDR_DECODER_OUTPUT"));
                }
            }
            SdrOutput graph = sdrOutput;
            if (sdrRequested && owner == selector && graph != null) {
                VodTrace.log("SDR", "decoder_output graph=" + (output != null)
                    + " " + mediaFormatSummary(mediaFormat));
                if (output == null && mediaFormat != null && graph.allowsProbe(format)
                        && graph.evidence.get(format).canProbe) {
                    int space = colorKey(mediaFormat, android.media.MediaFormat.KEY_COLOR_STANDARD);
                    int transfer = colorKey(mediaFormat, android.media.MediaFormat.KEY_COLOR_TRANSFER);
                    int range = colorKey(mediaFormat, android.media.MediaFormat.KEY_COLOR_RANGE);
                    if (graph.evidence.confirm(format, space, transfer, range)) {
                        if (graph.accepts(format)) reselect(graph, graph.evidence.get(format).reason);
                    }
                }
            }
            // Forward exact decoded crop dimensions to AspectRatioFrameLayout (needed when VideoSink/SdrOutput is active).
            if (mediaFormat != null) {
                int mw = 0, mh = 0;
                try {
                    if (mediaFormat.containsKey("crop-right") && mediaFormat.containsKey("crop-left")
                            && mediaFormat.containsKey("crop-bottom") && mediaFormat.containsKey("crop-top")) {
                        mw = mediaFormat.getInteger("crop-right") - mediaFormat.getInteger("crop-left") + 1;
                        mh = mediaFormat.getInteger("crop-bottom") - mediaFormat.getInteger("crop-top") + 1;
                    } else if (mediaFormat.containsKey(android.media.MediaFormat.KEY_WIDTH)
                            && mediaFormat.containsKey(android.media.MediaFormat.KEY_HEIGHT)) {
                        mw = mediaFormat.getInteger(android.media.MediaFormat.KEY_WIDTH);
                        mh = mediaFormat.getInteger(android.media.MediaFormat.KEY_HEIGHT);
                    }
                } catch (Throwable ignored) {}
                if (mw <= 0 || mh <= 0) {
                    mw = format != null ? format.width : 0;
                    mh = format != null ? format.height : 0;
                }
                if (mw > 0 && mh > 0) {
                    updateVideoAspect(owner, mw, mh,
                        format != null ? format.pixelWidthHeightRatio : 1f,
                        format != null ? format.rotationDegrees : 0);
                }
            }
            // The graph registers its input separately from decoder configuration.
            super.onOutputFormatChanged(output == null ? format : output.graphInput(routed(format), output.evidence.get(format).convert), mediaFormat);
        }
        @Override protected void onRelease() {
            try { super.onRelease(); }
            finally { if (output != null) output.sink.release(); }
        }
        @Override protected int supportsFormat(
            androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
            Format format) throws androidx.media3.exoplayer.mediacodec.MediaCodecUtil.DecoderQueryException {
            if (output != null && !output.accepts(format)) {
                return androidx.media3.exoplayer.RendererCapabilities.create(C.FORMAT_UNSUPPORTED_TYPE);
            }
            return super.supportsFormat(mediaCodecSelector, routed(format));
        }
        @Override protected List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> getDecoderInfos(
            androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
            Format format,
            boolean requiresSecureDecoder) throws androidx.media3.exoplayer.mediacodec.MediaCodecUtil.DecoderQueryException {
            Format eff = routed(format);
            List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> list = super.getDecoderInfos(mediaCodecSelector, eff, requiresSecureDecoder);
            String key = (format != null ? (format.sampleMimeType + "|" + format.codecs) : "null") + "|" + eff.sampleMimeType + "|" + dvP7Fallback + "|" + requiresSecureDecoder;
            if (!key.equals(lastLoggedDecoderKey)) {
                lastLoggedDecoderKey = key;
                StringBuilder names = new StringBuilder("[");
                if (list != null) {
                    for (int i = 0; i < Math.min(list.size(), 6); i++) {
                        if (i > 0) names.append(",");
                        names.append(list.get(i).name);
                    }
                }
                names.append("]");
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms getDecoderInfos isDvP7=" + isDvProfile7(format)
                    + " dvP7Fallback=" + dvP7Fallback
                    + " orig=[" + formatSummary(format) + "]"
                    + " eff=[" + formatSummary(eff) + "]"
                    + " decoders=" + names);
            }
            return list;
        }
        @Override protected androidx.media3.exoplayer.mediacodec.MediaCodecAdapter.Configuration getMediaCodecConfiguration(
            androidx.media3.exoplayer.mediacodec.MediaCodecInfo codecInfo,
            Format format,
            android.media.MediaCrypto crypto,
            float codecOperatingRate) {
            Format eff = routed(format);
            androidx.media3.exoplayer.mediacodec.MediaCodecAdapter.Configuration cfg =
                super.getMediaCodecConfiguration(codecInfo, eff, crypto, codecOperatingRate);
            VodTrace.log("EXO", "t+" + elapsedMs() + "ms codecCfg codec=" + (codecInfo != null ? codecInfo.name : "null")
                + " codecMime=" + (codecInfo != null ? codecInfo.mimeType : "null")
                + " dvP7Fallback=" + dvP7Fallback
                + " eff=[" + formatSummary(eff) + "]"
                + " mf=[" + mediaFormatSummary(cfg != null ? cfg.mediaFormat : null) + "]");
            return cfg;
        }
        @Override protected androidx.media3.exoplayer.DecoderReuseEvaluation canReuseCodec(
            androidx.media3.exoplayer.mediacodec.MediaCodecInfo codecInfo,
            Format oldFormat,
            Format newFormat) {
            if (output != null && !output.accepts(newFormat)) {
                return new androidx.media3.exoplayer.DecoderReuseEvaluation(codecInfo.name, oldFormat, newFormat,
                    androidx.media3.exoplayer.DecoderReuseEvaluation.REUSE_RESULT_NO,
                    androidx.media3.exoplayer.DecoderReuseEvaluation.DISCARD_REASON_VIDEO_COLOR_INFO_CHANGED);
            }
            return super.canReuseCodec(codecInfo, routed(oldFormat), routed(newFormat));
        }
    }

    private final class SyncedRenderers extends DefaultRenderersFactory {
        SyncedRenderers(android.content.Context c) { super(c); }
        @Override protected void buildVideoRenderers(
            android.content.Context context,
            int extensionRendererMode,
            androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
            boolean enableDecoderFallback,
            Handler eventHandler,
            androidx.media3.exoplayer.video.VideoRendererEventListener eventListener,
            long allowedVideoJoiningTimeMs,
            ArrayList<androidx.media3.exoplayer.Renderer> out) {
            int startIndex = out.size();
            super.buildVideoRenderers(
                context, extensionRendererMode, mediaCodecSelector, enableDecoderFallback,
                eventHandler, eventListener, allowedVideoJoiningTimeMs, out);
            for (int i = startIndex; i < out.size(); i++) {
                if (out.get(i).getClass() == androidx.media3.exoplayer.video.MediaCodecVideoRenderer.class) {
                    out.set(i, new DvFallbackVideoRenderer(
                        context, getCodecAdapterFactory(), mediaCodecSelector,
                        allowedVideoJoiningTimeMs, enableDecoderFallback,
                        eventHandler, eventListener, MAX_DROPPED_VIDEO_FRAME_COUNT_TO_NOTIFY, null));
                    if (sdrRequested) {
                        // Media3 maps tracks to the first renderer with full support. All other
                        // tracks (including 4K SDR on 1080p-UI TVs in native mode and DV P5) go straight to the native renderer.
                        int uhdSdrPolicy = SdrOutput.resolveUhdSdrPolicy(
                            isTvDevice(), is4kDisplayMode(), isShieldDevice(), requestUhdSdrSupersample);
                        int uhdHdrPolicy = SdrOutput.resolveUhdSdrPolicy(
                            isTvDevice(), is4kDisplayMode(), isShieldDevice(), requestUhdHdrSupersample);
                        sdrOutput = new SdrOutput(context, allowedVideoJoiningTimeMs, requestGamut, tone, uhdSdrPolicy, uhdHdrPolicy, hdrPaths);
                        out.add(i, new DvFallbackVideoRenderer(
                            context, getCodecAdapterFactory(), mediaCodecSelector,
                            allowedVideoJoiningTimeMs, enableDecoderFallback,
                            eventHandler, eventListener, MAX_DROPPED_VIDEO_FRAME_COUNT_TO_NOTIFY, sdrOutput));
                    }
                    break;
                }
            }
        }
        @Override protected void buildAudioRenderers(
            android.content.Context context,
            int extensionRendererMode,
            androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
            boolean enableDecoderFallback,
            androidx.media3.exoplayer.audio.AudioSink audioSink,
            Handler eventHandler,
            androidx.media3.exoplayer.audio.AudioRendererEventListener eventListener,
            ArrayList<androidx.media3.exoplayer.Renderer> out) {
            if (useObjectAudio()) {
                ObjectAudioRenderer obj = new ObjectAudioRenderer(
                    context, eventHandler, eventListener, audioSink, audioStage, headphoneBass, auraAtmos);
                activeObjectRenderer = obj;
                out.add(obj);
            } else {
                activeObjectRenderer = null;
            }
            super.buildAudioRenderers(
                context, extensionRendererMode, mediaCodecSelector, enableDecoderFallback,
                audioSink, eventHandler, eventListener, out);
        }
        @Override protected androidx.media3.exoplayer.audio.AudioSink buildAudioSink(android.content.Context c, boolean floatOut, boolean params) {
            final android.content.Context ctx = c.getApplicationContext();
            AudioRouter.Profile prof = AudioRouter.getCached(ctx);
            boolean stereo = "stereo".equals(audioMode) || (forcePcmDecode && prof.maxChannels <= 2);
            boolean needStereoDownmix = prof.isHeadphones || stereo || useObjectAudio();
            // fork: zero-arg Builder() avoids registering AudioCapabilitiesReceiver(c), which otherwise overwrites DEFAULT_AUDIO_CAPABILITIES with HDMI surround
            androidx.media3.exoplayer.audio.DefaultAudioSink.Builder builder = needStereoDownmix
                ? new androidx.media3.exoplayer.audio.DefaultAudioSink.Builder()
                    .setAudioCapabilities(androidx.media3.exoplayer.audio.AudioCapabilities.DEFAULT_AUDIO_CAPABILITIES)
                    .setAudioProcessors(new androidx.media3.common.audio.AudioProcessor[] {
                        surround = new SurroundProcessor(() -> surroundArmed, Player.this::loadSurroundKernels, surroundSettings),
                        new SafeStereoDownmixer(ctx, stereo) })
                : new androidx.media3.exoplayer.audio.DefaultAudioSink.Builder(c);
            androidx.media3.exoplayer.audio.AudioSink sink = builder
                .setEnableFloatOutput(floatOut && !needStereoDownmix)
                .setEnableAudioTrackPlaybackParams(params)
                .setAudioTrackProvider((config, attrs, sessionId) -> {
                    android.media.AudioTrack track = androidx.media3.exoplayer.audio.DefaultAudioSink
                            .AudioTrackProvider.DEFAULT.getAudioTrack(config, attrs, sessionId);
                    audioTrack = new java.lang.ref.WeakReference<>(track);
                    return track;
                }).build();
            return new androidx.media3.exoplayer.audio.ForwardingAudioSink(sink) {
                private int curPcmEnc = C.ENCODING_INVALID;
                private int curChannels = 2;
                private boolean curIsRaw = false;
                @Override public void configure(Format inputFormat, int specifiedBufferSize, int[] outputChannels) throws ConfigurationException {
                    if (inputFormat != null) {
                        curIsRaw = MimeTypes.AUDIO_RAW.equals(inputFormat.sampleMimeType);
                        curPcmEnc = inputFormat.pcmEncoding;
                        curChannels = Math.max(1, inputFormat.channelCount);
                        vadPassthrough = !curIsRaw;
                    }
                    super.configure(inputFormat, specifiedBufferSize, outputChannels);
                }
                @Override public boolean handleBuffer(java.nio.ByteBuffer buffer, long presentationTimeUs, int encodedAccessUnitCount) throws InitializationException, WriteException {
                    if (curIsRaw) vadTapPcm(buffer, presentationTimeUs, curPcmEnc, curChannels);
                    return super.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount);
                }
                @Override public boolean supportsFormat(Format format) {
                    if (format != null && !MimeTypes.AUDIO_RAW.equals(format.sampleMimeType) && pcmOnly()) return false;
                    return super.supportsFormat(format);
                }
                @Override public int getFormatSupport(Format format) {
                    if (format != null && !MimeTypes.AUDIO_RAW.equals(format.sampleMimeType) && pcmOnly()) return androidx.media3.exoplayer.audio.AudioSink.SINK_FORMAT_UNSUPPORTED;
                    return super.getFormatSupport(format);
                }
                @Override public androidx.media3.exoplayer.audio.AudioOffloadSupport getFormatOffloadSupport(Format format) {
                    if (pcmOnly()) return androidx.media3.exoplayer.audio.AudioOffloadSupport.DEFAULT_UNSUPPORTED;
                    return super.getFormatOffloadSupport(format);
                }
                @Override public long getCurrentPositionUs(boolean sourceEnded) {
                    long p = super.getCurrentPositionUs(sourceEnded);
                    if (p == androidx.media3.exoplayer.audio.AudioSink.CURRENT_POSITION_NOT_SET) return p;
                    ObjectAudioRenderer obj = activeObjectRenderer;
                    long objSyncUs = (obj != null && obj.isActive())
                        ? ObjectAudioRenderer.defaultSyncOffsetUs(isShieldDevice(), AudioRouter.getCached(ctx).routeKind)
                        : 0L;
                    return Math.max(0L, p + audioOffsetUs + objSyncUs);
                }
            };
        }
    }

    private final Runnable pipChanged;

    Player(Activity act, FrameLayout root, Runnable pipChanged) {
        this.act = act;
        this.root = root;
        this.pipChanged = pipChanged;
    }

    // Called on the activity thread. Audio-only streams and paused or ended
    // playback must not leave an automatic video window behind on Home.
    private volatile int lastKnownW = 16, lastKnownH = 9;
    androidx.media3.common.VideoSize playingVideo() {
        if (exo == null || !exo.isPlaying() || suspended) return null;
        androidx.media3.common.VideoSize size = exo.getVideoSize();
        if (size.width > 0 && size.height > 0) {
            lastKnownW = size.width;
            lastKnownH = size.height;
            return size;
        }
        // Experimental SDR uses a custom VideoSink where ExoPlayer's reported VideoSize can lag behind Format.
        Format vf = exo.getVideoFormat();
        if (vf != null && vf.width > 0 && vf.height > 0) {
            lastKnownW = vf.width;
            lastKnownH = vf.height;
            return new androidx.media3.common.VideoSize(vf.width, vf.height);
        }
        // If a video track is active without announced dimensions yet, fall back to last known aspect so VOD PiP still arms.
        try {
            for (Tracks.Group g : exo.getCurrentTracks().getGroups()) {
                if (g.getType() == C.TRACK_TYPE_VIDEO && g.isSelected()) {
                    return new androidx.media3.common.VideoSize(lastKnownW > 0 ? lastKnownW : 16, lastKnownH > 0 ? lastKnownH : 9);
                }
            }
        } catch (Throwable ignored) {}
        return null;
    }
    androidx.media3.common.VideoSize lastVideoSize() {
        androidx.media3.common.VideoSize live = playingVideo();
        if (live != null) return live;
        if (exo != null) {
            androidx.media3.common.VideoSize size = exo.getVideoSize();
            if (size.width > 0 && size.height > 0) return size;
            Format vf = exo.getVideoFormat();
            if (vf != null && vf.width > 0 && vf.height > 0) return new androidx.media3.common.VideoSize(vf.width, vf.height);
        }
        return new androidx.media3.common.VideoSize(lastKnownW > 0 ? lastKnownW : 16, lastKnownH > 0 ? lastKnownH : 9);
    }
    boolean isActivelyPlaying() {
        return exo != null && exo.isPlaying() && !suspended;
    }
    boolean isSdrActive() {
        return sdrRequested && sdrOutput != null && sdrOutput.configured;
    }
    private static final AudioAttributes MEDIA_ATTRS = new AudioAttributes.Builder()
        .setUsage(C.USAGE_MEDIA)
        .setContentType(C.AUDIO_CONTENT_TYPE_MOVIE)
        .build();
    private String currentUa = UA;
    String currentUserAgent() { return currentUa != null && !currentUa.isEmpty() ? currentUa : UA; }

    /* 4K first only where it can be shown and decoded: a 4K mode on the screen and a decoder for HEVC 2160p at 50
       frames a second (a Fire TV Stick on an HD TV, or an older box, gets the FHD version of a channel first) */
    static boolean canUhd(Activity a) {
        try {
            if (android.os.Build.VERSION.SDK_INT < 23) return false;
            boolean panel = false;
            android.view.Display d = a.getWindowManager().getDefaultDisplay();
            for (android.view.Display.Mode m : d.getSupportedModes()) if (Math.max(m.getPhysicalWidth(), m.getPhysicalHeight()) >= 3840) panel = true;
            if (!panel) return false;
            for (android.media.MediaCodecInfo i : new android.media.MediaCodecList(android.media.MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
                if (i.isEncoder()) continue;
                for (String t : i.getSupportedTypes()) {
                    if (!"video/hevc".equalsIgnoreCase(t)) continue;
                    android.media.MediaCodecInfo.VideoCapabilities v = i.getCapabilitiesForType(t).getVideoCapabilities();
                    if (v != null && v.areSizeAndRateSupported(3840, 2160, 50)) return true;
                }
            }
        } catch (Exception e) { /* unknown: FHD first */ }
        return false;
    }

    void attach(WebView web) {
        this.web = web;
        view = new PlayerView(act);
        view.setUseController(false);
        view.setShutterBackgroundColor(Color.BLACK);
        view.setKeepContentOnPlayerReset(false);
        view.setFocusable(false);
        if (view.getSubtitleView() != null) view.getSubtitleView().setVisibility(View.GONE);   // the app draws them
        view.setResizeMode(AspectRatioFrameLayout.RESIZE_MODE_FIT);
        view.setVisibility(View.GONE);
        root.addView(view, 0, new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));
    }

    private void ensure() {
        if (exo != null) return;
        AudioRouter.Profile prof = AudioRouter.getCached(act);
        lastIsHeadphones = prof.isHeadphones;
        lastRouteKind = prof.routeKind;
        engineUsedObjects = useObjectAudio();
        // PCM/stereo users also need a positive bitstream check before comparing.
        engineProbesAtmos = engineUsedObjects || (!isLiveStream && prof.isHeadphones
                && ObjectAudioRenderer.isAvailable(act));
        objUnderrunBase = -1;
        objUnderrunWindowStart = 0L;
        audioTrack.clear();
        surround = null;
        refreshSurround();
        if (audioListener == null) {
            audioListener = AudioRouter.registerListener(act, () -> ui.post(this::onAudioRouteChanged));
        }
        selector = new VideoSelector(act);
        // A phone would rather start a stereo track than one with more channels than it has speakers
        if (surroundArmed) selector.setParameters(selector.buildUponParameters().setConstrainAudioChannelCountToDeviceCapabilities(false));
        // IPTV MPEG-TS streams: keyframes not always marked, access units to be found
        DefaultExtractorsFactory ex = new DefaultExtractorsFactory()
            .setTsExtractorFlags(DefaultTsPayloadReaderFactory.FLAG_ALLOW_NON_IDR_KEYFRAMES | DefaultTsPayloadReaderFactory.FLAG_DETECT_ACCESS_UNITS);
        http = new DefaultHttpDataSource.Factory()
            .setUserAgent(currentUserAgent()).setAllowCrossProtocolRedirects(true).setConnectTimeoutMs(15000).setReadTimeoutMs(20000);
        /* The video kept ahead: ExoPlayer's own limit is about 140 MB, taken from what the app may use. On a device with
           little memory (a Fire TV Stick lets an app use 256 MB or less) that alone, with a guide or a playlist, was
           enough to close the app: a quarter of what the app may use instead, 16 to 128 MB (about 20 s of 4K at 256 MB). */
        android.app.ActivityManager am = (android.app.ActivityManager) act.getSystemService(android.content.Context.ACTIVITY_SERVICE);
        long heapMb = am != null ? am.getLargeMemoryClass() : 256;
        long totalMb = 0;
        if (am != null) {
            android.app.ActivityManager.MemoryInfo mi = new android.app.ActivityManager.MemoryInfo();
            am.getMemoryInfo(mi);
            totalMb = mi.totalMem >> 20;
        }
        boolean highRam = !Crash.small(act) && totalMb >= 3000;
        boolean midRam = !Crash.small(act) && totalMb > 0 && totalMb < 2400;
        long maxBuf = Crash.small(act) ? (32L << 20) : (highRam ? (200L << 20) : (midRam ? (64L << 20) : (128L << 20)));
        long heapShare = highRam ? ((heapMb << 20) / 3) : ((heapMb << 20) / 4);
        int bufferBytes = (int) Math.max(16L << 20, Math.min(maxBuf, heapShare));
        DefaultLoadControl load = new DefaultLoadControl.Builder()
            .setBufferDurationsMs(15000, 50000, 1000, 2500)
            .setTargetBufferBytes(bufferBytes).build();
        meter = new DefaultBandwidthMeter.Builder(act).build();
        exo = new ExoPlayer.Builder(act, new SyncedRenderers(act).setEnableDecoderFallback(true).setExtensionRendererMode(DefaultRenderersFactory.EXTENSION_RENDERER_MODE_ON))
            // Only the main player owns audio focus. Multiview tiles are silent.
            .setAudioAttributes(MEDIA_ATTRS, !suspended)
            .setTrackSelector(selector)
            .setBandwidthMeter(meter)
            .setMediaSourceFactory(new DefaultMediaSourceFactory(http, engineProbesAtmos ? new AtmosTracks(ex) : ex))
            .setLoadControl(load)
            .build();
        applyExoAfrStrategy();
        final VideoSelector owner = selector;
        exo.addAnalyticsListener(new androidx.media3.exoplayer.analytics.AnalyticsListener() {
            @Override public void onAudioPositionAdvancing(EventTime time, long startMs) {
                traceAudio("advancing");
            }
            @Override public void onAudioDecoderInitialized(EventTime time, String name, long startMs, long durationMs) {
                VodTrace.log("AUDIO", "decoder=" + name);
            }
            @Override public void onAudioSinkError(EventTime time, Exception error) {
                VodTrace.log("AUDIO", "sink_error=" + error.getClass().getSimpleName());
                traceAudio("sink_error");
            }
            @Override public void onVideoDecoderInitialized(EventTime eventTime, String decoderName, long initializedTimestampMs, long initializationDurationMs) {
                activeVideoDecoder = decoderName != null ? decoderName : "";
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms vdec=" + activeVideoDecoder + " initMs=" + initializationDurationMs + " dvP7Fallback=" + dvP7Fallback);
            }
            @Override public void onVideoInputFormatChanged(EventTime eventTime, Format format, androidx.media3.exoplayer.DecoderReuseEvaluation decoderReuseEvaluation) {
                if (owner != selector) return;
                if (sdrRequested && sdrOutput != null) {
                    HdrEvidence e = sdrOutput.evidence.get(format);
                    boolean eligible = sdrOutput.accepts(format);
                    bypassReason = eligible ? "renderer unavailable" : sdrOutput.skipReason(format, e);
                    VodTrace.log("SDR", "decision=" + (e.convert ? "convert" : eligible ? "enhance" : "native")
                        + " reason=" + (eligible ? e.reason : bypassReason) + " csdCount=" + format.initializationData.size());
                }
                if (format != null && format.width > 0 && format.height > 0) {
                    updateVideoAspect(owner, format.width, format.height, format.pixelWidthHeightRatio, format.rotationDegrees);
                }
                selectBufferSize(format);
                applySurfaceAfr();
                pipChanged.run();
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms videoInputFmt " + formatSummary(format));
            }
            @Override public void onVideoSizeChanged(EventTime eventTime, androidx.media3.common.VideoSize videoSize) {
                if (videoSize.width > 0 && videoSize.height > 0) {
                    updateVideoAspect(owner, videoSize.width, videoSize.height, videoSize.pixelWidthHeightRatio, 0);
                }
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms videoSize " + videoSize.width + "x" + videoSize.height + " ratio=" + String.format(java.util.Locale.US, "%.3f", videoSize.pixelWidthHeightRatio));
            }
            @Override public void onRenderedFirstFrame(EventTime eventTime, Object output, long renderTimeMs) {
                if (owner != selector) return;
                sdrFirstFrame = true;
                applyContentAspectRatio();
                pipChanged.run();
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms first_frame vdec=" + activeVideoDecoder + (sdrRequested ? " output=" + sdrStatus() : "") + " display=" + displayBrief());
            }
            @Override public void onVideoCodecError(EventTime eventTime, Exception videoCodecError) {
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms videoCodecError "
                    + (videoCodecError != null ? (videoCodecError.getClass().getSimpleName() + ": " + VodTrace.sanitize(videoCodecError.getMessage())) : "null"));
            }
            @Override public void onVideoDisabled(EventTime eventTime, DecoderCounters decoderCounters) {
                activeVideoDecoder = "";
            }
        });
        view.setPlayer(exo);
        applyContentAspectRatio();
        exo.addListener(new androidx.media3.common.Player.Listener() {
            @Override public void onEvents(androidx.media3.common.Player source, androidx.media3.common.Player.Events events) {
                if (source == exo && events.containsAny(androidx.media3.common.Player.EVENT_IS_PLAYING_CHANGED,
                        androidx.media3.common.Player.EVENT_VIDEO_SIZE_CHANGED)) pipChanged.run();
            }
            @Override public void onPlayWhenReadyChanged(boolean play, int reason) {
                if (!play && reason == androidx.media3.common.Player.PLAY_WHEN_READY_CHANGE_REASON_AUDIO_FOCUS_LOSS) {
                    if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
                    wantPlay = false;
                    event("focuslost", null);
                }
            }
            @Override public void onPlaybackSuppressionReasonChanged(int reason) {
                if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
                event("focussuppressed", reason == androidx.media3.common.Player.PLAYBACK_SUPPRESSION_REASON_TRANSIENT_AUDIO_FOCUS_LOSS ? "true" : "false");
            }
            @Override public void onPlaybackStateChanged(int s) {
                if (s == androidx.media3.common.Player.STATE_BUFFERING) {
                    if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
                    readStats();
                    event("buffering", "true");
                } else if (s == androidx.media3.common.Player.STATE_READY) {
                    if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
                    durationMs = exo.isCurrentMediaItemLive() || exo.getDuration() == C.TIME_UNSET ? 0 : exo.getDuration();
                    readTracks();
                    applySurfaceAfr();
                    applyContentAspectRatio();
                    pipChanged.run();
                    if (!prepared) {
                        prepared = true;
                        readyMonoMs = android.os.SystemClock.elapsedRealtime();
                        VodTrace.log("EXO", "t+" + elapsedMs() + "ms ready vdec=" + activeVideoDecoder + " display=" + displayBrief());
                        applyPlayback();
                        event("prepared", null);
                    }
                    event("buffering", "false");
                } else if (s == androidx.media3.common.Player.STATE_ENDED) event("ended", null);
            }
            @Override public void onPlayerError(PlaybackException e) {
                // Automatic passthrough -> in-app PCM decode fallback (e.g. Atmos/DTS-HD over eARC failing to init AudioTrack)
                String codeName = e != null ? e.getErrorCodeName() : "";
                String causeStr = e != null && e.getCause() != null
                    ? (e.getCause().getClass().getSimpleName() + ": " + VodTrace.sanitize(e.getCause().getMessage()))
                    : "none";
                VodTrace.log("EXO", "t+" + elapsedMs() + "ms playerError code=" + codeName + " cause=" + causeStr + " forcePcm=" + forcePcmDecode);
                if (sdrRequested && codeName.contains("VIDEO_FRAME_PROCESS")) {
                    Throwable cause = e;
                    for (int i = 0; cause != null && i < 8; i++, cause = cause.getCause()) {
                        String detail = cause.getMessage();
                        if (detail != null && detail.contains("EXT_YUV_target")) {
                            VodTrace.log("SDR", "missing GL_EXT_YUV_target");
                            event("error", JSONObject.quote("SDR_NO_YUV_TARGET"));
                            return;
                        }
                        if (detail != null) VodTrace.log("SDR", cause.getClass().getSimpleName() + " " + VodTrace.sanitize(detail));
                    }
                }
                boolean isRendererErr = false;
                String errRendererName = null;
                String errRendererMime = null;
                if (e instanceof androidx.media3.exoplayer.ExoPlaybackException) {
                    androidx.media3.exoplayer.ExoPlaybackException exoErr = (androidx.media3.exoplayer.ExoPlaybackException) e;
                    isRendererErr = exoErr.type == androidx.media3.exoplayer.ExoPlaybackException.TYPE_RENDERER;
                    errRendererName = exoErr.rendererName;
                    errRendererMime = exoErr.rendererFormat != null ? exoErr.rendererFormat.sampleMimeType : null;
                }
                boolean objDecodeErr = isObjectAudioFallbackError(
                    engineUsedObjects, forcePcmDecode, codeName, isRendererErr, errRendererName, errRendererMime);
                if (!forcePcmDecode && url != null && exo != null && (codeName.contains("AUDIO_TRACK") || objDecodeErr)) {
                    forcePcmDecode = true;
                    if ("AuraObjectAudio".equals(errRendererName)) {
                        ObjectAudioRenderer failed = activeObjectRenderer;
                        objectFailed(failed == null || failed.failure().isEmpty() ? "renderer_error" : failed.failure());
                    }
                    AudioRouter.Profile prof = AudioRouter.getCached(act);
                    // Rebuild sink/renderers cleanly (drops object renderer or adds SafeStereoDownmixer)
                    if (objDecodeErr || (!prof.isHeadphones && prof.maxChannels <= 2)) { rebuildHere(); return; }
                    long resumePos = exo.isCurrentMediaItemLive() ? 0L : Math.max(0L, exo.getCurrentPosition());
                    if (resumePos > 0L) exo.setMediaItem(mediaItem(url), resumePos);
                    else exo.setMediaItem(mediaItem(url));
                    applyPlayback();
                    exo.prepare();
                    return;
                }
                // A Dolby Vision decoder that will not start on Profile 7: once more with the HDR10 base layer
                if (!sdrFirstFrame && url != null && exo != null && e instanceof androidx.media3.exoplayer.ExoPlaybackException
                        && (e.errorCode == PlaybackException.ERROR_CODE_DECODER_INIT_FAILED
                            || e.errorCode == PlaybackException.ERROR_CODE_DECODING_FORMAT_UNSUPPORTED
                            || e.errorCode == PlaybackException.ERROR_CODE_DECODING_FORMAT_EXCEEDS_CAPABILITIES)) {
                    Format failed = ((androidx.media3.exoplayer.ExoPlaybackException) e).rendererFormat;
                    if (isDvProfile7(failed) && !usesP7BaseLayer(failed)) {
                        dvP7Failed = true;
                        VodTrace.log("EXO", "t+" + elapsedMs() + "ms native P7 failed; retry with HDR10 base layer");
                        applyPlayback();
                        exo.prepare();   // the same item, where it was
                        return;
                    }
                }
                // The ordinary decoder failed too: a fault of the sound alone, which another audio track may not have
                if (isRendererErr && codeName.contains("DECOD") && errRendererMime != null && errRendererMime.startsWith("audio/")) {
                    event("error", JSONObject.quote("AUDIO_DECODER_FAILED"));
                    return;
                }
                event("error", JSONObject.quote(codeName + (e != null && e.getCause() != null ? " " + e.getCause().getClass().getSimpleName() : "")));
            }
            @Override public void onSurfaceSizeChanged(int width, int height) {
                if (sdrRequested) {
                    VodTrace.log("SDR", "surface_changed=" + width + "x" + height
                        + " fixed=" + fixedUhd + " holder=" + bufferSize()
                        + " wcgApplied=" + wcgWinApplied);
                }
            }
            @Override public void onTracksChanged(Tracks t) {
                restoreTracks(t);
                ui.post(Player.this::refreshSurround);   // after the tracks are read
                readTracks();
                if (sdrRequested) {
                    for (Tracks.Group group : t.getGroups()) {
                        if (group.getType() != C.TRACK_TYPE_VIDEO) continue;
                        for (int k = 0; k < group.length; k++) {
                            if (group.isTrackSelected(k)) {
                                selectBufferSize(group.getTrackFormat(k));
                                return;
                            }
                        }
                    }
                }
            }
            @Override public void onCues(CueGroup g) {
                StringBuilder b = new StringBuilder();
                for (Cue c : g.cues) if (c.text != null) { if (b.length() > 0) b.append("\n"); b.append(c.text); }
                event("subtitle", JSONObject.quote(b.toString()));
            }
            @Override public void onPositionDiscontinuity(androidx.media3.common.Player.PositionInfo a, androidx.media3.common.Player.PositionInfo b, int reason) {
                if (reason == androidx.media3.common.Player.DISCONTINUITY_REASON_SEEK && pendingSeek != 0) { event("seeked", String.valueOf(pendingSeek)); pendingSeek = 0; }
            }
        });
        ui.post(ticker);
    }

    /* The page hears the time twice a second while it plays.
       A picture that stays still while the sound goes on (a 4K stream a Fire TV Stick cannot keep up with: every
       frame comes too late and is dropped) is told to the page once, after 5 s: it takes a lower quality. */
    private int lastRendered = -1;
    private long lastFrameAt = 0;
    private boolean stallSaid = false;
    private final Runnable ticker = new Runnable() {
        @Override public void run() {
            if (exo != null) {
                positionMs = exo.getCurrentPosition();
                if (exo.isPlaying() && sdrOutput != null && sdrOutput.configured && !sdrFirstFrame) {
                    // Do not let audio timestamps mark a black GL output as successful video.
                    if (lastFrameAt == 0) lastFrameAt = android.os.SystemClock.elapsedRealtime();
                    else if (!stallSaid && android.os.SystemClock.elapsedRealtime() - lastFrameAt > 6000) {
                        stallSaid = true;
                        event("error", JSONObject.quote("SDR_NO_FRAME"));
                    }
                } else if (exo.isPlaying()) {
                    SdrOutput graph = sdrOutput;
                    if (graph != null && graph.configured && graph.usesRgb() && sdrFirstFrame
                            && view != null && view.getVideoSurfaceView() instanceof android.view.SurfaceView) {
                        android.view.SurfaceView surface = (android.view.SurfaceView) view.getVideoSurfaceView();
                        long sampleAt = (long) positionMs;
                        graph.check.poll(surface, ui, sampleAt,
                            () -> graph == sdrOutput && exo != null && prepared && wantPlay && url != null
                                && exo.isPlaying() && Math.abs(exo.getCurrentPosition() - sampleAt) < 2000
                                && surface.isShown() && surface.getHolder().getSurface().isValid(),
                            () -> event("error", JSONObject.quote("SDR_BLANK_OUTPUT")));
                    }
                    // Runtime underrun guard for Automatic object rendering on borderline devices:
                    // if >= 8 new AudioTrack underruns happen within 10s after warmup with healthy buffer, fall back cleanly to PCM.
                    ObjectAudioRenderer liveObj = activeObjectRenderer;
                    SurroundProcessor surroundProc = surround;
                    boolean surroundRuns = surroundProc != null && surroundProc.isRunning();
                    if (android.os.Build.VERSION.SDK_INT >= 24 && readyMonoMs > 0L &&
                            monitorObjectAudio((liveObj != null && liveObj.isActive()) || surroundRuns, forcePcmDecode && !surroundRuns, prepared)) {
                        long nowU = android.os.SystemClock.elapsedRealtime();
                        android.media.AudioTrack tr = audioTrack.get();
                        if (nowU - readyMonoMs >= 5000L && exo.getTotalBufferedDuration() >= 4000L
                                && tr != null && tr.getState() == android.media.AudioTrack.STATE_INITIALIZED) {
                            int xruns = tr.getUnderrunCount();
                            if (objUnderrunBase < 0 || nowU - objUnderrunWindowStart > 10000L) {
                                objUnderrunBase = xruns;
                                objUnderrunWindowStart = nowU;
                            } else if (xruns - objUnderrunBase >= 8 && surroundRuns) {
                                // The ordinary mix takes over in the same sound path, for the rest of this video
                                VodTrace.log("AUDIO", "surround_perf_fallback xruns=" + (xruns - objUnderrunBase) + " windowMs=" + (nowU - objUnderrunWindowStart));
                                surroundFailure = "underruns";
                                objUnderrunBase = -1;
                                refreshSurround();
                            } else if (xruns - objUnderrunBase >= 8) {
                                VodTrace.log("AUDIO", "object_perf_fallback xruns=" + (xruns - objUnderrunBase) + " windowMs=" + (nowU - objUnderrunWindowStart));
                                forcePcmDecode = true;
                                objUnderrunBase = -1;
                                objectFailed("underruns");
                                rebuildHere();
                                return;
                            }
                        }
                    }
                    event("time", String.valueOf((long) positionMs));
                    DecoderCounters dc = exo.getVideoFormat() != null ? exo.getVideoDecoderCounters() : null;
                    if (dc != null) {
                        dc.ensureUpdated();
                        long now = android.os.SystemClock.elapsedRealtime();
                        if (dc.renderedOutputBufferCount != lastRendered || lastFrameAt == 0) { lastRendered = dc.renderedOutputBufferCount; lastFrameAt = now; }
                        else if (!stallSaid && now - lastFrameAt > 5000) { stallSaid = true; event("videostall", String.valueOf(dc.droppedBufferCount)); }
                        if (graph != null && graph.configured && sdrFirstFrame) {
                            Format vf = exo.getVideoFormat();
                            float fps = vf != null && vf.frameRate > 0f ? vf.frameRate : graph.inputFps;
                            if (fps > 0f) graph.inputFps = fps;
                            ToneSettings applied = graph.controls;
                            int gDrops = graph.graphDrops.get();
                            long bufferedMs = exo.getTotalBufferedDuration();
                            boolean healthyBuffer = bufferedMs >= 4000L;
                            boolean changed = graph.sdrSource
                                    ? graph.debandGuard.observe(now, dc.renderedOutputBufferCount, dc.droppedBufferCount,
                                        gDrops, fps, SdrOutput.DebandGuard.effects(applied),
                                        applied.sdrQuality == ToneSettings.QUALITY_AUTO, graph.activeTier, healthyBuffer)
                                    : graph.debandGuard.observeHdr(now, dc.renderedOutputBufferCount, dc.droppedBufferCount,
                                        gDrops, fps, applied.adaptive, canLowerHdrBuffer(), healthyBuffer);
                            if (changed) {
                                VodTrace.log("SDR", (graph.sdrSource ? "deband_guard" : "hdr_guard") + " state=" + graph.debandGuard.state()
                                    + " pausedMask=" + graph.debandGuard.pausedMask()
                                    + " tierCap=" + ToneSettings.qualityName(graph.debandGuard.autoTierCap())
                                    + " drops=" + dc.droppedBufferCount + " graphDrops=" + gDrops + " rendered=" + dc.renderedOutputBufferCount
                                    + " bufferedMs=" + bufferedMs);
                                if (!graph.sdrSource && canLowerHdrBuffer()
                                        && (graph.debandGuard.pausedMask() & SdrOutput.DebandGuard.HDR_BUFFER) != 0) {
                                    // This video only: open() reads the saved setting again.
                                    requestUhd = false;
                                    resetBufferSize();
                                }
                                if (!stallSaid && graph.debandGuard.consumeNativeFallback()) {
                                    stallSaid = true;
                                    VodTrace.log("SDR", "perf_fallback drops=" + dc.droppedBufferCount
                                        + " graphDrops=" + gDrops + " rendered=" + dc.renderedOutputBufferCount
                                        + " bufferedMs=" + bufferedMs);
                                    event("error", JSONObject.quote("SDR_PERF_FALLBACK"));
                                }
                            }
                        }
                    }
                }
                if (prepared && !loggedPostReadyStats && readyMonoMs > 0L
                        && android.os.SystemClock.elapsedRealtime() - readyMonoMs >= 3000L) {
                    loggedPostReadyStats = true;
                    traceAudio("stats_3s");
                    traceOutput("stats_3s");
                    nextOutputTrace = android.os.SystemClock.elapsedRealtime() + 12000L;
                    nextAudioPerfTrace = android.os.SystemClock.elapsedRealtime() + 15000L;
                    readStats();
                    VodTrace.log("EXO", "t+" + elapsedMs() + "ms stats_3s " + statsJson + " display=" + displayBrief());
                }
                if (prepared && loggedPostReadyStats && exo.isPlaying()
                        && android.os.SystemClock.elapsedRealtime() >= nextAudioPerfTrace) {
                    traceAudio("perf_15s");
                    nextAudioPerfTrace = android.os.SystemClock.elapsedRealtime() + 15000L;
                }
                if (sdrRequested && prepared && loggedPostReadyStats && exo.isPlaying()
                        && android.os.SystemClock.elapsedRealtime() >= nextOutputTrace) {
                    traceOutput("playing");
                    nextOutputTrace = android.os.SystemClock.elapsedRealtime() + 30000L;
                }
                if (System.currentTimeMillis() - statsWanted < 4000) readStats();
                if (android.os.SystemClock.elapsedRealtime() >= nextSurroundCheck) {
                    nextSurroundCheck = android.os.SystemClock.elapsedRealtime() + 2000L;
                    refreshSurround();
                }
            }
            ui.postDelayed(this, 500);
        }
    };
    private int pendingSeek = 0;

    // Bound on the UI thread after detaching the previous media. Capture before posting to WebView.
    private volatile int playbackSession;
    private void event(String name, String arg) {
        if (web == null) return;
        final int source = playbackSession;
        final String js = "window.__aplEvent&&__aplEvent('" + name + "'," + (arg != null ? arg : "null") + "," + source + ")";
        // the page of that moment: it may have been replaced in between (MainActivity.pageGone)
        ui.post(() -> { WebView w = web; if (w != null) w.evaluateJavascript(js, null); });
    }
    /* A new page after Android stopped the old one (MainActivity.pageGone); null while there is none */
    void page(WebView w) { web = w; }

    /* ---------- AVPlay's calls ---------- */
    // Call only on the UI thread. The experimental renderer owns a GL graph until release.
    private void discardPlaybackEngine() {
        ui.removeCallbacks(ticker);
        sdrOutput = null;
        activeObjectRenderer = null;
        surround = null;
        engineUsedObjects = false;
        sdrFirstFrame = false;
        lastRendered = -1;
        lastFrameAt = 0;
        stallSaid = false;
        if (view != null) view.setPlayer(null);
        if (exo != null) { exo.release(); exo = null; pipChanged.run(); }
        audioTrack.clear();
        resetBufferSize();
        resetWindowColorMode();
    }

    private void onAudioRouteChanged() {
        AudioRouter.Profile prof = AudioRouter.getCached(act);
        refreshSurround();                   // before anything else: no surround for speakers
        if (prof.isHeadphones == lastIsHeadphones && prof.routeKind.equals(lastRouteKind)
                && (!forcePcmDecode || !objectFailure.isEmpty())) return;
        forcePcmDecode = false;
        comparingObjects = requestedComparison = false;
        lastIsHeadphones = prof.isHeadphones;
        lastRouteKind = prof.routeKind;
        rebuildHere();
    }

    private void objectFailed(String reason) {
        objectFailure = reason;
        surroundBed = true;
        VodTrace.log("AUDIO", "object_fallback reason=" + reason);
    }

    private static MediaItem mediaItem(String address) {
        MediaItem.Builder b = new MediaItem.Builder().setUri(Uri.parse(address));
        String l = address.toLowerCase();
        if (l.contains(".m3u8") || l.contains("/hls/") || l.contains("format=m3u8")) b.setMimeType(MimeTypes.APPLICATION_M3U8);
        else if (l.contains(".mpd")) b.setMimeType(MimeTypes.APPLICATION_MPD);
        return b.build();
    }

    /* The same file in a new engine, at the same moment: other renderers or another output. The page is not told, so
       what it chose comes along: pause, the tracks, subtitles off, the best quality. Speed and delay live outside it. */
    private void rebuildHere() {
        if (exo == null) return;
        String resumeUrl = url;
        long resumePos = exo.isCurrentMediaItemLive() ? 0L : Math.max(0L, exo.getCurrentPosition());
        boolean resumePlay = wantPlay, wasPrepared = prepared;
        androidx.media3.common.PlaybackParameters speed = exo.getPlaybackParameters();
        androidx.media3.common.TrackSelectionParameters choices = exo.getTrackSelectionParameters();
        List<Object[]> tracks = chosenTracks(exo.getCurrentTracks(), choices);
        // Before the tracks of an earlier rebuild were known, its own list still counts
        if (tracks.isEmpty() && keepTracks != null) tracks = keepTracks;
        discardPlaybackEngine();
        if (resumeUrl == null) return;
        ensure();
        url = resumeUrl;
        prepared = wasPrepared;
        wantPlay = resumePlay;
        exo.setTrackSelectionParameters(choices.buildUpon().clearOverrides().build());
        exo.setPlaybackParameters(speed);
        keepTracks = tracks.isEmpty() ? null : tracks;
        if (resumePos > 0L) exo.setMediaItem(mediaItem(resumeUrl), resumePos);
        else exo.setMediaItem(mediaItem(resumeUrl));
        applyPlayback();
        exo.prepare();
    }

    // { type, the group's id in the file, index in the group }. The order of the groups depends on the renderers, the id does not.
    private List<Object[]> keepTracks;
    private static List<Object[]> chosenTracks(Tracks tracks, androidx.media3.common.TrackSelectionParameters choices) {
        List<Object[]> out = new ArrayList<>();
        for (Tracks.Group g : tracks.getGroups()) {
            androidx.media3.common.TrackSelectionOverride o = choices.overrides.get(g.getMediaTrackGroup());
            int index = o != null && !o.trackIndices.isEmpty() ? o.trackIndices.get(0) : -1;
            // The sound that plays is kept even when nobody chose it: other renderers could prefer another track
            if (index < 0 && g.getType() == C.TRACK_TYPE_AUDIO)
                for (int i = 0; i < g.length; i++) if (g.isTrackSelected(i)) index = i;
            if (index >= 0) out.add(new Object[]{g.getType(), g.getMediaTrackGroup().id, index});
        }
        return out;
    }
    private void restoreTracks(Tracks tracks) {
        List<Object[]> kept = keepTracks;
        if (kept == null || exo == null || tracks.getGroups().isEmpty()) return;
        keepTracks = null;
        androidx.media3.common.TrackSelectionParameters.Builder b = exo.getTrackSelectionParameters().buildUpon();
        for (Tracks.Group g : tracks.getGroups())
            for (Object[] k : kept)
                if ((Integer) k[0] == g.getType() && g.getMediaTrackGroup().id.equals(k[1]) && (Integer) k[2] < g.length
                        && (g.getType() != C.TRACK_TYPE_AUDIO || g.isTrackSupported((Integer) k[2], true)))
                    b.setOverrideForType(new TrackSelectionOverride(g.getMediaTrackGroup(), (Integer) k[2]));
        exo.setTrackSelectionParameters(b.build());
    }

    void setAfrMode(String mode) {
        String norm = "seamless".equals(mode) || "always".equals(mode) ? mode : "off";
        afrMode = norm;
        ui.post(() -> {
            applyExoAfrStrategy();
            if ("off".equals(norm)) resetSurfaceAfr();
            else applySurfaceAfr();
        });
    }

    void setDvP7Mode(String mode) {
        dvP7Fallback = "hdr10".equalsIgnoreCase(mode);
        VodTrace.log("EXO", "setDvP7Mode mode=" + mode + " dvP7Fallback=" + dvP7Fallback);
    }

    private void applyExoAfrStrategy() {
        if (exo == null) return;
        try {
            // In "always" mode disable ExoPlayer's ONLY_IF_SEAMLESS override so our explicit
            // Surface.setFrameRate(CHANGE_FRAME_RATE_ALWAYS) / preferredDisplayModeId sticks.
            int strategy = "seamless".equals(afrMode)
                ? C.VIDEO_CHANGE_FRAME_RATE_STRATEGY_ONLY_IF_SEAMLESS
                : C.VIDEO_CHANGE_FRAME_RATE_STRATEGY_OFF;
            exo.setVideoChangeFrameRateStrategy(strategy);
        } catch (Throwable ignored) {}
    }

    private boolean displayModeApplied = false;
    private void applySurfaceAfr() {
        if (exo == null || view == null || !"always".equals(afrMode)) return;
        Format v = exo.getVideoFormat();
        if (v == null || v.frameRate <= 1f) return;
        if (android.os.Build.VERSION.SDK_INT >= 31) {
            View sv = view.getVideoSurfaceView();
            if (!(sv instanceof android.view.SurfaceView)) return;
            android.view.Surface s = ((android.view.SurfaceView) sv).getHolder().getSurface();
            if (s == null || !s.isValid()) return;
            try {
                s.setFrameRate(v.frameRate, android.view.Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE,
                    android.view.Surface.CHANGE_FRAME_RATE_ALWAYS);
                afrApplied = true;
                if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
            } catch (Throwable ignored) {}
            return;
        }
        // Android 6-11 (e.g. Shield TV API 30 / Fire TV): Surface.setFrameRate cannot perform
        // non-seamless HDMI 60->23.976Hz switches; match Display.Mode at the current resolution.
        if (android.os.Build.VERSION.SDK_INT >= 23) {
            try {
                android.view.Display d = act.getWindowManager() != null ? act.getWindowManager().getDefaultDisplay() : null;
                if (d == null) return;
                android.view.Display.Mode cur = d.getMode();
                android.view.Display.Mode best = null;
                float bestErr = 0.08f;
                for (android.view.Display.Mode m : d.getSupportedModes()) {
                    if (m.getPhysicalWidth() != cur.getPhysicalWidth() || m.getPhysicalHeight() != cur.getPhysicalHeight()) continue;
                    float rr = m.getRefreshRate();
                    float err = Math.abs(rr - v.frameRate);
                    // Also allow clean 2x integer multiples (e.g. 25fps -> 50Hz, 24fps -> 48Hz)
                    float err2 = Math.abs(rr - v.frameRate * 2f) * 0.5f;
                    float e = Math.min(err, err2 + 0.01f);
                    if (e < bestErr) { bestErr = e; best = m; }
                }
                if (best != null && best.getModeId() != cur.getModeId() && act.getWindow() != null) {
                    android.view.WindowManager.LayoutParams lp = act.getWindow().getAttributes();
                    if (lp.preferredDisplayModeId != best.getModeId()) {
                        lp.preferredDisplayModeId = best.getModeId();
                        act.getWindow().setAttributes(lp);
                        displayModeApplied = true;
                        afrApplied = true;
                        if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
                    }
                }
            } catch (Throwable ignored) {}
        }
    }

    private void resetSurfaceAfr() {
        if (!afrApplied) return;
        afrApplied = false;
        if (displayModeApplied && android.os.Build.VERSION.SDK_INT >= 23) {
            displayModeApplied = false;
            try {
                if (act.getWindow() != null) {
                    android.view.WindowManager.LayoutParams lp = act.getWindow().getAttributes();
                    if (lp.preferredDisplayModeId != 0) {
                        lp.preferredDisplayModeId = 0;
                        act.getWindow().setAttributes(lp);
                    }
                }
            } catch (Throwable ignored) {}
        }
        if (view == null || android.os.Build.VERSION.SDK_INT < 30) return;
        View sv = view.getVideoSurfaceView();
        if (!(sv instanceof android.view.SurfaceView)) return;
        android.view.Surface s = ((android.view.SurfaceView) sv).getHolder().getSurface();
        if (s == null || !s.isValid()) return;
        try {
            if (android.os.Build.VERSION.SDK_INT >= 31) {
                s.setFrameRate(0f, android.view.Surface.FRAME_RATE_COMPATIBILITY_DEFAULT,
                    android.view.Surface.CHANGE_FRAME_RATE_ONLY_IF_SEAMLESS);
            } else {
                s.setFrameRate(0f, android.view.Surface.FRAME_RATE_COMPATIBILITY_DEFAULT);
            }
        } catch (Throwable ignored) {}
    }

    void open(String u, boolean requestSdr, boolean uhd, boolean wide, boolean wcgWin) {
        open(u, requestSdr, uhd, wide ? SdrWindow.GAMUT_BT2020 : SdrWindow.GAMUT_BT709, wcgWin);
    }

    void open(String u, boolean requestSdr, boolean uhd, int gamut, boolean wcgWin) {
        open(u, requestSdr, uhd, gamut, wcgWin, ToneSettings.DEFAULT);
    }

    void open(String u, boolean requestSdr, boolean uhd, int gamut, boolean wcgWin, ToneSettings settings) {
        open(u, requestSdr, uhd, gamut, wcgWin, settings, 0);
    }

    void open(String u, boolean requestSdr, boolean uhd, int gamut, boolean wcgWin, ToneSettings settings, int session) {
        open(u, requestSdr, uhd, gamut, wcgWin, settings, session, false);
    }

    void open(String u, boolean requestSdr, boolean uhd, int gamut, boolean wcgWin, ToneSettings settings, int session, boolean uhdSdrSupersample) {
        open(u, requestSdr, uhd, gamut, wcgWin, settings, session, uhdSdrSupersample, uhdSdrSupersample);
    }

    void open(String u, boolean requestSdr, boolean uhd, int gamut, boolean wcgWin, ToneSettings settings, int session,
              boolean uhdSdrSupersample, boolean uhdHdrSupersample) {
        open(u, requestSdr, uhd, gamut, wcgWin, settings, session, uhdSdrSupersample, uhdHdrSupersample, HdrPaths.NONE);
    }

    void open(String u, boolean requestSdr, boolean uhd, int gamut, boolean wcgWin, ToneSettings settings, int session,
              boolean uhdSdrSupersample, boolean uhdHdrSupersample, HdrPaths wantPaths) {
        final HdrPaths paths = requestSdr ? wantPaths.and(HdrPaths.device()) : HdrPaths.NONE;
        final int normGamut = requestSdr && (gamut == SdrWindow.GAMUT_DISPLAY_P3 || gamut == SdrWindow.GAMUT_BT2020)
                ? gamut : SdrWindow.GAMUT_BT709;
        final boolean wide = normGamut != SdrWindow.GAMUT_BT709;
        openMonoMs = android.os.SystemClock.elapsedRealtime();
        readyMonoMs = 0L;
        durationMs = 0;
        positionMs = 0;
        loggedPostReadyStats = false;
        lastLoggedDecoderKey = "";
        VodTrace.log("EXO", "t+0ms open sdrRequested=" + requestSdr
                + " req4k=" + uhd + " reqGamut=" + SdrWindow.gamutName(normGamut)
                + " reqWide=" + wide + " reqWcgWin=" + wcgWin
                + " uhdSdrSs=" + (requestSdr && uhdSdrSupersample) + " uhdHdrSs=" + (requestSdr && uhdHdrSupersample)
                + " hdrPaths=" + paths
                + " dvP7Fallback=" + dvP7Fallback + " display=" + displayBrief());
        ui.post(() -> {
            AudioRouter.Profile prof = AudioRouter.getCached(act);
            boolean nextComparison = requestedComparison && prof.isHeadphones && !requestedIsLive;
            ObjectAudioRenderer.Capability cap = ObjectAudioRenderer.probeCapability(act);
            boolean nextUseObjects = allowObjects(cap, requestedAudioMode, nextComparison, prof.isHeadphones,
                    requestedIsLive, requestSdr, false);
            boolean nextProbe = nextUseObjects || (!requestedIsLive && prof.isHeadphones && cap.librariesReady);
            // A graph retains output and stream state. Never reuse it for another title or Live TV.
            if (exo != null && (sdrRequested || requestSdr || prof.isHeadphones != lastIsHeadphones ||
                    !prof.routeKind.equals(lastRouteKind) || forcePcmDecode ||
                    !audioMode.equals(requestedAudioMode) || nextUseObjects != engineUsedObjects ||
                    nextProbe != engineProbesAtmos || comparingObjects != nextComparison)) {
                discardPlaybackEngine();
            }
            bypassReason = "";
            tone = requestSdr ? settings : ToneSettings.DEFAULT;
            if (requestSdr) VodTrace.log("SDR", "tone " + tone);
            sdrRequested = requestSdr;
            requestUhd = requestSdr && uhd;
            requestUhdSdrSupersample = requestSdr && uhdSdrSupersample;
            requestUhdHdrSupersample = requestSdr && uhdHdrSupersample;
            requestGamut = normGamut;
            hdrPaths = paths;
            requestWide = wide;
            requestWcgWin = wide && wcgWin;
            traceFrames = traceDrops = 0;
            lastCpuSampleWallMs = 0L;
            lastCpuSampleProcMs = 0L;
            nextOutputTrace = Long.MAX_VALUE;
            nextAudioPerfTrace = Long.MAX_VALUE;
            sdrFirstFrame = false;
            sdrOutput = null;
            lastVideoAspect = 0f;
            comparingObjects = nextComparison;
            audioMode = requestedAudioMode;
            if (activeObjectRenderer != null) activeObjectRenderer.setEnabled(auraAtmos);
            isLiveStream = requestedIsLive;
            forcePcmDecode = false;
            objectFailure = "";
            surroundFailure = "";
            keepTracks = null;
            trackHasObjects = false;
            ensure();
            refreshSurround();
            vadReset();
            dvP7Failed = false;
            url = u; prepared = false; wantPlay = true; durationMs = 0; positionMs = 0; lastSummary = "";
            initialStartMs = 0L;
            lastRendered = -1; lastFrameAt = 0; stallSaid = false;
            videoOverride = -1; video.clear(); videoJson = "{}"; statsJson = "{}";
            selector.setParameters(selector.buildUponParameters().setForceHighestSupportedBitrate(false).clearOverrides().setTrackTypeDisabled(C.TRACK_TYPE_TEXT, false));
            exo.stop();
            exo.clearMediaItems();
            playbackSession = session;
            applyContentAspectRatio();
            view.setVisibility(View.VISIBLE);
        });
    }
    void prepare() {
        ui.post(() -> {
            if (exo == null || url == null) return;
            long startAt = initialStartMs;
            if (startAt > 0L) exo.setMediaItem(mediaItem(url), startAt);
            else exo.setMediaItem(mediaItem(url));
            applyPlayback();
            exo.prepare();
        });
    }
    // Keep the requested state separate from visibility. A late prepare,
    // decoder retry or web callback must never restart a hidden player.
    private void applyPlayback() {
        if (exo != null) exo.setPlayWhenReady(wantPlay && !suspended);
    }
    void play() { ui.post(() -> { if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime()); wantPlay = true; applyPlayback(); }); }
    void pause() { ui.post(() -> { if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime()); wantPlay = false; applyPlayback(); }); }
    void stop() { ui.post(() -> { traceOutput("stop"); wantPlay = false; if (exo != null) exo.stop(); }); }
    void close() {
        durationMs = 0;
        positionMs = 0;
        ui.post(() -> {
            if (wantPlay || prepared) traceOutput("close");
            wantPlay = false; url = null; prepared = false;
            lastVideoAspect = 0f;
            vadReset();
            resetSurfaceAfr();
            resetBufferSize();
            resetWindowColorMode();
            if (sdrRequested) {
                discardPlaybackEngine();
                sdrRequested = false;
                requestUhd = false;
                requestGamut = SdrWindow.GAMUT_BT709;
                requestWide = false;
                requestWcgWin = false;
            } else if (exo != null) {
                exo.stop();
                exo.clearMediaItems();
            }
            if (view != null) view.setVisibility(View.GONE);
            tracksJson = "[]"; currentJson = "[]"; audio.clear(); text.clear(); video.clear(); videoJson = "{}"; statsJson = "{}";
        });
    }
    void seek(long ms, int id) { ui.post(() -> { if (exo == null) return; if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime()); pendingSeek = id; exo.seekTo(Math.max(0, ms)); positionMs = ms; }); }
    double duration() { return durationMs; }
    double position() { return positionMs; }

    /* Where the picture goes, in the page's 1920 x 1080 coordinates */
    void rect(double x, double y, double w, double h) {
        lastRect = new double[]{x, y, w, h};
        ui.post(this::placeView);
    }
    private boolean pipMode;
    void setPipMode(boolean on) {
        pipMode = on;
        if (on) resetBufferSize();
        placeView();
        // Rotation can settle after the PiP callback. Keep lastRect intact.
        if (!on) root.post(this::placeView);
    }
    private void placeView() {
        if (view == null) return;
        boolean full = lastRect[0] <= 1 && lastRect[1] <= 1 && lastRect[2] >= 1919 && lastRect[3] >= 1079;
        if (pipMode || full) {
            view.setLayoutParams(new FrameLayout.LayoutParams(
                    FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT, android.view.Gravity.CENTER));
            applyContentAspectRatio();
            return;
        }
        if (web == null) return;
        float sx = web.getWidth() > 0 ? web.getWidth() / 1920f : act.getResources().getDisplayMetrics().widthPixels / 1920f;
        float sy = web.getHeight() > 0 ? web.getHeight() / 1080f : act.getResources().getDisplayMetrics().heightPixels / 1080f;
        FrameLayout.LayoutParams p = new FrameLayout.LayoutParams(Math.round((float) lastRect[2] * sx), Math.round((float) lastRect[3] * sy));
        p.leftMargin = web.getLeft() + Math.round((float) lastRect[0] * sx);
        p.topMargin = web.getTop() + Math.round((float) lastRect[1] * sy);
        view.setLayoutParams(p);
        applyContentAspectRatio();
    }
    void method(String m) {
        // RESIZE_MODE_ZOOM keeps the SurfaceView at the video's aspect ratio scaled to cover
        // the display, so Media3's FinalShaderProgramWrapper (which applies LAYOUT_SCALE_TO_FIT
        // to the output surface in experimental SDR mode) fills the screen with no black bars.
        ui.post(() -> {
            currentResizeMode = m != null && m.contains("FULL_SCREEN")
                ? AspectRatioFrameLayout.RESIZE_MODE_ZOOM
                : AspectRatioFrameLayout.RESIZE_MODE_FIT;
            applyContentAspectRatio();
        });
    }
    private DefaultHttpDataSource.Factory http;
    void property(String key, String value) {
        if ("AURA_START_MS".equals(key)) {
            long ms = 0L;
            try { ms = Math.max(0L, Long.parseLong(value != null ? value.trim() : "0")); } catch (Throwable ignored) {}
            final long startMs = ms;
            ui.post(() -> initialStartMs = startMs);
            return;
        }
        // a server that only lets some players in (the app remembered which): its streams under the same name
        if ("USER_AGENT".equals(key)) { String ua = value == null || value.isEmpty() ? UA : value; ui.post(() -> { currentUa = ua; if (http != null) http.setUserAgent(ua); }); return; }
        // "the best quality from the start" (Samsung's ADAPTIVE_INFO STARTBITRATE=HIGHEST)
        if ("ADAPTIVE_INFO".equals(key) && value != null && value.contains("HIGHEST"))
            ui.post(() -> { if (selector != null) selector.setParameters(selector.buildUponParameters().setForceHighestSupportedBitrate(true)); });
    }

    /* ---------- tracks, in AVPlay's shape ---------- */
    private void readTracks() {
        if (exo == null) return;
        audio.clear(); text.clear(); video.clear();
        JSONArray all = new JSONArray(), cur = new JSONArray(), vids = new JSONArray();
        StringBuilder sum = new StringBuilder();
        boolean objects = false;
        boolean anyAudio = false, audioOk = false;
        String badAudio = "";
        boolean anyVideo = false, videoOk = false;
        String badVideo = "";
        try {
            List<Tracks.Group> groups = exo.getCurrentTracks().getGroups();
            for (int g = 0; g < groups.size(); g++) {
                Tracks.Group grp = groups.get(g);
                int type = grp.getType();
                if (type != C.TRACK_TYPE_AUDIO && type != C.TRACK_TYPE_TEXT && type != C.TRACK_TYPE_VIDEO) continue;
                // the log line: every track, with what this device can play
                for (int i = 0; i < grp.length; i++) {
                    Format f = grp.getTrackFormat(i);
                    boolean ok = grp.isTrackSupported(i, true);
                    if (sum.length() > 0) sum.append(", ");
                    sum.append(type == C.TRACK_TYPE_VIDEO ? "video " : type == C.TRACK_TYPE_AUDIO ? "audio " : "text ").append(describe(f));
                    if (!ok && type != C.TRACK_TYPE_TEXT) sum.append(" (not supported here)");
                    if (type == C.TRACK_TYPE_AUDIO) { anyAudio = true; if (ok) audioOk = true; else if (badAudio.isEmpty()) badAudio = shortName(f.sampleMimeType); }
                    if (type == C.TRACK_TYPE_VIDEO) {
                        anyVideo = true;
                        if (ok || grp.isTrackSelected(i)) videoOk = true;
                        else if (badVideo.isEmpty()) badVideo = shortName(f.sampleMimeType) + dvProfileTag(f);
                    }
                }
                // the qualities of the picture (a stream with several): for the Quality button
                if (type == C.TRACK_TYPE_VIDEO) for (int i = 0; i < grp.length; i++) {
                    if (!grp.isTrackSupported(i, true)) continue;
                    Format f = grp.getTrackFormat(i);
                    JSONObject q = new JSONObject();
                    q.put("index", video.size()); q.put("w", f.width); q.put("h", f.height); q.put("bitrate", f.bitrate > 0 ? f.bitrate : 0);
                    video.add(new int[]{g, i});
                    vids.put(q);
                }
                for (int i = 0; i < grp.length; i++) {
                    // A track beyond what the decoder announces (4K HEVC on a small device) can still be the
                    // one that plays: keep it when it is selected
                    if (!grp.isTrackSupported(i, true) && !grp.isTrackSelected(i) && type != C.TRACK_TYPE_TEXT) continue;
                    Format f = grp.getTrackFormat(i);
                    JSONObject extra = new JSONObject();
                    String kind; int index;
                    if (type == C.TRACK_TYPE_AUDIO) { kind = "AUDIO"; index = audio.size(); audio.add(new int[]{g, i}); }
                    else if (type == C.TRACK_TYPE_TEXT) { kind = "TEXT"; index = text.size(); text.add(new int[]{g, i}); }
                    else { kind = "VIDEO"; index = 0; }
                    extra.put("language", f.language != null ? f.language : "");
                    extra.put("fourCC", f.codecs != null && !AtmosTracks.TRUEHD_ATMOS.equals(f.codecs) ? f.codecs : (f.sampleMimeType != null ? f.sampleMimeType : ""));
                    if (type == C.TRACK_TYPE_AUDIO) {
                        extra.put("channels", f.channelCount > 0 ? String.valueOf(f.channelCount) : "");
                        if (f.bitrate > 0) extra.put("bitrate", f.bitrate);
                        if ((f.roleFlags & C.ROLE_FLAG_COMMENTARY) != 0) extra.put("commentary", true);
                        if ((f.roleFlags & C.ROLE_FLAG_DESCRIBES_VIDEO) != 0) extra.put("visual_impaired", true);
                        if (AtmosTracks.hasObjects(f)
                                || (f.label != null && f.label.toLowerCase(java.util.Locale.ROOT).contains("atmos"))) {
                            extra.put("atmos", true);
                        }
                    }
                    if (type == C.TRACK_TYPE_VIDEO) {
                        extra.put("Width", f.width); extra.put("Height", f.height);
                        extra.put("FrameRate", f.frameRate > 0 ? String.valueOf(Math.round(f.frameRate)) : "");
                        extra.put("Bit_rate", f.bitrate > 0 ? String.valueOf(f.bitrate) : "");
                    }
                    if (f.label != null) extra.put("label", f.label);
                    JSONObject t = new JSONObject();
                    t.put("index", index); t.put("type", kind); t.put("extra_info", extra.toString());
                    // The same track in another engine: this list's order depends on the decoders in the player
                    t.put("file", grp.getMediaTrackGroup().id + "/" + i);
                    if (type != C.TRACK_TYPE_VIDEO) all.put(t);
                    if (grp.isTrackSelected(i)) cur.put(t);
                    if (type == C.TRACK_TYPE_AUDIO && grp.isTrackSelected(i)) objects = AtmosTracks.hasObjects(f);
                }
            }
        } catch (Exception ignored) {}
        trackHasObjects = objects;
        tracksJson = all.toString();
        currentJson = cur.toString();
        try { JSONObject v = new JSONObject(); v.put("override", videoOverride); v.put("list", vids); videoJson = v.toString(); } catch (Exception ignored) {}
        String s = sum.toString();
        if (s.length() > 0 && !s.equals(lastSummary)) {
            lastSummary = s;
            try {
                JSONObject o = new JSONObject();
                o.put("tracks", s.length() > 600 ? s.substring(0, 600) + "…" : s);
                o.put("noAudio", anyAudio && !audioOk ? badAudio : "");
                o.put("noVideo", anyVideo && !videoOk ? badVideo : "");
                event("info", o.toString());
            } catch (Exception ignored) {}
        }
    }
    private String lastSummary = "";
    /* " P7" for a Dolby Vision track that names its profile, else "" */
    private static String dvProfileTag(Format f) {
        if (f.codecs == null) return "";
        boolean dv = MimeTypes.VIDEO_DOLBY_VISION.equals(f.sampleMimeType) || f.codecs.matches("(?i)^dv(h|a)[e1v].*");
        java.util.regex.Matcher m = java.util.regex.Pattern.compile("(?i)^(?:dv[ha][e1v]|dav1|hev1|hvc1)\\.0?(\\d{1,2})").matcher(f.codecs);
        return dv && m.find() ? " P" + m.group(1) : "";
    }
    private static String describe(Format f) {
        StringBuilder b = new StringBuilder(shortName(f.sampleMimeType));
        if (f.codecs != null) b.append(" ").append(f.codecs);
        if (f.width > 0) b.append(" ").append(f.width).append("x").append(f.height);
        if (f.channelCount > 0) b.append(" ").append(f.channelCount).append("ch");
        if (f.language != null) b.append(" ").append(f.language);
        return b.toString();
    }
    /* "audio/vnd.dts.hd" → "DTS-HD": the name people know */
    private static String shortName(String mime) {
        if (mime == null) return "?";
        switch (mime) {
            case MimeTypes.AUDIO_AC3: return "AC3";
            case MimeTypes.AUDIO_E_AC3: case MimeTypes.AUDIO_E_AC3_JOC: return "E-AC3";
            case MimeTypes.AUDIO_AC4: return "AC4";
            case MimeTypes.AUDIO_DTS: return "DTS";
            case MimeTypes.AUDIO_DTS_HD: return "DTS-HD";
            case MimeTypes.AUDIO_DTS_EXPRESS: return "DTS Express";
            case MimeTypes.AUDIO_TRUEHD: return "TrueHD";
            case MimeTypes.AUDIO_AAC: return "AAC";
            case MimeTypes.AUDIO_MPEG: return "MP3";
            case MimeTypes.AUDIO_OPUS: return "Opus";
            case MimeTypes.AUDIO_FLAC: return "FLAC";
            case MimeTypes.VIDEO_DOLBY_VISION: return "Dolby Vision";
            case MimeTypes.VIDEO_H265: return "HEVC";
            case MimeTypes.VIDEO_H264: return "H.264";
            case MimeTypes.VIDEO_AV1: return "AV1";
            case MimeTypes.VIDEO_VP9: return "VP9";
            case MimeTypes.VIDEO_MPEG2: return "MPEG-2";
            default: return mime.replaceFirst("^[a-z]+/", "");
        }
    }
    /* Stream Info (the page asks once a second while it shows it): the picture, the sound, the connection */
    private void readStats() {
        if (exo == null) return;
        try {
            JSONObject o = new JSONObject();
            Format v = exo.getVideoFormat(), a = exo.getAudioFormat();
            if (v != null) {
                o.put("w", v.width); o.put("h", v.height);
                if (v.frameRate > 0) o.put("fps", v.frameRate);
                o.put("vcodec", v.codecs != null ? v.codecs : (v.sampleMimeType != null ? v.sampleMimeType : ""));
                if (v.bitrate > 0) o.put("vbitrate", v.bitrate);
                boolean isDv = MimeTypes.VIDEO_DOLBY_VISION.equals(v.sampleMimeType) || (v.codecs != null && v.codecs.matches("(?i)^dv(h|a)[e1v].*"));
                boolean usedP7Fallback = !(sdrOutput != null && sdrOutput.configured) && isDv && usesP7BaseLayer(v)
                    && activeVideoDecoder != null && !activeVideoDecoder.isEmpty()
                    && !activeVideoDecoder.toLowerCase(java.util.Locale.US).contains("dovi");
                if (usedP7Fallback) {
                    o.put("vcodec", MimeTypes.VIDEO_H265);
                    o.put("hdr", "HDR10 (DV P7 fallback)");
                } else if (isDv) {
                    o.put("hdr", "Dolby Vision" + dvProfileTag(v));
                } else if (sdrRequested && sdrOutput != null && sdrOutput.evidence.get(v).isHdr()) {
                    o.put("hdr", sdrOutput.evidence.get(v).signal == HdrEvidence.Signal.HLG ? "HLG" : "HDR10");
                } else if (v.colorInfo != null) {
                    if (v.colorInfo.colorTransfer == C.COLOR_TRANSFER_ST2084) o.put("hdr", "HDR10");
                    else if (v.colorInfo.colorTransfer == C.COLOR_TRANSFER_HLG) o.put("hdr", "HLG");
                }
                if (sdrRequested) {
                    o.put("sdrOutput", sdrStatus());
                    if (sdrOutput != null) {
                        HdrEvidence e = sdrOutput.evidence.get(v);
                        o.put("sdrDetection", e.reason);
                        // A stable name that the page translates, and only what the shader really uses.
                        HdrSignal shown = sdrOutput.configured ? sdrOutput.signals.last() : null;
                        boolean converts = shown != null && shown.kind != HdrSignal.Kind.SDR;
                        JSONObject path = new JSONObject();
                        path.put("signal", e.signal == HdrEvidence.Signal.HLG ? "hlg" : e.signal == HdrEvidence.Signal.PQ ? "pq"
                            : e.confirmedSdr ? "sdr" : "unknown");
                        path.put("code", e.code);
                        path.put("converts", converts && sdrFirstFrame);
                        if (converts) { path.put("peak", (int) shown.peak); path.put("peakSource", shown.peakSource); }
                        o.put("hdrPath", path);
                    }
                    if (sdrOutput != null && sdrOutput.configured) {
                        SdrWindow w = sdrOutput.window;
                        String ssTag = sdrOutput.supersampled ? " (4K supersampled)" : "";
                        o.put("sdrBuffer", bufferSize() + " / " + (w.width > 0 ? w.width + "x" + w.height : "pending") + ssTag);
                        String winTag = wcgWinApplied ? " · WCG win" : "";
                        String winFmt = w.bitDepthLabel();
                        boolean addFbo = !w.isFloatSurface() && w.fboPrecisionBits >= 16;
                        String bitsTag = winFmt.isEmpty() ? "" : " · " + winFmt + (addFbo ? "/16F FBO" : "");
                        if (requestWide) {
                            o.put("sdrColor", w.wide
                                ? SdrWindow.modeLabel(w.mode) + " verified (producer only)" + bitsTag + winTag
                                : "BT.709 (" + w.reason + ")" + bitsTag + winTag);
                        } else {
                            o.put("sdrColor", "BT.709 (Rec.709 selected)" + bitsTag + winTag);
                        }
                        if (!sdrOutput.sdrSource) {
                            int hdrPaused = sdrOutput.debandGuard.pausedMask();
                            boolean fixedCurve = (hdrPaused & SdrOutput.DebandGuard.HDR_METER) != 0;
                            if ((hdrPaused & SdrOutput.DebandGuard.HDR_BUFFER) != 0) {
                                o.put("hdrGuard", "True 4K Buffer off for this video" + (fixedCurve ? " · Fixed HDR curve" : ""));
                            } else if (fixedCurve) {
                                o.put("hdrGuard", "Fixed HDR curve while recovering from dropped frames");
                            }
                        }
                        if (sdrOutput.sdrSource) {
                            int tier = sdrOutput.activeTier;
                            String req = sdrOutput.controls != null ? ToneSettings.qualityName(sdrOutput.controls.sdrQuality) : "Auto";
                            String tierText = tier > 0 ? ToneSettings.qualityName(tier) : req;
                            if ("Auto".equals(req) && tier > 0) tierText = "Auto (" + tierText + ")";
                            SdrPlan plan = sdrOutput.plan;
                            if (plan == null) o.put("sdrQuality", tierText);
                            else {
                                o.put("sdrQuality", plan.bypass ? "Off \u00b7 picture unchanged" : tierText + " \u00b7 " + plan.tierReason);
                                o.put("sdrScene", plan.sceneLabel());
                            }
                            if (w.width > 0) o.put("sdrSize", v.width + " \u00d7 " + v.height
                                + (sdrOutput.supersampled ? " \u2192 " + sdrOutput.window.inputW + " \u00d7 " + sdrOutput.window.inputH : "")
                                + " \u2192 " + w.width + " \u00d7 " + w.height);
                            // The decoder's own conversion matrix expands the range once. Nothing after it does.
                            o.put("sdrRange", v.colorInfo != null && v.colorInfo.colorRange == C.COLOR_RANGE_FULL
                                ? "Full" : "Limited, expanded once");
                            ToneSettings controls = sdrOutput.controls;
                            if (controls != null && controls.sdrBrightness > 0)
                                o.put("sdrBrightness", controls.sdrBrightness + "%");
                            String dbStatus = sdrOutput.debandGuard.statusText();
                            if (!dbStatus.isEmpty()) o.put("sdrDebandStatus", dbStatus);
                            String paused = sdrOutput.debandGuard.otherPaused();
                            if (!paused.isEmpty()) o.put("sdrPaused", paused);
                        }
                    }
                }
                if (activeVideoDecoder != null && !activeVideoDecoder.isEmpty()) o.put("vdec", activeVideoDecoder);
            }
            if (a != null) {
                audioStats(o, a);
                o.put("acodec", a.sampleMimeType != null ? a.sampleMimeType : (a.codecs != null ? a.codecs : ""));
                if (a.channelCount > 0) o.put("channels", a.channelCount);
                if (a.sampleRate > 0) o.put("rate", a.sampleRate);
                if (a.bitrate > 0) o.put("abitrate", a.bitrate);
            }
            if (meter != null) o.put("bandwidth", meter.getBitrateEstimate());
            o.put("buffered", exo.getTotalBufferedDuration() / 1000.0);
            DecoderCounters dc = exo.getVideoDecoderCounters();
            if (dc != null) { dc.ensureUpdated(); o.put("dropped", dc.droppedBufferCount); o.put("frames", dc.renderedOutputBufferCount); }
            statsJson = o.toString();
        } catch (Exception ignored) {}
    }
    String stats() {
        if (System.currentTimeMillis() - statsWanted > 4000) ui.post(this::readStats);
        statsWanted = System.currentTimeMillis();
        return statsJson;
    }
    String videoJson() { return videoJson; }
    /* One quality of the picture (index in the list), or -1: automatic again */
    void selectVideo(int index) {
        ui.post(() -> {
            if (exo == null) return;
            if (index < 0 || index >= video.size()) {
                videoOverride = -1;
                exo.setTrackSelectionParameters(exo.getTrackSelectionParameters().buildUpon().clearOverridesOfType(C.TRACK_TYPE_VIDEO).build());
            } else {
                int[] gi = video.get(index);
                Tracks.Group grp = exo.getCurrentTracks().getGroups().get(gi[0]);
                videoOverride = index;
                exo.setTrackSelectionParameters(exo.getTrackSelectionParameters().buildUpon()
                    .setOverrideForType(new TrackSelectionOverride(grp.getMediaTrackGroup(), gi[1])).build());
            }
        });
    }
    String tracksJson() { return tracksJson; }
    String currentJson() { return currentJson; }
    void select(String type, int index) {
        ui.post(() -> {
            if (exo == null) return;
            List<int[]> list = "AUDIO".equals(type) ? audio : text;
            if (index < 0 || index >= list.size()) return;
            keepTracks = null;
            int[] gi = list.get(index);
            Tracks.Group grp = exo.getCurrentTracks().getGroups().get(gi[0]);
            exo.setTrackSelectionParameters(exo.getTrackSelectionParameters().buildUpon()
                .setTrackTypeDisabled(grp.getType(), false)
                .setOverrideForType(new TrackSelectionOverride(grp.getMediaTrackGroup(), gi[1])).build());
            // Another audio track after one that could not be decoded: the player stopped on that error
            if (grp.getType() == C.TRACK_TYPE_AUDIO && url != null && exo.getPlayerError() != null) exo.prepare();
        });
    }
    void subtitles(boolean on) {
        ui.post(() -> { if (exo != null) exo.setTrackSelectionParameters(exo.getTrackSelectionParameters().buildUpon().setTrackTypeDisabled(C.TRACK_TYPE_TEXT, !on).build()); });
    }

    /* The app in the background: the picture waits (a channel starts again live when it comes back) */
    // Called on the main thread. ExoPlayer can retain focus on a short pause.
    // Give it up when the activity actually leaves the screen.
    void suspend() {
        if (suspended) return;
        if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
        if (pipMode) wantPlay = false;
        suspended = true;
        applyPlayback();
        if (exo != null) exo.setAudioAttributes(MEDIA_ATTRS, false);
    }
    void restore() {
        if (!suspended) return;
        if (sdrOutput != null) sdrOutput.debandGuard.noteDisruption(android.os.SystemClock.elapsedRealtime());
        suspended = false;
        if (exo != null) exo.setAudioAttributes(MEDIA_ATTRS, true);
        applyPlayback();
        if (wantPlay && exo != null && web != null) {
            ui.post(() -> { WebView w = web; if (w != null) w.evaluateJavascript("window.TV&&TV.osd&&TV.osd._onRestore&&TV.osd._onRestore()", null); });
        }
    }
    void release() {
        ui.removeCallbacks(ticker);
        resetSurfaceAfr();
        if (audioListener != null) {
            AudioRouter.unregisterListener(act, audioListener);
            audioListener = null;
        }
        discardPlaybackEngine();
    }
}
