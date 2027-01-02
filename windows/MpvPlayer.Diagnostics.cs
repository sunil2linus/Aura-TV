using System.Text.Json;

namespace AuraTV;

internal sealed partial class MpvPlayer
{
    // osd-dimensions is the actual VO surface. Its signed margins include
    // letterboxing (positive) and panscan cropping (negative).
    internal static string DescribeSurface(string? json, int sourceW, int sourceH)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            int Get(string key) => doc.RootElement.TryGetProperty(key, out var v) && v.TryGetInt32(out int x) ? x : 0;
            int w = Get("w"), h = Get("h");
            int l = Get("ml"), r = Get("mr"), t = Get("mt"), b = Get("mb");
            int pw = w - l - r, ph = h - t - b;
            if (w <= 0 || h <= 0 || pw <= 0 || ph <= 0) return "";
            string mapping = l < 0 || r < 0 || t < 0 || b < 0 ? "cropped" :
                pw == sourceW && ph == sourceH ? "1:1" :
                pw < sourceW || ph < sourceH ? "downscaled" : "scaled";
            return $"{w} × {h} · {mapping}";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return ""; }
    }

    // For the self-test only: what this mpv build really draws, and the scene level it measured.
    internal double TestPosition => _api.GetDouble(_mpv, "time-pos");
    internal void TestSet(string name, string value) => _api.mpv_set_property_string(_mpv, name, value);
    internal int TestCommand(params string[] args) => _api.Command(_mpv, args);
    internal void TestShader(string glsl) { lock (_lock) ApplyUserShader("aura-selftest", glsl); }

    // The picture itself, without the black borders around it.
    internal static string SourceToOutput(string? json, int sourceW, int sourceH)
    {
        if (string.IsNullOrWhiteSpace(json) || sourceW <= 0 || sourceH <= 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            int Get(string key) => doc.RootElement.TryGetProperty(key, out var v) && v.TryGetInt32(out int x) ? x : 0;
            int w = Get("w") - Get("ml") - Get("mr"), h = Get("h") - Get("mt") - Get("mb");
            return w <= 0 || h <= 0 ? "" : $"{sourceW} × {sourceH} → {w} × {h}";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return ""; }
    }

    private string ReadSurface(int w, int h) =>
        DescribeSurface(_api.GetString(_mpv, "osd-dimensions"), w, h);

    // A GPU pass may combine several operations. Report its measured time
    // once and keep the full pass description for diagnostics.
    internal static string[] FormatGpuPasses(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        var rows = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (string kind in new[] { "fresh", "redraw" })
            {
                if (!doc.RootElement.TryGetProperty(kind, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var pass in list.EnumerateArray())
                {
                    if (!pass.TryGetProperty("avg", out var avg) || !avg.TryGetDouble(out double ns) || ns <= 0) continue;
                    string? name = pass.TryGetProperty("desc", out var desc) ? desc.GetString() : null;
                    rows.Add($"{kind} {ns / 1e6:0.00} ms · {name ?? "GPU"}");
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return Array.Empty<string>(); }
        return rows.ToArray();
    }

    private void LogRenderStats(long now, long drops)
    {
        _lastDropReport = drops;
        _lastReportTicks = now;
        int w = (int)_api.GetInt64(_mpv, "video-params/w");
        int h = (int)_api.GetInt64(_mpv, "video-params/h");
        string? passes = _api.GetString(_mpv, "vo-passes");
        double hz = _api.GetDouble(_mpv, "display-fps");
        long profile = _api.GetInt64(_mpv, "current-tracks/video/dolby-vision-profile");
        _log?.Invoke("MPV", $"render {w}x{h} surface={ReadSurface(w, h)} hz={hz:0.##} hdr={_hdrKind} dvProfile={profile} " +
            $"stage={_guard.Current} gamut={EffectiveGamut} voDrop={drops} trimLut={_trimLutActive} sdr={SdrStatus} sdrGuard={_guard.Sdr} passes={string.Join(" | ", FormatGpuPasses(passes))}");
    }
}
