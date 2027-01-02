package com.knikt.apltv;

import android.annotation.TargetApi;
import android.bluetooth.BluetoothAdapter;
import android.bluetooth.BluetoothClass;
import android.bluetooth.BluetoothDevice;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.media.AudioAttributes;
import android.media.AudioDeviceCallback;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioPlaybackConfiguration;
import android.media.AudioTrack;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;

import java.util.List;

/* Active audio output detection for ExoPlayer routing across Android TV and Fire TV.
   Determines the currently routed USAGE_MEDIA / CONTENT_TYPE_MOVIE output rather than enumerating
   all plugged-in devices (e.g. a permanently attached USB headset dongle when output is set to HDMI). */
final class AudioRouter {
    private AudioRouter() {}

    static final class Profile {
        final boolean isHeadphones;
        final String deviceName;
        final String audioSpdif;
        final int maxChannels;
        final String routeKind;

        Profile(boolean isHeadphones, String deviceName, String audioSpdif, int maxChannels) {
            this(isHeadphones, deviceName, audioSpdif, maxChannels, isHeadphones ? "other" : "speaker");
        }

        Profile(boolean isHeadphones, String deviceName, String audioSpdif, int maxChannels, String routeKind) {
            this.isHeadphones = isHeadphones;
            this.deviceName = deviceName != null ? deviceName : "Default";
            this.audioSpdif = audioSpdif != null ? audioSpdif : "";
            this.maxChannels = maxChannels;
            this.routeKind = routeKind != null ? routeKind : "other";
        }

        boolean sameRoute(Profile other) {
            if (other == null) return false;
            return isHeadphones == other.isHeadphones
                    && maxChannels == other.maxChannels
                    && audioSpdif.equals(other.audioSpdif)
                    && deviceName.equals(other.deviceName)
                    && routeKind.equals(other.routeKind);
        }
    }

    // Classifies standard Bluetooth Class-of-Device constants:
    // +1 = headphones/headset, -1 = speaker/soundbar/car/hi-fi, 0 = unknown/ambiguous.
    static int classifyBluetoothDeviceClass(int deviceClass) {
        if (deviceClass == BluetoothClass.Device.AUDIO_VIDEO_HEADPHONES
                || deviceClass == BluetoothClass.Device.AUDIO_VIDEO_WEARABLE_HEADSET
                || deviceClass == BluetoothClass.Device.AUDIO_VIDEO_HANDSFREE) {
            return 1;
        }
        if (deviceClass == BluetoothClass.Device.AUDIO_VIDEO_LOUDSPEAKER
                || deviceClass == BluetoothClass.Device.AUDIO_VIDEO_HIFI_AUDIO
                || deviceClass == BluetoothClass.Device.AUDIO_VIDEO_CAR_AUDIO
                || deviceClass == BluetoothClass.Device.AUDIO_VIDEO_PORTABLE_AUDIO) {
            return -1;
        }
        return 0;
    }

    // Fallback when Bluetooth Class-of-Device is unavailable (e.g. API 31+ without BLUETOOTH_CONNECT).
    // Uses unambiguous speaker/model keywords only — never bare brand names that also make headphones
    // (such as Marshall Major/Monitor or Sonos Ace).
    static boolean isLikelyBluetoothSpeakerName(CharSequence productName) {
        if (productName == null) return false;
        String lower = productName.toString().trim().toLowerCase(java.util.Locale.US);
        if (lower.isEmpty()) return false;
        String padded = " " + lower.replaceAll("[^a-z0-9]+", " ") + " ";
        if (padded.contains(" headphone ") || padded.contains(" headphones ")
                || padded.contains(" headset ") || padded.contains(" earbud ")
                || padded.contains(" earbuds ") || padded.contains(" earphone ")
                || padded.contains(" earphones ") || padded.contains(" airpods ")
                || padded.contains(" buds ") || padded.contains(" pods ")
                // Headphones of brands or families that are speakers otherwise
                || padded.contains(" sonos ace ") || padded.contains(" marshall major ")
                || padded.contains(" marshall monitor ") || padded.contains(" marshall motif ")
                || padded.contains(" soundlink around ear ") || padded.contains(" soundlink on ear ")) {
            return false;
        }
        String[] speakerHints = {
            " speaker ", " speakers ", " soundbar ", " sound bar ", " boombox ",
            " homepod ", " echo ", " nest audio ", " google home ",
            " sonos roam ", " sonos move ", " sonos era ", " sonos beam ", " sonos arc ",
            " sonos ray ", " sonos one ", " sonos five ",
            " marshall emberton ", " marshall acton ", " marshall stanmore ",
            " marshall woburn ", " marshall kilburn ", " marshall stockwell ",
            " marshall middleton ", " marshall willen ",
            " soundlink ", " partybox ", " megaboom ", " wonderboom ", " ue boom ",
            " jbl flip ", " jbl charge ", " jbl xtreme ", " jbl pulse ", " jbl go ", " jbl clip ",
            " srs xb", " srs xg", " nakamichi ", " subwoofer ", " avr ", " receiver ",
            " car audio ", " stereo system ", " tv "
        };
        for (String h : speakerHints) {
            if (padded.contains(h)) return true;
        }
        return false;
    }

    private static volatile Profile cached;
    private static volatile long lastProbeAt = 0L;
    private static final Object REFRESH_LOCK = new Object();

    private static Profile defaultProfile() {
        return new Profile(false, "Default", "ac3,eac3,dts", 6, "hdmi");
    }

    /** Fast non-allocating read of the last detected audio route; probes once if uninitialized. */
    static Profile getCached(Context ctx) {
        Profile p = cached;
        if (p != null) return p;
        return refresh(ctx);
    }

    /** Re-probes the active audio route and updates the shared cache. */
    static Profile refresh(Context ctx) {
        synchronized (REFRESH_LOCK) {
            Profile p = detect(ctx);
            cached = p;
            return p;
        }
    }

    /* Would Android's own spatial audio work on the two channels Aura sends to headphones? "on" only then: the feature
       switched on for this output is not enough, as most of it only takes tracks with more channels. */
    static String stereoSpatializer(Context ctx) {
        if (Build.VERSION.SDK_INT < 32) return "off";
        try {
            return Api32.takesStereo(ctx.getApplicationContext()) ? "on" : "off";
        } catch (Throwable e) {
            return "unknown";
        }
    }

    static Profile detect(Context ctx) {
        try {
            if (ctx == null) return defaultProfile();
            Context appCtx = ctx.getApplicationContext();
            if (appCtx == null) appCtx = ctx;

            AudioManager am = (AudioManager) appCtx.getSystemService(Context.AUDIO_SERVICE);
            if (am == null) return defaultProfile();

            if (Build.VERSION.SDK_INT >= 23) {
                AudioDeviceInfo activeDevice = null;
                if (Build.VERSION.SDK_INT >= 33) {
                    activeDevice = Api33.getActiveMediaDevice(am);
                }
                if (activeDevice == null) {
                    activeDevice = Api23.probeRoutedDevice();
                }
                if (activeDevice != null) {
                    Profile p = Api23.classifyDevice(appCtx, activeDevice);
                    cached = p;
                    return p;
                }
            }

            Profile p = detectLegacy(appCtx, am);
            cached = p;
            return p;
        } catch (Throwable ignored) {
            return defaultProfile();
        }
    }

    private static final class ListenerHandle {
        final Context appCtx;
        final AudioManager am;
        final Handler handler;
        final Runnable debouncedRefresh;
        Object deviceCb;
        Object playbackCb;
        BroadcastReceiver hdmiReceiver;

        ListenerHandle(Context appCtx, AudioManager am, Handler handler, Runnable debouncedRefresh) {
            this.appCtx = appCtx;
            this.am = am;
            this.handler = handler;
            this.debouncedRefresh = debouncedRefresh;
        }
    }

    private static final java.util.concurrent.ExecutorService PROBE_EXEC =
            java.util.concurrent.Executors.newSingleThreadExecutor(r -> {
                Thread t = new Thread(r, "aura-audio-route");
                t.setDaemon(true);
                return t;
            });

    static Object registerListener(Context ctx, final Runnable onChanged) {
        if (ctx == null || onChanged == null) return null;
        try {
            final Context appCtx = ctx.getApplicationContext() != null ? ctx.getApplicationContext() : ctx;
            final AudioManager am = (AudioManager) appCtx.getSystemService(Context.AUDIO_SERVICE);
            if (am == null) return null;

            final Handler handler = new Handler(Looper.getMainLooper());
            final Runnable debouncedRefresh = new Runnable() {
                @Override
                public void run() {
                    PROBE_EXEC.execute(() -> {
                        Profile prev = cached;
                        Profile next = refresh(appCtx);
                        if (prev == null || !prev.sameRoute(next)) {
                            handler.post(() -> {
                                try {
                                    onChanged.run();
                                } catch (Throwable ignored) {}
                            });
                        }
                    });
                }
            };
            final Runnable scheduleRefresh = new Runnable() {
                @Override
                public void run() {
                    handler.removeCallbacks(debouncedRefresh);
                    handler.postDelayed(debouncedRefresh, 300);
                }
            };

            ListenerHandle handle = new ListenerHandle(appCtx, am, handler, debouncedRefresh);

            if (Build.VERSION.SDK_INT >= 23) {
                handle.deviceCb = Api23.registerCallback(am, handler, scheduleRefresh);
            }
            // On API 33+, getAudioDevicesForAttributes queries the active route with zero AudioTrack allocation.
            // On API < 33, avoid probing on every playback config change (it allocates a silent PCM AudioTrack);
            // AudioDeviceCallback + ACTION_HDMI_AUDIO_PLUG already catch real hardware route changes.
            if (Build.VERSION.SDK_INT >= 33) {
                handle.playbackCb = Api26.registerPlaybackCallback(am, handler, scheduleRefresh);
            }
            try {
                BroadcastReceiver rx = new BroadcastReceiver() {
                    @Override
                    public void onReceive(Context context, Intent intent) {
                        scheduleRefresh.run();
                    }
                };
                IntentFilter filter = new IntentFilter(AudioManager.ACTION_HDMI_AUDIO_PLUG);
                if (Build.VERSION.SDK_INT >= 33) {
                    appCtx.registerReceiver(rx, filter, Context.RECEIVER_NOT_EXPORTED);
                } else {
                    appCtx.registerReceiver(rx, filter);
                }
                handle.hdmiReceiver = rx;
            } catch (Throwable ignored) {}

            return handle;
        } catch (Throwable ignored) {
            return null;
        }
    }

    static void unregisterListener(Context ctx, Object handleObj) {
        if (!(handleObj instanceof ListenerHandle)) return;
        ListenerHandle handle = (ListenerHandle) handleObj;
        try {
            handle.handler.removeCallbacks(handle.debouncedRefresh);
        } catch (Throwable ignored) {}
        if (Build.VERSION.SDK_INT >= 23 && handle.deviceCb != null) {
            try {
                Api23.unregisterCallback(handle.am, handle.deviceCb);
            } catch (Throwable ignored) {}
        }
        if (Build.VERSION.SDK_INT >= 26 && handle.playbackCb != null) {
            try {
                Api26.unregisterPlaybackCallback(handle.am, handle.playbackCb);
            } catch (Throwable ignored) {}
        }
        if (handle.hdmiReceiver != null) {
            try {
                handle.appCtx.unregisterReceiver(handle.hdmiReceiver);
            } catch (Throwable ignored) {}
        }
    }

    @SuppressWarnings("deprecation")
    private static Profile detectLegacy(Context ctx, AudioManager am) {
        if (am.isBluetoothA2dpOn()) {
            return new Profile(true, "Bluetooth Audio", "", 2, "bluetooth");
        }
        if (am.isWiredHeadsetOn()) {
            return new Profile(true, "Wired Headset", "", 2, "wired");
        }

        Intent hdmi = getHdmiPlugIntent(ctx);
        if (hdmi != null) {
            int state = hdmi.getIntExtra(AudioManager.EXTRA_AUDIO_PLUG_STATE, 0);
            if (state == 1) {
                int[] encodings = hdmi.getIntArrayExtra(AudioManager.EXTRA_ENCODINGS);
                String spdif = buildSpdifList(encodings, null);
                int maxChannels = spdif.isEmpty() ? 2 : 8;
                return new Profile(false, "HDMI", spdif, maxChannels, "hdmi");
            }
            return new Profile(false, "Speaker", "", 2, "speaker");
        }

        return defaultProfile();
    }

    private static Intent getHdmiPlugIntent(Context ctx) {
        try {
            return ctx.registerReceiver(null, new IntentFilter(AudioManager.ACTION_HDMI_AUDIO_PLUG));
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static String buildSpdifList(int[] primary, int[] secondary) {
        boolean ac3 = false;
        boolean eac3 = false;
        boolean dts = false;
        boolean dtsHd = false;
        boolean trueHd = false;

        int[][] sources = {primary, secondary};
        for (int[] encodings : sources) {
            if (encodings == null) continue;
            for (int enc : encodings) {
                if (enc == AudioFormat.ENCODING_AC3) {
                    ac3 = true;
                } else if (enc == AudioFormat.ENCODING_E_AC3 || enc == AudioFormat.ENCODING_E_AC3_JOC) {
                    eac3 = true;
                } else if (enc == AudioFormat.ENCODING_DTS) {
                    dts = true;
                } else if (enc == AudioFormat.ENCODING_DTS_HD) {
                    dtsHd = true;
                } else if (enc == AudioFormat.ENCODING_DOLBY_TRUEHD) {
                    trueHd = true;
                }
            }
        }

        StringBuilder sb = new StringBuilder();
        if (ac3) appendCodec(sb, "ac3");
        if (eac3) appendCodec(sb, "eac3");
        if (dts) appendCodec(sb, "dts");
        if (dtsHd) appendCodec(sb, "dts-hd");
        if (trueHd) appendCodec(sb, "truehd");
        return sb.toString();
    }

    private static void appendCodec(StringBuilder sb, String codec) {
        if (sb.length() > 0) sb.append(',');
        sb.append(codec);
    }

    @TargetApi(32)
    private static final class Api32 {
        static boolean takesStereo(Context ctx) {
            android.media.Spatializer s = ((AudioManager) ctx.getSystemService(Context.AUDIO_SERVICE)).getSpatializer();
            return s.isAvailable() && s.isEnabled() && s.canBeSpatialized(
                new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).build(),
                new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(48000)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build());
        }
    }

    @TargetApi(33)
    private static final class Api33 {
        static AudioDeviceInfo getActiveMediaDevice(AudioManager am) {
            try {
                AudioAttributes attrs = new AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                        .build();
                List<AudioDeviceInfo> devices = am.getAudioDevicesForAttributes(attrs);
                if (devices != null) {
                    for (AudioDeviceInfo d : devices) {
                        if (d != null) return d;
                    }
                }
            } catch (Throwable ignored) {}
            return null;
        }
    }

    @TargetApi(23)
    private static final class Api23 {
        static AudioDeviceInfo probeRoutedDevice() {
            AudioTrack track = null;
            lastProbeAt = SystemClock.elapsedRealtime();
            try {
                int minBuf = AudioTrack.getMinBufferSize(
                        48000,
                        AudioFormat.CHANNEL_OUT_STEREO,
                        AudioFormat.ENCODING_PCM_16BIT);
                if (minBuf <= 0) return null;

                int bufSize = Math.max(minBuf, 4096);
                AudioAttributes attrs = new AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                        .build();
                AudioFormat fmt = new AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(48000)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                        .build();
                track = new AudioTrack.Builder()
                        .setAudioAttributes(attrs)
                        .setAudioFormat(fmt)
                        .setTransferMode(AudioTrack.MODE_STREAM)
                        .setBufferSizeInBytes(bufSize)
                        .build();
                if (track.getState() != AudioTrack.STATE_INITIALIZED) return null;

                byte[] silence = new byte[Math.min(bufSize, 1024)];
                track.write(silence, 0, silence.length);
                track.play();

                AudioDeviceInfo routed = null;
                if (Build.VERSION.SDK_INT >= 24) {
                    routed = track.getRoutedDevice();
                }
                if (routed == null) {
                    routed = track.getPreferredDevice();
                }
                return routed;
            } catch (Throwable ignored) {
                return null;
            } finally {
                if (track != null) {
                    try {
                        if (track.getState() == AudioTrack.STATE_INITIALIZED) {
                            track.stop();
                        }
                    } catch (Throwable ignored) {}
                    try {
                        track.release();
                    } catch (Throwable ignored) {}
                }
                lastProbeAt = SystemClock.elapsedRealtime();
            }
        }

        @SuppressWarnings("deprecation")
        static Profile classifyDevice(Context ctx, AudioDeviceInfo device) {
            int type = device.getType();
            String name = deviceDisplayName(device, type);
            String kind = routeKindForType(type);

            if (isHeadphoneDevice(device, type)) {
                return new Profile(true, name, "", 2, kind);
            }
            if (type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP) {
                // Bluetooth speaker / soundbar: stereo PCM without headphone binaural processing
                return new Profile(false, name, "", 2, "bluetooth_speaker");
            }

            int[] deviceEncodings = device.getEncodings();
            int[] hdmiEncodings = null;
            if (isHdmiType(type)) {
                Intent hdmi = getHdmiPlugIntent(ctx);
                if (hdmi != null && hdmi.getIntExtra(AudioManager.EXTRA_AUDIO_PLUG_STATE, 1) == 1) {
                    hdmiEncodings = hdmi.getIntArrayExtra(AudioManager.EXTRA_ENCODINGS);
                }
            }

            String spdif = buildSpdifList(deviceEncodings, hdmiEncodings);
            int maxChannels = spdif.isEmpty() ? 2 : 8;
            return new Profile(false, name, spdif, maxChannels, kind);
        }

        private static String routeKindForType(int type) {
            if (type == AudioDeviceInfo.TYPE_USB_HEADSET
                    || type == AudioDeviceInfo.TYPE_USB_DEVICE
                    || type == AudioDeviceInfo.TYPE_USB_ACCESSORY) {
                return "usb";
            }
            if (type == AudioDeviceInfo.TYPE_WIRED_HEADSET
                    || type == AudioDeviceInfo.TYPE_WIRED_HEADPHONES) {
                return "wired";
            }
            if (type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP
                    || type == AudioDeviceInfo.TYPE_BLE_HEADSET) {
                return "bluetooth";
            }
            if (isHdmiType(type)) return "hdmi";
            if (type == AudioDeviceInfo.TYPE_BUILTIN_SPEAKER
                    || type == AudioDeviceInfo.TYPE_BLE_SPEAKER) {
                return "speaker";
            }
            return "other";
        }

        private static boolean isHeadphoneDevice(AudioDeviceInfo device, int type) {
            if (type == AudioDeviceInfo.TYPE_USB_HEADSET
                    || type == AudioDeviceInfo.TYPE_BLE_HEADSET
                    || type == AudioDeviceInfo.TYPE_WIRED_HEADSET
                    || type == AudioDeviceInfo.TYPE_WIRED_HEADPHONES) {
                return true;
            }
            if (type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP) {
                int btClassVerdict = probeBluetoothHeadphoneClass(device);
                if (btClassVerdict > 0) return true;
                if (btClassVerdict < 0) return false;
                return !isLikelyBluetoothSpeakerName(device.getProductName());
            }
            if (type == AudioDeviceInfo.TYPE_USB_DEVICE || type == AudioDeviceInfo.TYPE_USB_ACCESSORY) {
                int[] counts = device.getChannelCounts();
                if (counts != null && counts.length > 0) {
                    int maxCh = 0;
                    for (int ch : counts) if (ch > maxCh) maxCh = ch;
                    if (maxCh > 2) return false;
                }
                return true;
            }
            return false;
        }

        @SuppressWarnings("MissingPermission")
        private static int probeBluetoothHeadphoneClass(AudioDeviceInfo device) {
            try {
                BluetoothAdapter adapter = BluetoothAdapter.getDefaultAdapter();
                if (adapter == null || !adapter.isEnabled()) return 0;
                String addr = Build.VERSION.SDK_INT >= 28 ? device.getAddress() : null;
                String prod = device.getProductName() != null ? device.getProductName().toString().trim() : "";
                java.util.Set<BluetoothDevice> bonded = adapter.getBondedDevices();
                if (bonded == null) return 0;
                BluetoothDevice nameMatch = null;
                for (BluetoothDevice bd : bonded) {
                    if (bd == null) continue;
                    if (addr != null && !addr.isEmpty() && addr.equalsIgnoreCase(bd.getAddress())) {
                        BluetoothClass bc = bd.getBluetoothClass();
                        return bc != null ? classifyBluetoothDeviceClass(bc.getDeviceClass()) : 0;
                    }
                    if (!prod.isEmpty() && prod.equalsIgnoreCase(bd.getName())) {
                        nameMatch = bd;
                    }
                }
                if (nameMatch != null) {
                    BluetoothClass bc = nameMatch.getBluetoothClass();
                    return bc != null ? classifyBluetoothDeviceClass(bc.getDeviceClass()) : 0;
                }
            } catch (Throwable ignored) {}
            return 0;
        }

        private static boolean isHdmiType(int type) {
            return type == AudioDeviceInfo.TYPE_HDMI
                    || type == AudioDeviceInfo.TYPE_HDMI_ARC
                    || type == AudioDeviceInfo.TYPE_HDMI_EARC;
        }

        private static String deviceDisplayName(AudioDeviceInfo device, int type) {
            CharSequence product = device.getProductName();
            if (product != null) {
                String trimmed = product.toString().trim();
                if (!trimmed.isEmpty()) return trimmed;
            }
            switch (type) {
                case AudioDeviceInfo.TYPE_USB_HEADSET:
                case AudioDeviceInfo.TYPE_USB_DEVICE:
                case AudioDeviceInfo.TYPE_USB_ACCESSORY:
                    return "USB Headset";
                case AudioDeviceInfo.TYPE_BLUETOOTH_A2DP:
                case AudioDeviceInfo.TYPE_BLE_HEADSET:
                    return "Bluetooth Audio";
                case AudioDeviceInfo.TYPE_WIRED_HEADSET:
                case AudioDeviceInfo.TYPE_WIRED_HEADPHONES:
                    return "Wired Headphones";
                case AudioDeviceInfo.TYPE_HDMI:
                    return "HDMI";
                case AudioDeviceInfo.TYPE_HDMI_ARC:
                    return "HDMI ARC";
                case AudioDeviceInfo.TYPE_HDMI_EARC:
                    return "HDMI eARC";
                case AudioDeviceInfo.TYPE_LINE_DIGITAL:
                    return "S/PDIF";
                case AudioDeviceInfo.TYPE_BUILTIN_SPEAKER:
                    return "Speaker";
                case AudioDeviceInfo.TYPE_AUX_LINE:
                case AudioDeviceInfo.TYPE_LINE_ANALOG:
                    return "Line Out";
                default:
                    return "Audio Output";
            }
        }

        static Object registerCallback(AudioManager am, Handler handler, final Runnable onChanged) {
            AudioDeviceCallback cb = new AudioDeviceCallback() {
                @Override
                public void onAudioDevicesAdded(AudioDeviceInfo[] addedDevices) {
                    if (hasOutputDevice(addedDevices)) safeRun(onChanged);
                }

                @Override
                public void onAudioDevicesRemoved(AudioDeviceInfo[] removedDevices) {
                    if (hasOutputDevice(removedDevices)) safeRun(onChanged);
                }
            };
            am.registerAudioDeviceCallback(cb, handler);
            return cb;
        }

        static void unregisterCallback(AudioManager am, Object handle) {
            if (handle instanceof AudioDeviceCallback) {
                am.unregisterAudioDeviceCallback((AudioDeviceCallback) handle);
            }
        }

        private static boolean hasOutputDevice(AudioDeviceInfo[] devices) {
            if (devices == null) return false;
            for (AudioDeviceInfo d : devices) {
                if (d != null && d.isSink()) return true;
            }
            return false;
        }

        private static void safeRun(Runnable r) {
            try {
                r.run();
            } catch (Throwable ignored) {}
        }
    }

    @TargetApi(26)
    private static final class Api26 {
        static Object registerPlaybackCallback(AudioManager am, Handler handler, final Runnable onChanged) {
            AudioManager.AudioPlaybackCallback cb = new AudioManager.AudioPlaybackCallback() {
                @Override
                public void onPlaybackConfigChanged(List<AudioPlaybackConfiguration> configs) {
                    if (SystemClock.elapsedRealtime() - lastProbeAt < 1200L) return;
                    try {
                        onChanged.run();
                    } catch (Throwable ignored) {}
                }
            };
            am.registerAudioPlaybackCallback(cb, handler);
            return cb;
        }

        static void unregisterPlaybackCallback(AudioManager am, Object handle) {
            if (handle instanceof AudioManager.AudioPlaybackCallback) {
                am.unregisterAudioPlaybackCallback((AudioManager.AudioPlaybackCallback) handle);
            }
        }
    }
}
