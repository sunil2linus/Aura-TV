using System.Globalization;
using System.Numerics;

namespace AuraTV;

// Two distinct input domains. A conversion LUT consumes static PQ RGB.
// An output trim consumes already tone-mapped SDR and leaves Dolby Vision
// reshaping, dynamic metadata and color management in libplacebo.
// SDR Performance uses the same encoded output domain for its color curve.
internal sealed class WindowsHdrLut : IDisposable
{
    internal readonly record struct Settings(int Peak, bool P3, int Shadows, int Mid, int Gamma10, bool OutputTrim = false,
        int Contrast = 0, int Vibrance = 0, int Brightness = 0);
    private const int Size = 33;
    private readonly PictureFiles _files = new();
    private Settings? _last;
    private string? _lastPath;

    // SMPTE ST 2084 EOTF, normalized PQ signal to cd/m².
    internal static float Nits(double code)
    {
        double p = Math.Pow(code, 32.0 / 2523);
        return (float)(10000 * Math.Pow(Math.Max(p - 3424.0 / 4096, 0) /
            (2413.0 / 128 - 2392.0 / 128 * p), 16384.0 / 2610));
    }

    internal static Vector3 Map(Vector3 nits, Settings s)
    {
        // Linear-light shoulder with unit slope at the knee. Scale RGB together
        // to retain hue. 10000 nits maps to white without clipping at paper white.
        Vector3 c = nits / s.Peak;
        float max = Math.Max(c.X, Math.Max(c.Y, c.Z));
        const float knee = 0.55f;
        if (max > knee)
        {
            float d = max - knee;
            float k = 1 / (1 - knee) - 1 / (10000f / s.Peak - knee);
            c *= (knee + d / (1 + d * k)) / max;
        }

        return ApplyTrim(c, s);
    }

    internal static Vector3 ApplyTrim(Vector3 c, Settings s)
    {
        // Same linear-light controls as BuildHdrTrimGlsl.
        float y = Vector3.Dot(c, new Vector3(.2627f, .6780f, .0593f));
        if (y > 1e-5f)
        {
            float toe = 1 + 36 * y;
            float lift = 1 + s.Shadows * .85f * (1 - y) / (toe * toe);
            y *= lift;
            float bell = 1 + s.Mid * .40f * y * (1 - y) * (1 - y);
            y *= bell;
            c *= lift * bell * MathF.Pow(y, s.Gamma10 / 22f - 1);
        }
        c = Vector3.Clamp(c, Vector3.Zero, Vector3.One);
        if (s.P3 && !s.OutputTrim)
        {
            // Map into Display-P3 at D65, contracting out-of-gamut colors toward
            // equal-luminance gray. Encode back into the DXGI Rec.2020 container.
            Vector3 p = new(
                1.343578f*c.X - .282180f*c.Y - .061398f*c.Z,
                -.065297f*c.X + 1.075788f*c.Y - .010491f*c.Z,
                .002822f*c.X - .019599f*c.Y + 1.016777f*c.Z);
            float lo = Math.Min(p.X, Math.Min(p.Y, p.Z));
            float hi = Math.Max(p.X, Math.Max(p.Y, p.Z));
            if (lo < 0 || hi > 1)
            {
                float gray = Vector3.Dot(c, new Vector3(.2627f, .6780f, .0593f));
                float scale = lo < 0 ? gray / (gray - lo) : 1;
                if (hi > 1) scale = Math.Min(scale, (1 - gray) / (hi - gray));
                c = Vector3.Lerp(new Vector3(gray), c, scale);
            }
        }
        return new(MathF.Pow(c.X, 1/2.2f), MathF.Pow(c.Y, 1/2.2f), MathF.Pow(c.Z, 1/2.2f));
    }

    // Fixed-headroom fallback for low-power hardware. Receives linear Rec.709.
    internal static Vector3 SdrColor(Vector3 lin, int contrast, int vibrance, int brightness = 0)
    {
        static float Smooth(float a, float b, float x)
        {
            float t = Math.Clamp((x - a) / (b - a), 0, 1);
            return t * t * (3 - 2 * t);
        }
        float y = Vector3.Dot(lin, new(.2126f, .7152f, .0722f));
        if (contrast > 0 && y > 1e-5f)
        {
            float lift = .20f + .42f * Smooth(.28f, .82f, y);
            float peak = Math.Max(lin.X, Math.Max(lin.Y, lin.Z));
            float gain = 1 + contrast * .01f * (1 - peak) * lift;
            lin *= gain;
            y *= gain;
        }
        if (brightness > 0)
        {
            float peak = Math.Max(lin.X, Math.Max(lin.Y, lin.Z));
            float gain = 1 + brightness * .008f * (1 - peak);
            lin *= gain;
            y *= gain;
        }
        if (vibrance > 0)
        {
            float hi = Math.Max(lin.X, Math.Max(lin.Y, lin.Z));
            float lo = Math.Min(lin.X, Math.Min(lin.Y, lin.Z));
            float sat = hi > .0001f ? (hi - lo) / hi : 0;
            float skin = Smooth(0, .12f, lin.X - lin.Y) * Smooth(0, .08f, lin.Y - lin.Z)
                * (1 - Smooth(.45f, .80f, sat));
            float boost = vibrance * .0038f * Smooth(.012f, .085f, y)
                * (1 - sat * .75f) * (1 - .72f * skin);
            // Same limit as the shaders: stop before any channel reaches black or white.
            float head = (1 - hi) / Math.Max(hi - y, .0001f), toe = lo / Math.Max(y - lo, .0001f);
            boost = Math.Min(boost, Math.Max(0, Math.Min(head, toe)));
            lin = Vector3.Clamp(lin + (lin - new Vector3(y)) * boost, Vector3.Zero, Vector3.One);
        }
        return new(MathF.Pow(lin.X, 1/2.2f), MathF.Pow(lin.Y, 1/2.2f), MathF.Pow(lin.Z, 1/2.2f));
    }

    internal string GetPath(Settings settings)
    {
        if (_last == settings && _lastPath != null && File.Exists(_lastPath)) return _lastPath;
        string path = _files.Create("hdr", "cube");
        float[] axis = Enumerable.Range(0, Size).Select(i => settings.OutputTrim
            ? MathF.Pow(i / (Size - 1f), 2.2f) : Nits((double)i / (Size - 1))).ToArray();
        using (var output = new StreamWriter(path, false, new System.Text.UTF8Encoding(false), 65536))
        {
            output.WriteLine($"LUT_3D_SIZE {Size}");
            foreach (float b in axis)
            foreach (float g in axis)
            foreach (float r in axis)
            {
                Vector3 v = settings.OutputTrim && (settings.Contrast > 0 || settings.Vibrance > 0 || settings.Brightness > 0)
                    ? SdrColor(new(r,g,b), settings.Contrast, settings.Vibrance, settings.Brightness)
                    : settings.OutputTrim ? ApplyTrim(new(r, g, b), settings) : Map(new(r, g, b), settings);
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{v.X:F6} {v.Y:F6} {v.Z:F6}"));
            }
        }
        _last = settings;
        _lastPath = path;
        return path;
    }

    public void Dispose() => _files.Dispose();
}

// gpu-next caches file contents by path. Never overwrite a path on a later
// adjustment. Keep recent files available while the render thread catches up.
internal sealed class PictureFiles : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AuraTV-" + Guid.NewGuid().ToString("N"));
    private readonly Queue<string> _recent = new();
    private long _sequence;

    internal string Create(string prefix, string extension)
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, $"{prefix}-{++_sequence}.{extension}");
        _recent.Enqueue(path);
        if (_recent.Count > 4) RemoveOldest();
        return path;
    }

    private void RemoveOldest()
    {
        try { File.Delete(_recent.Dequeue()); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        while (_recent.Count > 0) RemoveOldest();
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
