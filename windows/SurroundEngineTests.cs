using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace AuraTV;

/// <summary>
/// Aura Surround through a real libmpv: a file with known sound in every channel is played into a WAV file, and compared
/// with the same sums done here. Nothing is heard, and no sound device is needed.
/// </summary>
internal static class SurroundEngineTests
{
    internal static void Run(MpvNative api, Action<bool, string> assert)
    {
        foreach (var (channels, mask, name, hz) in new[] { (6, 0x3F, "5.1", 48000), (6, 0x60F, "5.1(side)", 48000), (8, 0x63F, "7.1", 48000), (8, 0x63F, "7.1", 96000), (6, 0x3F, "5.1", 44100) })
        {
            string label = $"{name} at {hz} Hz";
            string dir = Path.Combine(Path.GetTempPath(), "aura-surround-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string input = Path.Combine(dir, "in.wav"), output = Path.Combine(dir, "out.wav");
                float[][] film = Film(channels, hz);
                File.WriteAllBytes(input, FloatWav(film, hz, mask));
                var settings = new WindowsSurround.Settings(true, false, false, 0);
                float[][] got = Play(api, input, output, WindowsSurround.Filter(hz, channels, settings), label, assert);
                float[][] want = Expected(film, WindowsSurround.Responses(hz, channels, settings), channels);
                int frames = film[0].Length;
                assert(got.Length == 2 && got[0].Length >= frames - 1 && got[0].Length <= frames + 1, $"{label}: {frames} frames in, {got[0].Length} out");
                double error = 0, all = 0;
                for (int e = 0; e < 2; e++)
                    for (int i = 0; i < Math.Min(frames, got[e].Length); i++)
                    {
                        error += Math.Pow(got[e][i] - want[e][i], 2);
                        all += Math.Pow(want[e][i], 2);
                    }
                double db = 10 * Math.Log10(error / all + 1e-20);
                assert(db < -80, $"{label}: {db:0} dB away from the sums, 0 delay");
                Console.WriteLine($"Aura Surround {label}: {got[0].Length} frames, {db:0} dB from the direct sums");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }

    /// <summary>Auto Sync's sound levels from the shipped mpv: a second of noise, a second of silence, and nothing changed.</summary>
    internal static void Speech(MpvNative api, Action<bool, string> assert)
    {
        string dir = Path.Combine(Path.GetTempPath(), "aura-speech-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        IntPtr mpv = api.mpv_create();
        try
        {
            const int hz = 48000;
            var random = new Random(7);
            var film = new float[2][];
            film[0] = Enumerable.Range(0, hz * 4).Select(i => i / hz % 2 == 0 ? (float)(random.NextDouble() - 0.5) * 0.2f : 0f).ToArray();
            film[1] = film[0];
            string input = Path.Combine(dir, "in.wav"), output = Path.Combine(dir, "out.wav");
            File.WriteAllBytes(input, FloatWav(film, hz, 3));
            foreach (var (key, value) in new[] { ("config", "no"), ("ao", "pcm"), ("ao-pcm-file", output), ("vo", "null"), ("idle", "yes"), ("audio-format", "float") })
                assert(api.mpv_set_option_string(mpv, key, value) >= 0, "mpv option " + key);
            assert(api.mpv_initialize(mpv) >= 0 && api.mpv_request_log_messages(mpv, "v") >= 0, "libmpv is ready");
            assert(api.Command(mpv, "af", "add", WindowsSpeech.Filter(hz)) >= 0, "mpv takes the listening filter");
            api.Command(mpv, "loadfile", input);
            var speech = new WindowsSpeech();
            var clock = Stopwatch.StartNew();
            for (bool ended = false; !ended && clock.ElapsedMilliseconds < 30000;)
            {
                IntPtr at = api.mpv_wait_event(mpv, 0.25);
                if (at == IntPtr.Zero) continue;
                var ev = System.Runtime.InteropServices.Marshal.PtrToStructure<MpvNative.MpvEvent>(at);
                ended = ev.EventId == MpvNative.EventEndFile;
                if (ev.EventId != MpvNative.EventLogMessage || ev.Data == IntPtr.Zero) continue;
                var line = System.Runtime.InteropServices.Marshal.PtrToStructure<MpvNative.MpvEventLogMessage>(ev.Data);
                if (System.Runtime.InteropServices.Marshal.PtrToStringUTF8(line.Prefix) == "ffmpeg") speech.Read(System.Runtime.InteropServices.Marshal.PtrToStringUTF8(line.Text) ?? "");
            }
            using var d = System.Text.Json.JsonDocument.Parse(speech.Json(false, 0));
            var bins = d.RootElement.GetProperty("bins").EnumerateArray().Select(b => (At: b[0].GetInt64(), Level: b[1].GetInt32())).ToList();
            assert(bins.Count >= 38, $"A level for each tenth of a second ({bins.Count})");
            assert(bins.Where(b => b.At % 2000 is >= 100 and < 900).All(b => b.Level > 30) && bins.Where(b => b.At % 2000 is >= 1100 and < 1900).All(b => b.Level == 0), "Loud and silent seconds at their own times");
            api.mpv_terminate_destroy(mpv);
            mpv = IntPtr.Zero;
            float[][] got = ReadFloatWav(File.ReadAllBytes(output), "speech", assert);
            assert(got[0].Length >= film[0].Length - 1 && film[0].Zip(got[0]).All(x => x.First == x.Second), "The sound itself is not changed");
        }
        finally
        {
            if (mpv != IntPtr.Zero) api.mpv_terminate_destroy(mpv);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // One click per channel, then quiet noise in all of them. The LFE stays silent here: its filter is FFmpeg's.
    private static float[][] Film(int channels, int hz)
    {
        var random = new Random(5);
        var film = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            film[c] = new float[hz];
            if (c == 3) continue;
            film[c][2000 + c * 2500] = 0.5f;
            for (int i = 25000; i < hz - 2000; i++) film[c][i] = (float)(random.NextDouble() - 0.5) * 0.1f;
        }
        return film;
    }

    private static float[][] Expected(float[][] film, float[][] k, int channels)
    {
        var ears = new float[2][];
        for (int e = 0; e < 2; e++)
        {
            var sum = new double[film[0].Length];
            for (int c = 0; c < channels; c++)
                for (int i = 0; i < sum.Length; i++)
                {
                    double x = film[c][i];
                    if (x == 0) continue;
                    float[] h = k[c + e * channels];
                    for (int t = 0; t < h.Length && i + t < sum.Length; t++) sum[i + t] += x * h[t];
                }
            ears[e] = Array.ConvertAll(sum, v => (float)v);
        }
        return ears;
    }

    private static float[][] Play(MpvNative api, string input, string output, string filter, string label, Action<bool, string> assert)
    {
        IntPtr mpv = api.mpv_create();
        assert(mpv != IntPtr.Zero, "libmpv starts");
        try
        {
            foreach (var (key, value) in new[] { ("config", "no"), ("ao", "pcm"), ("ao-pcm-file", output), ("vo", "null"), ("idle", "yes"),
                ("audio-channels", "7.1,5.1,stereo"), ("audio-format", "float"), ("pause", "yes"), ("keep-open", "no") })
                assert(api.mpv_set_option_string(mpv, key, value) >= 0, "mpv option " + key);
            assert(api.mpv_initialize(mpv) >= 0, "libmpv is ready");
            assert(api.Command(mpv, "af", "add", filter) >= 0, label + ": mpv takes the filter");
            // Again under the same label, as when a setting changes: still one
            assert(api.Command(mpv, "af", "add", filter) >= 0, label + ": mpv replaces the filter");
            assert((api.GetString(mpv, "af") ?? "").Split("auraSurround").Length == 2, label + ": one filter");
            assert(api.Command(mpv, "loadfile", input) >= 0, "mpv opens the file");
            api.mpv_set_property_string(mpv, "pause", "no");
            var clock = Stopwatch.StartNew();
            bool ended = false;
            while (!ended && clock.ElapsedMilliseconds < 30000)
            {
                IntPtr at = api.mpv_wait_event(mpv, 0.25);
                if (at == IntPtr.Zero) continue;
                var ev = System.Runtime.InteropServices.Marshal.PtrToStructure<MpvNative.MpvEvent>(at);
                ended = ev.EventId == MpvNative.EventEndFile;
            }
            assert(ended, label + ": played to the end");
            assert(api.Command(mpv, "af", "remove", WindowsSurround.Label) >= 0 && string.IsNullOrEmpty(api.GetString(mpv, "af")), label + ": and nothing is left of it");
        }
        finally { api.mpv_terminate_destroy(mpv); }
        return ReadFloatWav(File.ReadAllBytes(output), label, assert);
    }

    private static byte[] FloatWav(float[][] x, int hz, int mask)
    {
        int n = x.Length, size = n * x[0].Length * 4;
        using var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(60 + size); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(40);
        w.Write((short)-2); w.Write((short)n); w.Write(hz); w.Write(hz * n * 4); w.Write((short)(n * 4)); w.Write((short)32);
        w.Write((short)22); w.Write((short)32); w.Write(mask);
        w.Write(new Guid("00000003-0000-0010-8000-00aa00389b71").ToByteArray());
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(size);
        for (int i = 0; i < x[0].Length; i++) foreach (float[] c in x) w.Write(c[i]);
        return m.ToArray();
    }

    private static float[][] ReadFloatWav(byte[] b, string label, Action<bool, string> assert)
    {
        int channels = 0, bits = 0, at = 12;
        while (at + 8 <= b.Length)
        {
            string id = Encoding.ASCII.GetString(b, at, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at + 4));
            at += 8;
            if (id == "fmt ") { channels = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(at + 2)); bits = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(at + 14)); }
            if (id == "data")
            {
                assert(channels == 2 && bits == 32, $"{label}: two channels come out, {channels} of {bits} bit");
                int frames = (b.Length - at) / 8;
                var x = new[] { new float[frames], new float[frames] };
                for (int i = 0; i < frames; i++) for (int c = 0; c < 2; c++) x[c][i] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(at + i * 8 + c * 4));
                return x;
            }
            at += size + (size & 1);
        }
        throw new InvalidDataException("No sound in the file");
    }
}
