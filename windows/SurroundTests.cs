namespace AuraTV;

/// <summary>Runs in the Windows self-tests and, without Windows, in tools/qa/windows/portable.</summary>
internal static class SurroundTests
{
    internal static void Run(Action<bool, string> assert)
    {
        using (var reader = new StreamReader(typeof(SurroundTests).Assembly.GetManifestResourceStream("AuraTV.SurroundPolicy.tsv")!))
        {
            int cases = 0;
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith('#') || line.Trim().Length == 0) continue;
                string[] p = line.Split('\t');
                var got = WindowsSurround.Decide(Facts(p.Length > 2 ? p[2].Trim() : ""));
                assert(got.Processor == p[0] && got.Reason == (p.Length > 1 ? p[1].Trim() : ""), $"Surround policy \"{line}\" gave {got}");
                cases++;
            }
            assert(cases > 40, "The surround policy table was read");
        }

        assert(WindowsSurround.Settings.Parse("auto,wide,direct,4") == new WindowsSurround.Settings(true, true, true, 4), "Surround setting");
        assert(WindowsSurround.Settings.Parse("auto,wide,direct,99").BassDb == 6 && WindowsSurround.Settings.Parse("auto,,,x").BassDb == 0, "Surround bass is bounded");
        foreach (string? bad in new[] { null, "", "on", "auto;quit", "off,wide" })
            assert(!WindowsSurround.Settings.Parse(bad).On, $"\"{bad}\" leaves surround off");

        foreach (int hz in new[] { 44100, 48000, 88200, 96000 })
            foreach (int ch in new[] { 6, 8 })
            {
                var s = WindowsSurround.Settings.Parse("auto,normal,front,3");
                float[][] k = WindowsSurround.Responses(hz, ch, s);
                double Energy(int c) => k[c].Sum(v => (double)v * v);
                // channel c: left ear k[c], right ear k[ch + c]
                for (int c = 0; c < ch; c += c == 0 ? 4 : 2)
                {
                    assert(Energy(c) > 2 * Energy(ch + c), $"{ch}/{hz}: channel {c} is on the left");
                    assert(k[c].SequenceEqual(k[ch + c + 1]) && k[ch + c].SequenceEqual(k[c + 1]), $"{ch}/{hz}: channel {c + 1} mirrors it");
                }
                assert(k[2].SequenceEqual(k[ch + 2]) && Energy(2) > 0, "The center is in the middle");
                assert(k[3].SequenceEqual(k[ch + 3]) && k[3][0] == WindowsSurround.Gain(ch) && k[3].Skip(1).All(v => v == 0), "The LFE once, equal in both ears");
                string g = WindowsSurround.Graph(hz, ch, s);
                assert(g.Length < 65000 && !g.Contains(' '), "The filter has an address FFmpeg can read");
                assert(g.Split("bass=").Length == 2 && g.Contains("volume=-3dB") && g.IndexOf("bass=") < g.IndexOf("alimiter="), "Bass once, before the limiter");
                assert(!WindowsSurround.Graph(hz, ch, s with { BassDb = 0 }).Contains("bass="), "No bass filter at 0");
            }
        // On the left of the head for the front pair too
        var wide = WindowsSurround.Responses(48000, 6, new(true, true, false, 0));
        assert(!wide[0].SequenceEqual(WindowsSurround.Responses(48000, 6, new(true, false, false, 0))[0]), "Wide moves the fronts");

        string f = WindowsSurround.Filter(48000, 6, new(true, false, false, 0));
        string graph = f[(f.IndexOf('%', f.IndexOf('%') + 1) + 1)..];
        assert(f.StartsWith($"@auraSurround:lavfi=graph=%{graph.Length}%lowpass="), "mpv gets the filter's length");
    }

    private static WindowsSurround.Facts Facts(string changes)
    {
        var f = new WindowsSurround.Facts { On = true, Route = "headphones", Source = 6, Decoded = 6, Rate = 48000 };
        foreach (string change in changes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = change.Split('=');
            string v = kv[1];
            f = kv[0] switch
            {
                "on" => f with { On = v == "1" }, "mode" => f with { Mode = v }, "dry" => f with { Dry = v == "1" },
                "route" => f with { Route = v }, "objects" => f with { Objects = v == "1" }, "spatial" => f with { Spatial = v },
                "allowed" => f with { Allowed = v == "1" }, "live" => f with { Live = v == "1" }, "failed" => f with { Failed = v },
                "source" => f with { Source = int.Parse(v) }, "decoded" => f with { Decoded = int.Parse(v) },
                "knownLayout" => f with { KnownLayout = v == "1" }, "rate" => f with { Rate = int.Parse(v) },
                "capable" => f with { Capable = v == "1" }, "capableWithSdr" => f with { CapableWithSdr = v == "1" },
                "sdr" => f with { Sdr = v == "1" },
                _ => throw new InvalidDataException(change)
            };
        }
        return f;
    }
}
