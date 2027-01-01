using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AuraTV;

/// <summary>
/// Maps Aura TV's headphone Atmos Soundstage controls (preset, width, room ambience,
/// and spatial geometry) into Omniphony v0.8.0 binaural YAML config and real-time
/// loopback OSC 1.0 /omniphony/control/options packets.
/// </summary>
internal static class WindowsSoundstage
{
    public const string DefaultSpec = "cinema,50,40,cube";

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
        float ReverbRt60HighRatio);

    public static readonly StageProfile Default = Parse(DefaultSpec);

    /// <summary>
    /// Parses a Soundstage spec ("preset,width,ambience,geometry", bare preset name,
    /// or numeric width) into a clamped, acoustically balanced Omniphony binaural profile.
    /// </summary>
    public static StageProfile Parse(string? spec)
    {
        string raw = (spec ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw)) return FromValues("cinema", 50, 40, false);

        string[] parts = raw.Split(',');
        if (parts.Length == 1)
        {
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int singlePct))
            {
                int w = ClampStep(singlePct);
                int a = w == 0 ? 0 : ClampStep((int)Math.Round(w * 0.75));
                return FromValues(w == 0 ? "direct" : "custom", w, a, false);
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

        string resolvedPreset = MatchPreset(preset, width, ambience, sphere);
        return FromValues(resolvedPreset, width, ambience, sphere);
    }

    private static StageProfile PresetProfile(string preset) => preset switch
    {
        "direct" or "dry" or "off" => FromValues("direct", 0, 0, false),
        "studio" => FromValues("studio", 30, 20, false),
        "wide" or "imax" or "hall" => FromValues("wide", 80, 60, true),
        _ => FromValues("cinema", 50, 40, false)
    };

    private static string MatchPreset(string requested, int width, int ambience, bool sphere)
    {
        if (width == 0 && ambience == 0 && !sphere) return "direct";
        if (width == 30 && ambience == 20 && !sphere) return "studio";
        if (width == 50 && ambience == 40 && !sphere) return "cinema";
        if (width == 80 && ambience == 60 && sphere) return "wide";
        return requested is "direct" or "studio" or "cinema" or "wide" ? "custom" : "custom";
    }

    private static int ClampStep(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        return clamped;
    }

    private static StageProfile FromValues(string preset, int widthPct, int ambiencePct, bool sphere)
    {
        int wPct = Math.Clamp(widthPct, 0, 100);
        int aPct = Math.Clamp(ambiencePct, 0, 100);
        float w = wPct / 100f;
        float a = aPct / 100f;

        // Per Omniphony BINAURAL.md:
        // - unit_scale_m=1.0 puts the virtual room 1m away; 3-4m creates a room-sized stage.
        // - reflections.room_{width,depth,height}_m keep non-cubic ratios so echoes don't stack.
        // - reverb.rt60_low_ratio (~1.35) & rt60_high_ratio (~0.50) mimic natural damped cinema walls.
        // - LFE bypasses binaural room rendering completely in Omniphony, so bass stays dry and tight.
        float unitScale = (wPct == 0 && aPct == 0)
            ? 1.0f
            : Round2(1.5f + 3.5f * Math.Max(w, a * 0.5f));

        bool reflOn = wPct > 0;
        float roomW = reflOn ? Round2(4.0f + 10.0f * w) : 4.0f;
        float roomD = reflOn ? Round2(5.0f + 11.0f * w) : 5.0f;
        float roomH = reflOn ? Round2(2.8f + 4.2f * w) : 2.7f;
        float reflLevel = reflOn ? Round3(0.16f + 0.46f * w) : 0.0f;
        float wallCutoff = reflOn ? MathF.Round(7500f - 2500f * w) : 6000f;

        bool revOn = aPct > 0;
        float revLevel = revOn ? Round3(0.06f + 0.34f * a) : 0.0f;
        float revRt60 = revOn ? Round3(0.22f + 0.38f * a) : 0.35f;
        float revPredelay = revOn ? Round2(12.0f + 26.0f * a) : 20.0f;
        float revSize = revOn ? Round3(0.85f + 0.90f * a) : 1.0f;
        float revLowRatio = 1.35f;
        float revHighRatio = 0.50f;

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
            ReverbRt60HighRatio: revHighRatio);
    }

    private static float Round2(float v) => MathF.Round(v * 100f) / 100f;
    private static float Round3(float v) => MathF.Round(v * 1000f) / 1000f;

    public static string FormatSpec(StageProfile p)
        => string.Create(CultureInfo.InvariantCulture, $"{p.Preset},{p.WidthPct},{p.AmbiencePct},{(p.Sphere ? "sphere" : "cube")}");

    public static string DisplayLabel(StageProfile p)
    {
        if (p.WidthPct == 0 && p.AmbiencePct == 0 && !p.Sphere) return "Direct (Dry)";
        string name = p.Preset switch
        {
            "direct" => "Direct",
            "studio" => "Studio",
            "cinema" => "Cinema",
            "wide" => "Wide Theater",
            _ => "Custom"
        };
        string geo = p.Sphere ? " · High Ceiling" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{name} · {p.WidthPct}% width · {p.AmbiencePct}% ambience{geo}");
    }

    /// <summary>
    /// Builds an Omniphony v0.8.0 config YAML targeting loopback-only OSC control
    /// and the requested binaural room acoustics.
    /// </summary>
    public static string BuildYaml(StageProfile p, int oscRxPort)
    {
        var ic = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(512);
        sb.Append("render:\n");
        if (oscRxPort > 0 && oscRxPort <= 65535)
        {
            sb.Append("  osc: true\n");
            sb.Append("  osc_metering: false\n");
            sb.Append("  osc_bind: \"127.0.0.1\"\n");
            sb.Append("  osc_rx_port: ").Append(oscRxPort.ToString(ic)).Append('\n');
            sb.Append("  osc_port: ").Append(oscRxPort.ToString(ic)).Append('\n');
        }
        sb.Append("  binaural:\n");
        sb.Append("    output_mode: binaural\n");
        sb.Append("    unit_scale_m: ").Append(p.UnitScaleM.ToString("0.###", ic)).Append('\n');
        sb.Append("    sphere_coordinates: ").Append(p.Sphere ? "true" : "false").Append('\n');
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
    /// Encodes all 15 binaural room &amp; geometry parameters into ONE atomic
    /// /omniphony/control/options OSC 1.0 message (single rebuild, single notification).
    /// Note: Omniphony v0.8.0's OSC dispatcher handles plain messages rather than #bundles.
    /// </summary>
    public static byte[] EncodeOscOptions(StageProfile p)
    {
        var entries = new (string Key, bool IsInt, int IntVal, float FloatVal)[]
        {
            ("binaural_unit_scale_m", false, 0, p.UnitScaleM),
            ("binaural_sphere_coordinates", true, p.Sphere ? 1 : 0, 0f),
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

        byte[] addr = PadOscString("/omniphony/control/options");
        byte[] tags = PadOscString(tagSb.ToString());
        byte[] body = payload.ToArray();
        byte[] msg = new byte[addr.Length + tags.Length + body.Length];
        addr.CopyTo(msg, 0);
        tags.CopyTo(msg, addr.Length);
        body.CopyTo(msg, addr.Length + tags.Length);
        return msg;
    }

    /// <summary>Sends a live /omniphony/control/options OSC update over loopback 127.0.0.1 to orender.dll.</summary>
    public static bool SendLiveOsc(int port, StageProfile p)
    {
        if (port <= 0 || port > 65535) return false;
        try
        {
            byte[] payload = EncodeOscOptions(p);
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Send(payload, payload.Length, new IPEndPoint(IPAddress.Loopback, port));
            return true;
        }
        catch { return false; }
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
