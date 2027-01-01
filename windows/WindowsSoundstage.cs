using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AuraTV;

/// <summary>
/// Maps Aura TV's headphone Atmos Soundstage controls (preset, width, room ambience,
/// geometry, dialogue focus, diffuse-field EQ, and measured Studio BRIR room) into
/// Omniphony v0.8.0 binaural YAML config and real-time loopback OSC 1.0 messages.
/// </summary>
internal static class WindowsSoundstage
{
    public const string DefaultSpec = "cinema,50,40,cube";

    internal const string DryCenterLayoutYaml =
        "radius_m: 1.0\n" +
        "speakers:\n" +
        "  - { name: C, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n" +
        "  - { name: LFE, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n";

    public readonly record struct StageProfile(
        string Preset,
        int WidthPct,
        int AmbiencePct,
        bool Sphere,
        float UnitScaleM,
        bool ReflectionsEnabled,
        float RoomWidthM,
        float RoomDepthM,
        float RoomHeightM,
        float ReflectionsLevel,
        float WallCutoffHz,
        bool ReverbEnabled,
        float ReverbLevel,
        float ReverbRt60S,
        float ReverbPredelayMs,
        float ReverbSize,
        float ReverbRt60LowRatio,
        float ReverbRt60HighRatio,
        bool DryDialogue = false,
        bool DiffuseFieldEq = false,
        bool BrirRoom = false);

    public static readonly StageProfile Default = Parse(DefaultSpec);

    /// <summary>
    /// Parses a Soundstage spec ("preset,width,ambience,geometry[,dialogue[,dfeq[,room]]]",
    /// bare preset name, or numeric width) into an acoustically balanced Omniphony profile.
    /// </summary>
    public static StageProfile Parse(string? spec)
    {
        string raw = (spec ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw)) return FromValues("cinema", 50, 40, false, false, false, false);

        string[] parts = raw.Split(',');
        if (parts.Length == 1)
        {
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int singlePct))
            {
                int w = ClampStep(singlePct);
                int a = w == 0 ? 0 : ClampStep((int)Math.Round(w * 0.75));
                return FromValues(w == 0 ? "direct" : "custom", w, a, false, false, false, false);
            }
            return PresetProfile(parts[0]);
        }

        string preset = parts[0].Trim();
        if (preset is "direct" or "studio" or "cinema" or "wide" && parts.Length < 3)
            return PresetProfile(preset);

        int width = parts.Length >= 2 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int wp)
            ? ClampStep(wp) : 50;
        int ambience = parts.Length >= 3 && int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ap)
            ? ClampStep(ap) : 40;
        bool sphere = parts.Length >= 4 && parts[3].Trim() is "sphere" or "high" or "elevated" or "1" or "true";
        bool dryDialogue = parts.Length >= 5 && parts[4].Trim() is "dry" or "center" or "dry_center" or "1" or "true";
        bool dfEq = parts.Length >= 6 && parts[5].Trim() is "1" or "true" or "on" or "dfeq";
        bool brir = parts.Length >= 7 && parts[6].Trim() is "brir" or "studio_brir" or "bbc" or "1" or "true";

        string resolvedPreset = MatchPreset(width, ambience, sphere);
        return FromValues(resolvedPreset, width, ambience, sphere, dryDialogue, dfEq, brir);
    }

    private static StageProfile PresetProfile(string preset) => preset switch
    {
        "direct" or "dry" or "off" => FromValues("direct", 0, 0, false, false, false, false),
        "studio" => FromValues("studio", 30, 20, false, false, false, false),
        "wide" or "imax" or "hall" => FromValues("wide", 80, 60, true, false, false, false),
        _ => FromValues("cinema", 50, 40, false, false, false, false)
    };

    private static string MatchPreset(int width, int ambience, bool sphere)
    {
        if (width == 0 && ambience == 0 && !sphere) return "direct";
        if (width == 30 && ambience == 20 && !sphere) return "studio";
        if (width == 50 && ambience == 40 && !sphere) return "cinema";
        if (width == 80 && ambience == 60 && sphere) return "wide";
        return "custom";
    }

    private static int ClampStep(int value) => Math.Clamp(value, 0, 100);

    private static StageProfile FromValues(
        string preset, int widthPct, int ambiencePct, bool sphere,
        bool dryDialogue, bool diffuseFieldEq, bool brirRoom)
    {
        int wPct = Math.Clamp(widthPct, 0, 100);
        int aPct = Math.Clamp(ambiencePct, 0, 100);
        float w = wPct / 100f;
        float a = aPct / 100f;

        // Per Omniphony v0.8.0 binaural/mod.rs:
        // - unit_scale_m sets the virtual room distance (1.5 m -> 5.0 m).
        // - Omniphony's internal reverb_send = min(unit_scale_m / 1.5, 4.0) multiplies
        //   every channel's reverb feed as unit_scale_m grows. Compensate reverb.level
        //   by that factor so raising Width keeps wide separation without smearing dialogue
        //   with 3x unintended reverb.
        // - Keep early reflections controlled (0.10..0.34) with warmer cinema wall damping
        //   (6200 -> 3400 Hz) so vocal consonants stay focused while surrounds stay wide.
        float unitScale = (wPct == 0 && aPct == 0)
            ? 1.0f
            : Round2(1.5f + 3.5f * Math.Max(w, a * 0.5f));

        bool reflOn = wPct > 0;
        float roomW = reflOn ? Round2(4.0f + 10.0f * w) : 4.0f;
        float roomD = reflOn ? Round2(5.0f + 11.0f * w) : 5.0f;
        float roomH = reflOn ? Round2(2.8f + 4.2f * w) : 2.7f;
        float reflLevel = reflOn ? Round3(0.10f + 0.24f * w) : 0.0f;
        float wallCutoff = reflOn ? MathF.Round(6200f - 2800f * w) : 6000f;

        bool revOn = aPct > 0;
        float sendComp = Math.Clamp(unitScale / 1.5f, 1.0f, 4.0f);
        float targetEffectiveReverb = 0.05f + 0.25f * a;
        float revLevel = revOn ? Round3(targetEffectiveReverb / sendComp) : 0.0f;
        float revRt60 = revOn ? Round3(0.20f + 0.34f * a) : 0.35f;
        float revPredelay = revOn ? Round2(12.0f + 24.0f * a) : 20.0f;
        float revSize = revOn ? Round3(0.85f + 0.85f * a) : 1.0f;
        float revLowRatio = 1.35f;
        float revHighRatio = 0.45f;

        return new StageProfile(
            Preset: preset,
            WidthPct: wPct,
            AmbiencePct: aPct,
            Sphere: sphere,
            UnitScaleM: unitScale,
            ReflectionsEnabled: reflOn,
            RoomWidthM: roomW,
            RoomDepthM: roomD,
            RoomHeightM: roomH,
            ReflectionsLevel: reflLevel,
            WallCutoffHz: wallCutoff,
            ReverbEnabled: revOn,
            ReverbLevel: revLevel,
            ReverbRt60S: revRt60,
            ReverbPredelayMs: revPredelay,
            ReverbSize: revSize,
            ReverbRt60LowRatio: revLowRatio,
            ReverbRt60HighRatio: revHighRatio,
            DryDialogue: dryDialogue,
            DiffuseFieldEq: diffuseFieldEq,
            BrirRoom: brirRoom);
    }

    private static float Round2(float v) => MathF.Round(v * 100f) / 100f;
    private static float Round3(float v) => MathF.Round(v * 1000f) / 1000f;

    public static string FormatSpec(StageProfile p)
    {
        var ic = CultureInfo.InvariantCulture;
        string core = string.Create(ic, $"{p.Preset},{p.WidthPct},{p.AmbiencePct},{(p.Sphere ? "sphere" : "cube")}");
        if (!p.DryDialogue && !p.DiffuseFieldEq && !p.BrirRoom) return core;
        return string.Create(ic, $"{core},{(p.DryDialogue ? "dry" : "natural")},{(p.DiffuseFieldEq ? "1" : "0")},{(p.BrirRoom ? "brir" : "virtual")}");
    }

    public static string DisplayLabel(StageProfile p, bool brirAvailable = true)
    {
        if (p.BrirRoom && brirAvailable)
            return p.DryDialogue ? "Studio BRIR · BBC KU100 · Dry Center" : "Studio BRIR · BBC KU100";
        if (p.WidthPct == 0 && p.AmbiencePct == 0 && !p.Sphere && !p.DryDialogue && !p.DiffuseFieldEq)
            return "Direct (Dry)";
        string name = p.Preset switch
        {
            "direct" => "Direct",
            "studio" => "Studio",
            "cinema" => "Cinema",
            "wide" => "Wide Theater",
            _ => "Custom"
        };
        string geo = p.Sphere ? " · High Ceiling" : "";
        string dlg = p.DryDialogue ? " · Dry Center" : "";
        string dfeq = p.DiffuseFieldEq ? " · DF-EQ" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{name} · {p.WidthPct}% width · {p.AmbiencePct}% ambience{geo}{dlg}{dfeq}");
    }

    private static string? NormalizeBrirPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return path.Trim().Replace('\\', '/');
    }

    /// <summary>
    /// Builds an Omniphony v0.8.0 config YAML targeting loopback-only OSC control,
    /// binaural room acoustics, optional Dry Center placement, Diffuse-Field EQ,
    /// and 14-speaker (9.1.4 + LFE) layout alignment when BBC System G BRIR is available.
    /// </summary>
    public static string BuildYaml(StageProfile p, int oscRxPort, string? brirSofaPath = null)
    {
        var ic = CultureInfo.InvariantCulture;
        string? brirPath = NormalizeBrirPath(brirSofaPath);
        bool useBrir = p.BrirRoom && brirPath != null;

        var sb = new StringBuilder(1400);
        sb.Append("render:\n");
        if (oscRxPort > 0 && oscRxPort <= 65535)
        {
            sb.Append("  osc: true\n");
            sb.Append("  osc_metering: false\n");
            sb.Append("  osc_bind: \"127.0.0.1\"\n");
            sb.Append("  osc_rx_port: ").Append(oscRxPort.ToString(ic)).Append('\n');
            sb.Append("  osc_port: ").Append(oscRxPort.ToString(ic)).Append('\n');
        }
        // When the BBC R&D System G (4+9+0 = 13 emitters + LFE) BRIR room is installed,
        // open the renderer with a matching 14-speaker virtual layout so live switching
        // between Virtual Room (direct) and Studio BRIR uses all 13/13 measured emitters
        // with zero layoutError or angle mismatch warnings.
        if (brirPath != null)
        {
            sb.Append("  current_layout:\n");
            sb.Append("    radius_m: 2.0\n");
            sb.Append("    speakers:\n");
            sb.Append("      - { name: C, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: FL, coord_mode: polar, azimuth: -30, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: FR, coord_mode: polar, azimuth: 30, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: LFE, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n");
            sb.Append("      - { name: Lw, coord_mode: polar, azimuth: -45, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: Rw, coord_mode: polar, azimuth: 45, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: SL, coord_mode: polar, azimuth: -90, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: SR, coord_mode: polar, azimuth: 90, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: BL, coord_mode: polar, azimuth: -135, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: BR, coord_mode: polar, azimuth: 135, elevation: 0, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: TFL, coord_mode: polar, azimuth: -45, elevation: 40, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: TFR, coord_mode: polar, azimuth: 45, elevation: 40, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: TBL, coord_mode: polar, azimuth: -110, elevation: 40, distance: 1.0, spatialize: true }\n");
            sb.Append("      - { name: TBR, coord_mode: polar, azimuth: 110, elevation: 40, distance: 1.0, spatialize: true }\n");
        }
        sb.Append("  binaural:\n");
        sb.Append("    output_mode: binaural\n");
        sb.Append("    hrir_source: ").Append(useBrir ? "brir" : "saf").Append('\n');
        if (brirPath != null)
            sb.Append("    brir_sofa_path: \"").Append(brirPath.Replace("\"", "\\\"")).Append("\"\n");
        sb.Append("    unit_scale_m: ").Append(p.UnitScaleM.ToString("0.###", ic)).Append('\n');
        sb.Append("    sphere_coordinates: ").Append(p.Sphere ? "true" : "false").Append('\n');
        sb.Append("    diffuse_field_eq: ").Append(p.DiffuseFieldEq ? "true" : "false").Append('\n');
        sb.Append("    reflections:\n");
        sb.Append("      enabled: ").Append(p.ReflectionsEnabled ? "true" : "false").Append('\n');
        sb.Append("      room_width_m: ").Append(p.RoomWidthM.ToString("0.###", ic)).Append('\n');
        sb.Append("      room_depth_m: ").Append(p.RoomDepthM.ToString("0.###", ic)).Append('\n');
        sb.Append("      room_height_m: ").Append(p.RoomHeightM.ToString("0.###", ic)).Append('\n');
        sb.Append("      level: ").Append(p.ReflectionsLevel.ToString("0.###", ic)).Append('\n');
        sb.Append("      wall_cutoff_hz: ").Append(p.WallCutoffHz.ToString("0.#", ic)).Append('\n');
        sb.Append("    reverb:\n");
        sb.Append("      enabled: ").Append(p.ReverbEnabled ? "true" : "false").Append('\n');
        sb.Append("      level: ").Append(p.ReverbLevel.ToString("0.###", ic)).Append('\n');
        sb.Append("      rt60_s: ").Append(p.ReverbRt60S.ToString("0.###", ic)).Append('\n');
        sb.Append("      predelay_ms: ").Append(p.ReverbPredelayMs.ToString("0.##", ic)).Append('\n');
        sb.Append("      size: ").Append(p.ReverbSize.ToString("0.###", ic)).Append('\n');
        sb.Append("      rt60_low_ratio: ").Append(p.ReverbRt60LowRatio.ToString("0.###", ic)).Append('\n');
        sb.Append("      rt60_high_ratio: ").Append(p.ReverbRt60HighRatio.ToString("0.###", ic)).Append('\n');
        if (p.DryDialogue)
        {
            sb.Append("  placement:\n");
            sb.Append("    generic:\n");
            sb.Append("      layout:\n");
            sb.Append("        radius_m: 1.0\n");
            sb.Append("        speakers:\n");
            sb.Append("          - { name: C, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n");
            sb.Append("          - { name: LFE, coord_mode: polar, azimuth: 0, elevation: 0, distance: 1.0, spatialize: false }\n");
        }
        return sb.ToString();
    }

    /// <summary>Allocates a free ephemeral port on 127.0.0.1 usable by both UDP and TCP.</summary>
    public static int AllocateLoopbackPort()
    {
        for (int i = 0; i < 16; i++)
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            try
            {
                using var tcp = new TcpListener(IPAddress.Loopback, port);
                tcp.Start();
                tcp.Stop();
                return port;
            }
            catch { }
        }
        using var fallback = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)fallback.Client.LocalEndPoint!).Port;
    }

    /// <summary>
    /// Encodes all 16 binaural room, geometry, and diffuse-field EQ parameters into ONE atomic
    /// /omniphony/control/options OSC 1.0 message (single rebuild, single notification).
    /// Note: Omniphony v0.8.0's OSC dispatcher handles plain messages rather than #bundles.
    /// </summary>
    public static byte[] EncodeOscOptions(StageProfile p)
    {
        var entries = new (string Key, bool IsInt, int IntVal, float FloatVal)[]
        {
            ("binaural_unit_scale_m", false, 0, p.UnitScaleM),
            ("binaural_sphere_coordinates", true, p.Sphere ? 1 : 0, 0f),
            ("binaural_diffuse_field_eq", true, p.DiffuseFieldEq ? 1 : 0, 0f),
            ("reflections_room_width_m", false, 0, p.RoomWidthM),
            ("reflections_room_depth_m", false, 0, p.RoomDepthM),
            ("reflections_room_height_m", false, 0, p.RoomHeightM),
            ("reflections_level", false, 0, p.ReflectionsLevel),
            ("reflections_wall_cutoff_hz", false, 0, p.WallCutoffHz),
            ("reflections_enabled", true, p.ReflectionsEnabled ? 1 : 0, 0f),
            ("reverb_level", false, 0, p.ReverbLevel),
            ("reverb_rt60_s", false, 0, p.ReverbRt60S),
            ("reverb_predelay_ms", false, 0, p.ReverbPredelayMs),
            ("reverb_size", false, 0, p.ReverbSize),
            ("reverb_rt60_low_ratio", false, 0, p.ReverbRt60LowRatio),
            ("reverb_rt60_high_ratio", false, 0, p.ReverbRt60HighRatio),
            ("reverb_enabled", true, p.ReverbEnabled ? 1 : 0, 0f)
        };

        var tagSb = new StringBuilder(1 + entries.Length * 2);
        tagSb.Append(',');
        using var payload = new MemoryStream(512);
        byte[] numBuf = new byte[4];

        foreach (var e in entries)
        {
            tagSb.Append('s').Append(e.IsInt ? 'i' : 'f');
            byte[] keyBytes = PadOscString(e.Key);
            payload.Write(keyBytes, 0, keyBytes.Length);
            if (e.IsInt) BinaryPrimitives.WriteInt32BigEndian(numBuf, e.IntVal);
            else BinaryPrimitives.WriteSingleBigEndian(numBuf, e.FloatVal);
            payload.Write(numBuf, 0, 4);
        }

        return BuildOscMessage("/omniphony/control/options", tagSb.ToString(), payload.ToArray());
    }

    /// <summary>Encodes /omniphony/control/placement/layout ["generic", yamlOrEmpty] for Dry Center toggle.</summary>
    public static byte[] EncodeOscPlacementLayout(bool dryDialogue)
        => EncodeOscStrings("/omniphony/control/placement/layout", "generic", dryDialogue ? DryCenterLayoutYaml : "");

    /// <summary>Encodes /omniphony/control/binaural/hrir_source ["saf" | "brir:&lt;path&gt;"].</summary>
    public static byte[] EncodeOscHrirSource(bool brirRoom, string? brirSofaPath)
    {
        string? brirPath = NormalizeBrirPath(brirSofaPath);
        string src = brirRoom && brirPath != null ? "brir:" + brirPath : "saf";
        return EncodeOscStrings("/omniphony/control/binaural/hrir_source", src);
    }

    /// <summary>Sends live Soundstage, Dry Center placement, and HRIR/BRIR OSC updates over loopback 127.0.0.1.</summary>
    public static bool SendLiveOsc(int port, StageProfile p, string? brirSofaPath = null)
    {
        if (port <= 0 || port > 65535) return false;
        try
        {
            var ep = new IPEndPoint(IPAddress.Loopback, port);
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            byte[] opts = EncodeOscOptions(p);
            udp.Send(opts, opts.Length, ep);
            byte[] placement = EncodeOscPlacementLayout(p.DryDialogue);
            udp.Send(placement, placement.Length, ep);
            byte[] hrir = EncodeOscHrirSource(p.BrirRoom, brirSofaPath);
            udp.Send(hrir, hrir.Length, ep);
            return true;
        }
        catch { return false; }
    }

    private static byte[] EncodeOscStrings(string address, params string[] values)
    {
        var tagSb = new StringBuilder(1 + values.Length);
        tagSb.Append(',');
        using var payload = new MemoryStream(256);
        foreach (string v in values)
        {
            tagSb.Append('s');
            byte[] b = PadOscString(v);
            payload.Write(b, 0, b.Length);
        }
        return BuildOscMessage(address, tagSb.ToString(), payload.ToArray());
    }

    private static byte[] BuildOscMessage(string address, string typeTags, byte[] body)
    {
        byte[] addr = PadOscString(address);
        byte[] tags = PadOscString(typeTags);
        byte[] msg = new byte[addr.Length + tags.Length + body.Length];
        addr.CopyTo(msg, 0);
        tags.CopyTo(msg, addr.Length);
        body.CopyTo(msg, addr.Length + tags.Length);
        return msg;
    }

    private static byte[] PadOscString(string text)
    {
        byte[] raw = Encoding.UTF8.GetBytes(text);
        int padded = ((raw.Length + 1) + 3) & ~3; // At least one NUL, padded to 4-byte boundary
        byte[] buf = new byte[padded];
        raw.CopyTo(buf, 0);
        return buf;
    }
}
