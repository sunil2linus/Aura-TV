package com.knikt.apltv;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/* Maps Aura TV's headphone Atmos Soundstage controls (preset, width, room ambience,
   geometry, dialogue focus, and diffuse-field EQ) into Omniphony v0.8.0 YAML config
   and real-time loopback OSC 1.0 messages for Android/Shield TV. Mirrors WindowsSoundstage.cs. */
final class AndroidSoundstage {
    static final String DEFAULT_SPEC = "cinema,50,40,cube";

    static final String DRY_CENTER_LAYOUT_YAML =
        "radius_m: 1.0\n" +
        "speakers:\n" +
        "  - { name: C, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n" +
        "  - { name: LFE, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n";

    static final class StageProfile {
        final String preset;
        final int widthPct;
        final int ambiencePct;
        final boolean sphere;
        final float unitScaleM;
        final boolean reflectionsEnabled;
        final float roomWidthM;
        final float roomDepthM;
        final float roomHeightM;
        final float reflectionsLevel;
        final float wallCutoffHz;
        final boolean reverbEnabled;
        final float reverbLevel;
        final float reverbRt60S;
        final float reverbPredelayMs;
        final float reverbSize;
        final float reverbRt60LowRatio;
        final float reverbRt60HighRatio;
        final boolean dryDialogue;
        final boolean diffuseFieldEq;
        final boolean measuredRoom;

        StageProfile(
                String preset, int widthPct, int ambiencePct, boolean sphere,
                float unitScaleM, boolean reflectionsEnabled,
                float roomWidthM, float roomDepthM, float roomHeightM,
                float reflectionsLevel, float wallCutoffHz,
                boolean reverbEnabled, float reverbLevel, float reverbRt60S,
                float reverbPredelayMs, float reverbSize,
                float reverbRt60LowRatio, float reverbRt60HighRatio,
                boolean dryDialogue, boolean diffuseFieldEq, boolean measuredRoom) {
            this.preset = preset;
            this.widthPct = widthPct;
            this.ambiencePct = ambiencePct;
            this.sphere = sphere;
            this.unitScaleM = unitScaleM;
            this.reflectionsEnabled = reflectionsEnabled;
            this.roomWidthM = roomWidthM;
            this.roomDepthM = roomDepthM;
            this.roomHeightM = roomHeightM;
            this.reflectionsLevel = reflectionsLevel;
            this.wallCutoffHz = wallCutoffHz;
            this.reverbEnabled = reverbEnabled;
            this.reverbLevel = reverbLevel;
            this.reverbRt60S = reverbRt60S;
            this.reverbPredelayMs = reverbPredelayMs;
            this.reverbSize = reverbSize;
            this.reverbRt60LowRatio = reverbRt60LowRatio;
            this.reverbRt60HighRatio = reverbRt60HighRatio;
            this.dryDialogue = dryDialogue;
            this.diffuseFieldEq = diffuseFieldEq;
            this.measuredRoom = measuredRoom;
        }
    }

    static final StageProfile DEFAULT = parse(DEFAULT_SPEC);

    private static final ExecutorService OSC_EXEC = Executors.newSingleThreadExecutor(r -> {
        Thread t = new Thread(r, "aura-stage-osc");
        t.setDaemon(true);
        return t;
    });

    private AndroidSoundstage() {}

    static StageProfile parse(String spec) {
        String raw = spec == null ? "" : spec.trim().toLowerCase(Locale.US);
        if (raw.isEmpty()) return fromValues("cinema", 50, 40, false, false, false, false);

        String[] parts = raw.split(",");
        if (parts.length == 1) {
            try {
                int w = clamp(Integer.parseInt(parts[0].trim()), 0, 100);
                int a = w == 0 ? 0 : clamp((int) Math.round(w * 0.75), 0, 100);
                return fromValues(w == 0 ? "direct" : "custom", w, a, false, false, false, false);
            } catch (NumberFormatException ignored) {
                return presetProfile(parts[0].trim());
            }
        }

        String preset = parts[0].trim();
        if (parts.length < 3 && ("direct".equals(preset) || "studio".equals(preset)
                || "cinema".equals(preset) || "wide".equals(preset))) {
            return presetProfile(preset);
        }

        int width = parts.length >= 2 ? parseIntOr(parts[1], 50) : 50;
        int ambience = parts.length >= 3 ? parseIntOr(parts[2], 40) : 40;
        String g = parts.length >= 4 ? parts[3].trim() : "";
        boolean sphere = "sphere".equals(g) || "high".equals(g) || "elevated".equals(g)
                || "1".equals(g) || "true".equals(g);
        String d = parts.length >= 5 ? parts[4].trim() : "";
        boolean dryDialogue = "dry".equals(d) || "center".equals(d) || "dry_center".equals(d)
                || "1".equals(d) || "true".equals(d);
        String df = parts.length >= 6 ? parts[5].trim() : "";
        boolean dfEq = "1".equals(df) || "true".equals(df) || "on".equals(df) || "dfeq".equals(df);

        int cw = clamp(width, 0, 100);
        int ca = clamp(ambience, 0, 100);
        return fromValues(matchPreset(cw, ca, sphere), cw, ca, sphere, dryDialogue, dfEq,
            parts.length >= 7 && "brir".equals(parts[6].trim()));
    }

    private static StageProfile presetProfile(String preset) {
        if ("direct".equals(preset) || "dry".equals(preset) || "off".equals(preset))
            return fromValues("direct", 0, 0, false, false, false, false);
        if ("studio".equals(preset))
            return fromValues("studio", 30, 20, false, false, false, false);
        if ("wide".equals(preset) || "imax".equals(preset) || "hall".equals(preset))
            return fromValues("wide", 80, 60, true, false, false, false);
        return fromValues("cinema", 50, 40, false, false, false, false);
    }

    private static String matchPreset(int w, int a, boolean sphere) {
        if (w == 0 && a == 0 && !sphere) return "direct";
        if (w == 30 && a == 20 && !sphere) return "studio";
        if (w == 50 && a == 40 && !sphere) return "cinema";
        if (w == 80 && a == 60 && sphere) return "wide";
        return "custom";
    }

    private static StageProfile fromValues(
            String preset, int widthPct, int ambiencePct, boolean sphere,
            boolean dryDialogue, boolean diffuseFieldEq, boolean measuredRoom) {
        int wPct = clamp(widthPct, 0, 100);
        int aPct = clamp(ambiencePct, 0, 100);
        float w = wPct / 100f;
        float a = aPct / 100f;

        float unitScale = (wPct == 0 && aPct == 0)
            ? 1.0f
            : round2(1.5f + 3.5f * Math.max(w, a * 0.5f));

        boolean reflOn = wPct > 0;
        float roomW = reflOn ? round2(4.0f + 10.0f * w) : 4.0f;
        float roomD = reflOn ? round2(5.0f + 11.0f * w) : 5.0f;
        float roomH = reflOn ? round2(2.8f + 4.2f * w) : 2.7f;
        float reflLevel = reflOn ? round3(0.10f + 0.24f * w) : 0.0f;
        float wallCutoff = reflOn ? Math.round(6200f - 2800f * w) : 6000f;

        boolean revOn = aPct > 0;
        float sendComp = Math.max(1.0f, Math.min(4.0f, unitScale / 1.5f));
        float targetEffectiveReverb = 0.05f + 0.25f * a;
        float revLevel = revOn ? round3(targetEffectiveReverb / sendComp) : 0.0f;
        float revRt60 = revOn ? round3(0.20f + 0.34f * a) : 0.35f;
        float revPredelay = revOn ? round2(12.0f + 24.0f * a) : 20.0f;
        float revSize = revOn ? round3(0.85f + 0.85f * a) : 1.0f;

        return new StageProfile(
            preset, wPct, aPct, sphere, unitScale,
            reflOn, roomW, roomD, roomH, reflLevel, wallCutoff,
            revOn, revLevel, revRt60, revPredelay, revSize, 1.35f, 0.45f,
            dryDialogue, diffuseFieldEq, measuredRoom);
    }

    static String formatSpec(StageProfile p) {
        String core = p.preset + "," + p.widthPct + "," + p.ambiencePct + "," + (p.sphere ? "sphere" : "cube");
        if (!p.dryDialogue && !p.diffuseFieldEq && !p.measuredRoom) return core;
        return core + "," + (p.dryDialogue ? "dry" : "natural") + "," + (p.diffuseFieldEq ? "1" : "0")
            + (p.measuredRoom ? ",brir" : ",virtual");
    }

    static String displayLabel(StageProfile p) { return displayLabel(p, ""); }
    static String displayLabel(StageProfile p, String roomPath) {
        if (p.measuredRoom && !roomPath.isEmpty())
            return "Studio BRIR · BBC KU100" + (p.dryDialogue ? " · Dry Center" : "");
        if (p.widthPct == 0 && p.ambiencePct == 0 && !p.sphere && !p.dryDialogue && !p.diffuseFieldEq)
            return "Direct (Dry)";
        String name = "direct".equals(p.preset) ? "Direct"
            : "studio".equals(p.preset) ? "Studio"
            : "cinema".equals(p.preset) ? "Cinema"
            : "wide".equals(p.preset) ? "Wide Theater" : "Custom";
        return name + " · " + p.widthPct + "% width · " + p.ambiencePct + "% ambience"
            + (p.sphere ? " · High Ceiling" : "")
            + (p.dryDialogue ? " · Dry Center" : "")
            + (p.diffuseFieldEq ? " · DF-EQ" : "");
    }

    // The speakers of the measured room (BBC R&D System G, 13 and LFE). Used whenever the room is installed, so that
    // the two rooms can be switched while a video plays. Same list as WindowsSoundstage.cs.
    private static final String[] ROOM_SPEAKERS = {
        "C,0,0", "FL,-30,0", "FR,30,0", "LFE,0,0", "Lw,-45,0", "Rw,45,0", "SL,-90,0", "SR,90,0", "BL,-135,0", "BR,135,0",
        "TFL,-45,40", "TFR,45,40", "TBL,-110,40", "TBR,110,40"
    };

    static String buildYaml(StageProfile p, int oscRxPort) { return buildYaml(p, oscRxPort, ""); }
    static String buildYaml(StageProfile p, int oscRxPort, String roomPath) {
        StringBuilder sb = new StringBuilder(768);
        sb.append("render:\n");
        if (oscRxPort > 0 && oscRxPort <= 65535) {
            sb.append("  osc: true\n");
            sb.append("  osc_metering: false\n");
            sb.append("  osc_bind: \"127.0.0.1\"\n");
            sb.append("  osc_rx_port: ").append(oscRxPort).append('\n');
            sb.append("  osc_port: ").append(oscRxPort).append('\n');
        }
        if (!roomPath.isEmpty()) {
            sb.append("  current_layout:\n    radius_m: 2.0\n    speakers:\n");
            for (String speaker : ROOM_SPEAKERS) {
                String[] s = speaker.split(",");
                sb.append("      - { name: ").append(s[0]).append(", coord_mode: polar, azimuth: ").append(s[1])
                    .append(", elevation: ").append(s[2]).append(", distance: 1.0, spatialize: ")
                    .append(!"LFE".equals(s[0])).append(" }\n");
            }
        }
        sb.append("  binaural:\n");
        sb.append("    output_mode: binaural\n");
        if (!roomPath.isEmpty()) {
            sb.append("    hrir_source: ").append(p.measuredRoom ? "brir" : "saf").append('\n');
            sb.append("    brir_sofa_path: \"").append(roomPath).append("\"\n");
        }
        sb.append("    unit_scale_m: ").append(fmt(p.unitScaleM)).append('\n');
        sb.append("    sphere_coordinates: ").append(p.sphere ? "true" : "false").append('\n');
        sb.append("    diffuse_field_eq: ").append(p.diffuseFieldEq ? "true" : "false").append('\n');
        sb.append("    reflections:\n");
        sb.append("      enabled: ").append(p.reflectionsEnabled ? "true" : "false").append('\n');
        sb.append("      room_width_m: ").append(fmt(p.roomWidthM)).append('\n');
        sb.append("      room_depth_m: ").append(fmt(p.roomDepthM)).append('\n');
        sb.append("      room_height_m: ").append(fmt(p.roomHeightM)).append('\n');
        sb.append("      level: ").append(fmt(p.reflectionsLevel)).append('\n');
        sb.append("      wall_cutoff_hz: ").append(fmt(p.wallCutoffHz)).append('\n');
        sb.append("    reverb:\n");
        sb.append("      enabled: ").append(p.reverbEnabled ? "true" : "false").append('\n');
        sb.append("      level: ").append(fmt(p.reverbLevel)).append('\n');
        sb.append("      rt60_s: ").append(fmt(p.reverbRt60S)).append('\n');
        sb.append("      predelay_ms: ").append(fmt(p.reverbPredelayMs)).append('\n');
        sb.append("      size: ").append(fmt(p.reverbSize)).append('\n');
        sb.append("      rt60_low_ratio: ").append(fmt(p.reverbRt60LowRatio)).append('\n');
        sb.append("      rt60_high_ratio: ").append(fmt(p.reverbRt60HighRatio)).append('\n');
        if (p.dryDialogue) {
            sb.append("  placement:\n");
            sb.append("    generic:\n");
            sb.append("      layout:\n");
            sb.append("        radius_m: 1.0\n");
            sb.append("        speakers:\n");
            sb.append("          - { name: C, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n");
            sb.append("          - { name: LFE, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n");
        }
        return sb.toString();
    }

    static InetAddress ipv4Loopback() throws Exception {
        // Explicit IPv4 127.0.0.1: on Android, InetAddress.getLoopbackAddress() can return IPv6 ::1
        // while Omniphony's osc_bind: "127.0.0.1" listens on IPv4 loopback only.
        return InetAddress.getByAddress(new byte[] { 127, 0, 0, 1 });
    }

    static int allocateLoopbackPort() {
        try {
            InetAddress lo = ipv4Loopback();
            for (int i = 0; i < 16; i++) {
                try (DatagramSocket udp = new DatagramSocket(0, lo)) {
                    int port = udp.getLocalPort();
                    try (ServerSocket tcp = new ServerSocket(port, 1, lo)) {
                        return port;
                    } catch (Throwable ignored) {}
                } catch (Throwable ignored) {}
            }
            try (DatagramSocket udp = new DatagramSocket(0, lo)) {
                return udp.getLocalPort();
            } catch (Throwable ignored) {
                return 0;
            }
        } catch (Throwable ignored) {
            return 0;
        }
    }

    static File writeStageConfig(File dir, StageProfile p, int oscRxPort, String roomPath) throws Exception {
        if (!dir.exists()) //noinspection ResultOfMethodCallIgnored
            dir.mkdirs();
        File cfg = new File(dir, "binaural-stage.yaml");
        File sidecar = new File(dir, "binaural-stage.live.yaml");
        File tmp = new File(dir, "binaural-stage.yaml.tmp");
        if (sidecar.exists()) //noinspection ResultOfMethodCallIgnored
            sidecar.delete();
        byte[] bytes = buildYaml(p, oscRxPort, roomPath).getBytes(StandardCharsets.UTF_8);
        try (FileOutputStream out = new FileOutputStream(tmp)) {
            out.write(bytes);
            out.getFD().sync();
        }
        if (!tmp.renameTo(cfg)) {
            try (FileOutputStream out = new FileOutputStream(cfg)) {
                out.write(bytes);
                out.getFD().sync();
            }
            //noinspection ResultOfMethodCallIgnored
            tmp.delete();
        }
        return cfg;
    }

    static byte[] encodeOscOptions(StageProfile p) {
        StringBuilder tags = new StringBuilder(34);
        tags.append(',');
        ByteArrayOutputStream body = new ByteArrayOutputStream(512);
        putFloat(tags, body, "binaural_unit_scale_m", p.unitScaleM);
        putInt(tags, body, "binaural_sphere_coordinates", p.sphere ? 1 : 0);
        putInt(tags, body, "binaural_diffuse_field_eq", p.diffuseFieldEq ? 1 : 0);
        putFloat(tags, body, "reflections_room_width_m", p.roomWidthM);
        putFloat(tags, body, "reflections_room_depth_m", p.roomDepthM);
        putFloat(tags, body, "reflections_room_height_m", p.roomHeightM);
        putFloat(tags, body, "reflections_level", p.reflectionsLevel);
        putFloat(tags, body, "reflections_wall_cutoff_hz", p.wallCutoffHz);
        putInt(tags, body, "reflections_enabled", p.reflectionsEnabled ? 1 : 0);
        putFloat(tags, body, "reverb_level", p.reverbLevel);
        putFloat(tags, body, "reverb_rt60_s", p.reverbRt60S);
        putFloat(tags, body, "reverb_predelay_ms", p.reverbPredelayMs);
        putFloat(tags, body, "reverb_size", p.reverbSize);
        putFloat(tags, body, "reverb_rt60_low_ratio", p.reverbRt60LowRatio);
        putFloat(tags, body, "reverb_rt60_high_ratio", p.reverbRt60HighRatio);
        putInt(tags, body, "reverb_enabled", p.reverbEnabled ? 1 : 0);
        return buildOscMessage("/omniphony/control/options", tags.toString(), body.toByteArray());
    }

    static byte[] encodeOscPlacementLayout(boolean dryDialogue) {
        ByteArrayOutputStream body = new ByteArrayOutputStream(256);
        writeOscString(body, "generic");
        writeOscString(body, dryDialogue ? DRY_CENTER_LAYOUT_YAML : "");
        return buildOscMessage("/omniphony/control/placement/layout", ",ss", body.toByteArray());
    }

    static byte[] encodeOscRoom(boolean measured, String roomPath) {
        ByteArrayOutputStream body = new ByteArrayOutputStream(160);
        writeOscString(body, measured && !roomPath.isEmpty() ? "brir:" + roomPath : "saf");
        return buildOscMessage("/omniphony/control/binaural/hrir_source", ",s", body.toByteArray());
    }

    static void sendLiveOscAsync(final int port, final StageProfile p, final String roomPath) {
        if (port <= 0 || port > 65535 || p == null) return;
        OSC_EXEC.execute(() -> sendLiveOscSync(port, p, roomPath));
    }

    static boolean sendLiveOscSync(int port, StageProfile p, String roomPath) {
        if (port <= 0 || port > 65535 || p == null) return false;
        try (DatagramSocket sock = new DatagramSocket()) {
            InetAddress lo = ipv4Loopback();
            byte[] opts = encodeOscOptions(p);
            sock.send(new DatagramPacket(opts, opts.length, lo, port));
            byte[] pl = encodeOscPlacementLayout(p.dryDialogue);
            sock.send(new DatagramPacket(pl, pl.length, lo, port));
            if (!roomPath.isEmpty()) {
                byte[] room = encodeOscRoom(p.measuredRoom, roomPath);
                sock.send(new DatagramPacket(room, room.length, lo, port));
            }
            return true;
        } catch (Throwable ignored) {
            return false;
        }
    }

    private static void putInt(StringBuilder tags, ByteArrayOutputStream body, String key, int value) {
        tags.append("si");
        writeOscString(body, key);
        byte[] b = ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putInt(value).array();
        body.write(b, 0, 4);
    }

    private static void putFloat(StringBuilder tags, ByteArrayOutputStream body, String key, float value) {
        tags.append("sf");
        writeOscString(body, key);
        byte[] b = ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putFloat(value).array();
        body.write(b, 0, 4);
    }

    private static byte[] buildOscMessage(String addr, String typeTags, byte[] body) {
        ByteArrayOutputStream msg = new ByteArrayOutputStream(addr.length() + typeTags.length() + body.length + 16);
        writeOscString(msg, addr);
        writeOscString(msg, typeTags);
        msg.write(body, 0, body.length);
        return msg.toByteArray();
    }

    private static void writeOscString(ByteArrayOutputStream out, String text) {
        byte[] raw = text.getBytes(StandardCharsets.UTF_8);
        out.write(raw, 0, raw.length);
        int pad = 4 - (raw.length % 4);
        for (int i = 0; i < pad; i++) out.write(0);
    }

    private static int clamp(int v, int lo, int hi) { return Math.max(lo, Math.min(hi, v)); }
    private static int parseIntOr(String s, int fallback) {
        try { return Integer.parseInt(s.trim()); } catch (Throwable ignored) { return fallback; }
    }
    private static float round2(float v) { return Math.round(v * 100f) / 100f; }
    private static float round3(float v) { return Math.round(v * 1000f) / 1000f; }
    private static String fmt(float v) {
        if (Math.abs(v - Math.round(v)) < 0.0005f) return String.valueOf(Math.round(v));
        String s = String.format(Locale.US, "%.3f", v);
        while (s.endsWith("0")) s = s.substring(0, s.length() - 1);
        if (s.endsWith(".")) s = s.substring(0, s.length() - 1);
        return s;
    }
}
