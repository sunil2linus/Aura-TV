using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>
/// How loud the sound is in each tenth of a second, for Auto Sync (js/osd.js, correlateVad; Android: Player.audioVadJson).
/// mpv's own filter measures what passes and changes nothing. It writes each value, with its time in the video, to the log.
/// </summary>
internal sealed partial class WindowsSpeech
{
    internal const string Label = "@auraSpeech";
    /// <summary>The difference from sample to sample: voices weigh more in it than bass and rumble.</summary>
    internal static string Filter(int hz) => Label + ":lavfi=[aformat=sample_fmts=fltp,asetnsamples=n=" + Math.Clamp(hz, 8000, 384000) / 10 +
        ":p=0,astats=metadata=1:reset=1:measure_perchannel=none:measure_overall=RMS_difference,ametadata=mode=print:key=lavfi.astats.Overall.RMS_difference]";
    private const int Step = 100, Keep = 1200;

    [GeneratedRegex(@"pts_time:(-?[0-9.]+)")] private static partial Regex Time();
    [GeneratedRegex(@"Overall\.RMS_difference=([0-9.]+)")] private static partial Regex Level();

    private readonly SortedList<long, int> _bins = new();
    private double _at = -1;

    public void Clear() { lock (_bins) { _bins.Clear(); _at = -1; } }

    /// <summary>One line of the log.</summary>
    public void Read(string line)
    {
        if (!line.Contains("ametadata", StringComparison.Ordinal)) return;
        lock (_bins)
        {
            if (Time().Match(line) is { Success: true } t && double.TryParse(t.Groups[1].Value, CultureInfo.InvariantCulture, out double at)) _at = at;
            else if (_at >= 0 && Level().Match(line) is { Success: true } l && double.TryParse(l.Groups[1].Value, CultureInfo.InvariantCulture, out double level))
            {
                long bin = (long)(_at * 1000) / Step * Step;
                _bins[bin] = Math.Max(_bins.GetValueOrDefault(bin), (int)Math.Min(255, Math.Round(level * 900)));
                while (_bins.Count > Keep) _bins.RemoveAt(0);
                _at = -1;
            }
        }
    }

    public string Json(bool passthrough, double positionMs)
    {
        lock (_bins) return JsonSerializer.Serialize(new { step = Step, passthrough, posMs = (long)positionMs, bins = _bins.Select(b => new[] { b.Key, b.Value }) });
    }
}
