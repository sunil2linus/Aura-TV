using System.Globalization;
using System.Numerics;

namespace AuraTV;

// Two distinct input domains. A conversion LUT consumes static PQ RGB.
// An output trim consumes already tone-mapped SDR and leaves Dolby Vision
// reshaping, dynamic metadata and color management in libplacebo.
internal sealed class WindowsHdrLut : IDisposable
{
    internal readonly record struct Settings(int Peak, bool P3, int Shadows, int Mid, int Gamma10, bool OutputTrim = false);
    private const int Size = 33;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AuraTV-" + Guid.NewGuid().ToString("N"));
    private Settings? _last;
    private int _slot;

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

    internal string GetPath(Settings settings)
    {
        string path = Path.Combine(_directory, $"hdr-{_slot}.cube");
        if (_last == settings && File.Exists(path)) return path;
        Directory.CreateDirectory(_directory);
        path = Path.Combine(_directory, $"hdr-{1 - _slot}.cube");
        float[] axis = Enumerable.Range(0, Size).Select(i => settings.OutputTrim
            ? MathF.Pow(i / (Size - 1f), 2.2f) : Nits((double)i / (Size - 1))).ToArray();
        using (var output = new StreamWriter(path, false, new System.Text.UTF8Encoding(false), 65536))
        {
            output.WriteLine($"LUT_3D_SIZE {Size}");
            foreach (float b in axis)
            foreach (float g in axis)
            foreach (float r in axis)
            {
                Vector3 v = settings.OutputTrim ? ApplyTrim(new(r, g, b), settings) : Map(new(r, g, b), settings);
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{v.X:F6} {v.Y:F6} {v.Z:F6}"));
            }
        }
        _last = settings;
        _slot = 1 - _slot;
        return path;
    }

    public void Dispose()
    {
        try
        {
            File.Delete(Path.Combine(_directory, "hdr-0.cube"));
            File.Delete(Path.Combine(_directory, "hdr-1.cube"));
            Directory.Delete(_directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
