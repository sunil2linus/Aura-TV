using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace AuraTV;

/// <summary>
/// Aura Surround: decoded 5.1 or 7.1 as it sounds from speakers around the listener, for headphones. The decision table
/// and the sound are the same as in Android's AuraSurround.java: tools/surround-policy.tsv tests the first on both,
/// audio/surround holds the measured directions for both. Here mpv does the work, in one labelled audio filter.
/// </summary>
internal static class WindowsSurround
{
    /* ---------- who makes the sound ---------- */

    internal sealed record Facts
    {
        public bool On { get; init; }
        public string Mode { get; init; } = "auto";
        public bool Dry { get; init; }
        public string Route { get; init; } = "unknown";
        public bool Objects { get; init; }
        public string Spatial { get; init; } = "off";
        public bool Allowed { get; init; }
        public bool Live { get; init; }
        public string Failed { get; init; } = "";
        public int Source { get; init; }
        public int Decoded { get; init; }
        public bool KnownLayout { get; init; } = true;
        public int Rate { get; init; }
        public bool Capable { get; init; } = true;
        public bool CapableWithSdr { get; init; } = true;
        public bool Sdr { get; init; }
    }

    /// <summary>Processor: surround, objects, system or ordinary. Reason: empty when surround runs.</summary>
    internal readonly record struct Decision(string Processor, string Reason);

    internal static Decision Decide(Facts f)
    {
        static Decision Ordinary(string reason) => new("ordinary", reason);
        if (f.Dry) return Ordinary("dry_comparison");
        if (f.Objects) return new("objects", "objects");
        if (f.Mode != "auto") return Ordinary("explicit_output");
        if (f.Route != "headphones") return Ordinary(f.Route == "unknown" ? "unknown_output" : "not_headphones");
        if (f.Spatial == "on") return new("system", "system_spatial");
        if (!f.On) return Ordinary("off");
        if (f.Spatial == "unknown" && !f.Allowed) return Ordinary("spatial_unknown");
        if (f.Live) return Ordinary("live");
        if (f.Failed.Length > 0) return Ordinary(f.Failed);
        if (!f.Capable) return Ordinary("device");
        if (f.Sdr && !f.CapableWithSdr) return Ordinary("device_sdr");
        int channels = f.Decoded > 0 ? f.Decoded : f.Source;
        if (channels == 0) return Ordinary("waiting");
        if (channels <= 2) return Ordinary(f.Source > 2 ? "decoder_stereo" : "stereo");
        if (channels is not (6 or 8) || !f.KnownLayout) return Ordinary("layout");
        if (f.Rate != 0 && !SupportsRate(f.Rate)) return Ordinary("sample_rate");
        return new("surround", "");
    }

    internal static bool SupportsRate(int hz) => hz is 44100 or 48000 or 88200 or 96000;

    /* ---------- settings: "auto,wide,direct,4" = on, fronts, center, bass ---------- */

    internal readonly record struct Settings(bool On, bool Wide, bool DirectCenter, int BassDb)
    {
        internal static Settings Parse(string? spec)
        {
            string[] p = (spec ?? "").Trim().ToLowerInvariant().Split(',');
            int bass = p.Length > 3 && int.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) ? b : 0;
            return new(p[0].Trim() == "auto", p.Length > 1 && p[1].Trim() == "wide",
                p.Length > 2 && p[2].Trim() == "direct", Math.Clamp(bass, 0, 6));
        }
    }

    /* ---------- the measured directions ---------- */

    private const int Lfe = 3;
    internal const int LatencyUs = 250;
    internal static float Gain(int channels) => channels == 8 ? 0.303f : 0.340f;

    private static readonly Lazy<Dictionary<(int Hz, int Degrees), (float[] Near, float[] Far)>> Measured = new(() =>
    {
        using var s = typeof(WindowsSurround).Assembly.GetManifestResourceStream("AuraTV.SurroundKernels.bin")
            ?? throw new InvalidDataException("Surround kernels missing");
        using var r = new BinaryReader(s);
        if (Encoding.ASCII.GetString(r.ReadBytes(8)) != "AURASUR1") throw new InvalidDataException("Surround kernels");
        int rates = r.ReadInt32();
        var degrees = new int[r.ReadInt32()];
        for (int i = 0; i < degrees.Length; i++) degrees[i] = r.ReadInt32();
        var all = new Dictionary<(int, int), (float[], float[])>();
        for (int n = 0; n < rates; n++)
        {
            int hz = r.ReadInt32(), taps = r.ReadInt32();
            float[] Ear()
            {
                var ear = new float[taps];
                for (int i = 0; i < taps; i++) ear[i] = r.ReadSingle();
                return ear;
            }
            foreach (int d in degrees) { var near = Ear(); all[(hz, d)] = (near, Ear()); }
        }
        return all;
    });

    private static int[] Angles(int channels, bool wide)
    {
        int f = wide ? 45 : 30;
        return channels == 8 ? [-f, f, 0, 0, -150, 150, -90, 90] : [-f, f, 0, 0, -110, 110];
    }

    /// <summary>What every channel sends to the left ear, then what every channel sends to the right ear, level included.</summary>
    internal static float[][] Responses(int hz, int channels, Settings s)
    {
        int[] angles = Angles(channels, s.Wide);
        float[] front = Measured.Value[(hz, 0)].Near;
        var all = new float[2 * channels][];
        for (int c = 0; c < channels; c++)
        {
            var (near, far) = Measured.Value[(hz, Math.Abs(angles[c]))];
            if (c == Lfe || (c == 2 && s.DirectCenter))
            {
                int at = 0;
                if (c == 2) for (int i = 1; i < front.Length; i++) if (Math.Abs(front[i]) > Math.Abs(front[at])) at = i;
                near = far = new float[front.Length];
                near[at] = 1f;
            }
            float gain = Gain(channels);
            all[c] = Array.ConvertAll(angles[c] > 0 ? far : near, v => v * gain);
            all[channels + c] = Array.ConvertAll(angles[c] > 0 ? near : far, v => v * gain);
        }
        return all;
    }

    // 24 bit: FFmpeg's "data:" reader stops at longer addresses, and 32 bit at 96 kHz would be one
    internal static byte[] Wav(float[][] channels, int hz)
    {
        int n = channels.Length, frames = channels[0].Length, size = n * frames * 3;
        var w = new byte[44 + size];
        void Text(int at, string t) => Encoding.ASCII.GetBytes(t).CopyTo(w, at);
        void Int(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(at), v);
        void Short(int at, int v) => BinaryPrimitives.WriteInt16LittleEndian(w.AsSpan(at), (short)v);
        Text(0, "RIFF"); Int(4, 36 + size); Text(8, "WAVEfmt "); Int(16, 16); Short(20, 1); Short(22, n);
        Int(24, hz); Int(28, hz * n * 3); Short(32, n * 3); Short(34, 24); Text(36, "data"); Int(40, size);
        for (int i = 0, o = 44; i < frames; i++)
            for (int c = 0; c < n; c++, o += 3)
            {
                int v = (int)Math.Clamp(Math.Round(channels[c][i] * 8388608.0), -8388608, 8388607);
                w[o] = (byte)v; w[o + 1] = (byte)(v >> 8); w[o + 2] = (byte)(v >> 16);
            }
        return w;
    }

    /* ---------- mpv's filter ---------- */

    internal const string Label = "@auraSurround";

    internal static string Graph(int hz, int channels, Settings s)
    {
        string Join(string sep, int from, int count, Func<int, string> f) => string.Join(sep, Enumerable.Range(from, count).Select(f));
        string kernels = Convert.ToBase64String(Wav(Responses(hz, channels, s), hz));
        // The LFE belongs to no direction: low-passed, the same in both ears, without extra 10 dB
        return "lowpass=f=120:t=q:w=0.707:c=LFE," +
            $"pan={2 * channels}c|" + Join("|", 0, 2 * channels, i => $"c{i}=c{i % channels}") + "[s];" +
            $"amovie=filename='data\\:audio/wav;base64\\,{kernels}'[k];" +
            "[s][k]afir=irnorm=-1:minp=256:maxp=1024," +
            "pan=stereo|c0=" + Join("+", 0, channels, i => "c" + i) + "|c1=" + Join("+", channels, channels, i => "c" + i) +
            // The bass shelf with its trim, as after the Atmos renderer, and only here: @auraBass is never on as well
            (s.BassDb > 0 ? $",volume=-{s.BassDb}dB,bass=f=90:t=q:w=0.707:g={s.BassDb}" : "") +
            ",alimiter=level=0:limit=0.98:attack=5:release=100:latency=1";
    }

    internal static string Filter(int hz, int channels, Settings s)
    {
        string graph = Graph(hz, channels, s);
        return $"{Label}:lavfi=graph=%{Encoding.UTF8.GetByteCount(graph)}%{graph}";
    }
}
