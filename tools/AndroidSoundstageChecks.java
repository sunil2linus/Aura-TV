package com.knikt.apltv;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.HashMap;
import java.util.Map;

public final class AndroidSoundstageChecks {
    private static int passed = 0;

    private static void check(boolean ok, String label) {
        if (!ok) throw new AssertionError("FAIL: " + label);
        passed++;
    }

    public static void main(String[] args) {
        AndroidSoundstage.StageProfile def = AndroidSoundstage.parse(null);
        check("cinema".equals(def.preset) && def.widthPct == 50 && def.ambiencePct == 40
            && !def.sphere && !def.dryDialogue && !def.diffuseFieldEq,
            "default Cinema profile");
        check("cinema,50,40,cube".equals(AndroidSoundstage.formatSpec(def)),
            "default 4-part spec preserved");

        AndroidSoundstage.StageProfile dry = AndroidSoundstage.parse("direct");
        check(!dry.reflectionsEnabled && !dry.reverbEnabled && dry.unitScaleM == 1.0f
            && "Direct (Dry)".equals(AndroidSoundstage.displayLabel(dry)),
            "direct dry profile");

        // Distance-compensated reverb keeps effective reverb consistent across widths
        AndroidSoundstage.StageProfile n20 = AndroidSoundstage.parse("custom,30,20,cube");
        AndroidSoundstage.StageProfile w20 = AndroidSoundstage.parse("custom,80,20,sphere");
        float effN = n20.reverbLevel * Math.max(1f, Math.min(4f, n20.unitScaleM / 1.5f));
        float effW = w20.reverbLevel * Math.max(1f, Math.min(4f, w20.unitScaleM / 1.5f));
        check(Math.abs(effN - effW) < 0.01f && w20.reverbLevel < n20.reverbLevel,
            "reverb level compensates for unit_scale_m");

        AndroidSoundstage.StageProfile sweet = AndroidSoundstage.parse("custom,80,20,sphere,dry,1,virtual");
        check(sweet.dryDialogue && sweet.diffuseFieldEq && sweet.sphere
            && "custom,80,20,sphere,dry,1,virtual".equals(AndroidSoundstage.formatSpec(sweet))
            && AndroidSoundstage.displayLabel(sweet).contains("Dry Center")
            && AndroidSoundstage.displayLabel(sweet).contains("DF-EQ"),
            "extended Dry Center + DF-EQ profile");

        String yaml = AndroidSoundstage.buildYaml(sweet, 52345);
        check(yaml.contains("osc: true") && yaml.contains("osc_bind: \"127.0.0.1\"")
            && yaml.contains("osc_rx_port: 52345") && yaml.contains("diffuse_field_eq: true")
            && yaml.contains("wall_cutoff_hz: 3960") && yaml.contains("name: C,")
            && yaml.contains("spatialize: false"),
            "Omniphony v0.8.0 YAML contains loopback OSC, DF-EQ, and Dry Center placement");

        check(!yaml.contains("current_layout") && !yaml.contains("hrir_source"), "no measured room: config as before");
        AndroidSoundstage.StageProfile bbc = AndroidSoundstage.parse("cinema,50,40,cube,natural,0,brir");
        check(bbc.measuredRoom && "cinema,50,40,cube,natural,0,brir".equals(AndroidSoundstage.formatSpec(bbc)), "room spec round trip");
        String room = AndroidSoundstage.buildYaml(bbc, 52345, "/data/room.sofa");
        check(room.contains("hrir_source: brir\n") && room.contains("brir_sofa_path: \"/data/room.sofa\"")
            && room.split("coord_mode: polar").length == 15 && room.contains("name: LFE, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false"),
            "measured room config with its 14 speakers");
        check(!AndroidSoundstage.buildYaml(bbc, 52345).contains("brir"), "room chosen but not installed: virtual room");
        check(AndroidSoundstage.buildYaml(def, 52345, "/data/room.sofa").contains("hrir_source: saf\n"), "virtual room with the other installed");
        check(AndroidSoundstage.displayLabel(bbc, "/data/room.sofa").startsWith("Studio BRIR") && AndroidSoundstage.displayLabel(bbc).startsWith("Cinema"), "label names the room heard");
        byte[] src = AndroidSoundstage.encodeOscRoom(true, "/data/room.sofa");
        check((src.length & 3) == 0 && new String(src, StandardCharsets.UTF_8).contains("brir:/data/room.sofa")
            && new String(AndroidSoundstage.encodeOscRoom(false, "/data/room.sofa"), StandardCharsets.UTF_8).contains("saf"), "room switch message");

        byte[] osc = AndroidSoundstage.encodeOscOptions(sweet);
        check((osc.length & 3) == 0 && osc.length > 128, "OSC options packet 4-byte aligned");
        int nul = indexOfZero(osc, 0);
        String addr = new String(osc, 0, nul, StandardCharsets.UTF_8);
        check("/omniphony/control/options".equals(addr), "OSC address");
        int tagStart = ((nul + 1) + 3) & ~3;
        int tagNul = indexOfZero(osc, tagStart);
        String tags = new String(osc, tagStart, tagNul - tagStart, StandardCharsets.US_ASCII);
        check(tags.startsWith(",") && tags.length() == 1 + 32, "OSC has 16 key/value pairs");
        int off = ((tagNul + 1) + 3) & ~3;
        Map<String, Double> vals = new HashMap<>();
        ByteBuffer bb = ByteBuffer.wrap(osc).order(ByteOrder.BIG_ENDIAN);
        for (int i = 1; i < tags.length(); i += 2) {
            check(tags.charAt(i) == 's', "OSC key string");
            int kn = indexOfZero(osc, off);
            String k = new String(osc, off, kn - off, StandardCharsets.UTF_8);
            off = ((kn + 1) + 3) & ~3;
            double v = tags.charAt(i + 1) == 'i' ? bb.getInt(off) : bb.getFloat(off);
            off += 4;
            vals.put(k, v);
        }
        check(off == osc.length && vals.size() == 16
            && vals.get("binaural_diffuse_field_eq") == 1.0
            && vals.get("binaural_sphere_coordinates") == 1.0
            && Math.abs(vals.get("binaural_unit_scale_m") - sweet.unitScaleM) < 0.001,
            "OSC options payload decodes accurately");

        byte[] pl = AndroidSoundstage.encodeOscPlacementLayout(true);
        check((pl.length & 3) == 0 && new String(pl, 0, indexOfZero(pl, 0), StandardCharsets.UTF_8)
            .equals("/omniphony/control/placement/layout"), "OSC placement packet");

        try {
            check("127.0.0.1".equals(AndroidSoundstage.ipv4Loopback().getHostAddress()),
                "OSC loopback address is explicit IPv4 127.0.0.1");
        } catch (Exception e) {
            throw new AssertionError("ipv4Loopback failed", e);
        }
        check(AndroidSoundstage.allocateLoopbackPort() > 0, "allocateLoopbackPort succeeds");

        // Bluetooth Class-of-Device classification (hardware spec, takes priority over names)
        check(AudioRouter.classifyBluetoothDeviceClass(0x0418) == 1, "BT CoD AUDIO_VIDEO_HEADPHONES -> headphone");
        check(AudioRouter.classifyBluetoothDeviceClass(0x0404) == 1, "BT CoD AUDIO_VIDEO_WEARABLE_HEADSET -> headphone");
        check(AudioRouter.classifyBluetoothDeviceClass(0x0414) == -1, "BT CoD AUDIO_VIDEO_LOUDSPEAKER -> speaker");
        check(AudioRouter.classifyBluetoothDeviceClass(0x0428) == -1, "BT CoD AUDIO_VIDEO_HIFI_AUDIO -> speaker");
        check(AudioRouter.classifyBluetoothDeviceClass(0x0420) == -1, "BT CoD AUDIO_VIDEO_CAR_AUDIO -> speaker");
        check(AudioRouter.classifyBluetoothDeviceClass(0x0400) == 0, "BT CoD uncategorized -> fallback to name");

        // Bluetooth speaker vs headphone name fallback (never misclassify Marshall/Sonos headphones!)
        for (String hp : new String[] {
                "AKG N700NC M2", "RIG 900 MAX", "Audeze Maxwell", "WH-1000XM5",
                "Marshall Major IV", "Marshall Monitor II", "Sonos Ace", "Bose SoundLink Around-Ear II",
                "WF-1000XM5", "SteelSeries Arctis Nova 7", "INZONE H9",
                "Bose QC Ultra Headphones", "AirPods Max", "Galaxy Buds2 Pro", "Bluetooth Audio", "" }) {
            check(!AudioRouter.isLikelyBluetoothSpeakerName(hp), "headphone not rejected: " + hp);
        }
        for (String spk : new String[] {
                "JBL Charge 5", "JBL Flip 6", "Bose SoundLink Flex", "Sonos Roam", "Sonos Arc",
                "Nakamichi Shockwafe", "UE Boom 3", "Marshall Emberton", "Marshall Stanmore III",
                "Sony SRS-XB43", "Living Room Soundbar", "Bluetooth Speaker" }) {
            check(AudioRouter.isLikelyBluetoothSpeakerName(spk), "speaker rejected from binaural: " + spk);
        }

        // Hardware capability gating: Shield, budget sticks, mid-tier boxes, high-end boxes
        ObjectAudioRenderer.Capability shieldCap = ObjectAudioRenderer.evaluateHardware(true, 30, true, 4, false, 2900, true);
        check(shieldCap.objectCapable && shieldCap.combinedSdrAndObjectCapable,
            "Shield TV Pro passes both object audio and simultaneous SDR+Atmos");
        ObjectAudioRenderer.Capability stickCap = ObjectAudioRenderer.evaluateHardware(true, 30, true, 4, true, 1500, false);
        check(!stickCap.objectCapable && !stickCap.combinedSdrAndObjectCapable,
            "Low-RAM stick blocked from auto object audio");
        ObjectAudioRenderer.Capability arm32Cap = ObjectAudioRenderer.evaluateHardware(true, 30, false, 4, false, 3000, false);
        check(!arm32Cap.objectCapable, "32-bit device blocked");
        ObjectAudioRenderer.Capability dualCoreCap = ObjectAudioRenderer.evaluateHardware(true, 30, true, 2, false, 4000, false);
        check(!dualCoreCap.objectCapable, "Dual-core device blocked");
        ObjectAudioRenderer.Capability midBoxCap = ObjectAudioRenderer.evaluateHardware(true, 31, true, 4, false, 2600, false);
        check(midBoxCap.objectCapable && !midBoxCap.combinedSdrAndObjectCapable,
            "Mid-tier 4-core non-Shield allows object audio alone, defers combined SDR+Atmos");
        ObjectAudioRenderer.Capability flagshipCap = ObjectAudioRenderer.evaluateHardware(true, 34, true, 8, false, 4096, false);
        check(flagshipCap.objectCapable && flagshipCap.combinedSdrAndObjectCapable,
            "Flagship 8-core 4GiB device allows combined SDR+Atmos");
        ObjectAudioRenderer.Capability noLibsCap = ObjectAudioRenderer.evaluateHardware(false, 30, true, 4, false, 3000, true);
        check(!noLibsCap.librariesReady && !noLibsCap.objectCapable, "Missing libraries report unavailable");

        for (String mode : new String[]{"auto", "objects", "pcm"}) {
            boolean comparison = mode.equals("pcm");
            check(Player.allowObjects(shieldCap, mode, comparison, true, false, true, false), "Shield combined " + mode);
            check(!Player.allowObjects(midBoxCap, mode, comparison, true, false, true, false), "SDR budget " + mode);
            check(Player.allowObjects(midBoxCap, mode, comparison, true, false, false, false), "Audio-only budget " + mode);
            check(!Player.allowObjects(shieldCap, mode, comparison, true, false, false, true), "PCM retry " + mode);
        }
        check(!Player.allowObjects(shieldCap, "auto", true, false, false, false, false), "Comparison cannot force HDMI");
        check(!Player.allowObjects(shieldCap, "pcm", false, true, false, false, false), "PCM stays PCM");
        check(Player.allowObjects(shieldCap, "objects", false, false, false, false, false), "Explicit setting remains available");
        check(Player.monitorObjectAudio(true, false, true) && !Player.monitorObjectAudio(true, true, true)
            && !Player.monitorObjectAudio(false, false, true), "Underrun protection follows active renderer including manual mode");

        // Default sync offset stays 0ms across all routes until measured acoustically per headphone transport
        check(ObjectAudioRenderer.defaultSyncOffsetUs(true, "usb") == 0L, "Shield USB defaults to 0ms");
        check(ObjectAudioRenderer.defaultSyncOffsetUs(true, "wired") == 0L, "Shield wired defaults to 0ms");
        check(ObjectAudioRenderer.defaultSyncOffsetUs(true, "bluetooth") == 0L, "Shield Bluetooth defaults to 0ms");
        check(ObjectAudioRenderer.defaultSyncOffsetUs(true, "hdmi") == 0L, "Shield HDMI defaults to 0ms");
        check(ObjectAudioRenderer.defaultSyncOffsetUs(false, "usb") == 0L, "Non-Shield USB defaults to 0ms");

        // Fallback isolation: NEVER intercept Dolby Vision or HEVC video decoder errors
        check(!Player.isObjectAudioFallbackError(true, false, "ERROR_CODE_DECODER_INIT_FAILED", true, "DvFallbackVideoRenderer", "video/dolby-vision"),
            "DV P7 video init failure not intercepted by audio fallback");
        check(!Player.isObjectAudioFallbackError(true, false, "ERROR_CODE_DECODING_FAILED", true, "MediaCodecVideoRenderer", "video/hevc"),
            "HEVC video decode failure not intercepted by audio fallback");
        check(Player.isObjectAudioFallbackError(true, false, "ERROR_CODE_DECODING_FAILED", true, "AuraObjectAudio", "audio/truehd"),
            "AuraObjectAudio failure triggers fallback");
        check(Player.isObjectAudioFallbackError(true, false, "ERROR_CODE_DECODER_INIT_FAILED", true, "FfmpegAudioRenderer", "audio/eac3-joc"),
            "Audio decoder error triggers fallback when object engine active");
        check(!Player.isObjectAudioFallbackError(true, true, "ERROR_CODE_DECODING_FAILED", true, "AuraObjectAudio", "audio/truehd"),
            "No fallback loop when forcePcmDecode already active");
        check(!Player.isObjectAudioFallbackError(true, false, "ERROR_CODE_IO_NETWORK_CONNECTION_FAILED", false, null, null),
            "Non-renderer network error not treated as object fallback");

        System.out.println("AndroidSoundstageChecks passed (" + passed + " checks)");
    }

    private static int indexOfZero(byte[] b, int start) {
        for (int i = start; i < b.length; i++) if (b[i] == 0) return i;
        return b.length;
    }
}
