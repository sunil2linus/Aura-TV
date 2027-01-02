using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>
/// What is known about Atmos objects on the audio track that plays. The object count moves with the film and is 0 in
/// places, so a count alone says nothing about the track: objects seen once stay confirmed until the track, the file
/// or the decoder changes. No Windows or libmpv in here (tools/qa/windows/portable runs its tests).
/// </summary>
internal sealed class WindowsObjectEvidence
{
    private int _session = -1;
    private string _track = "";

    /// <summary>The object renderer makes the sound of this track, for headphones.</summary>
    public bool RendererReady { get; private set; }
    /// <summary>Objects were seen in this track by the renderer.</summary>
    public bool Confirmed { get; private set; }
    /// <summary>Objects right now, null while nothing has been measured.</summary>
    public int? Count { get; private set; }

    public void Reset()
    {
        _session = -1;
        _track = "";
        RendererReady = Confirmed = false;
        Count = null;
    }

    /// <summary>mpv says each of these separately and, around a seek or a track change, some not at all.</summary>
    public void Observe(int session, string? track, string? codec, string? decoder, string? profile, int channels)
    {
        track ??= "";
        if (session != _session || track != _track)
        {
            Reset();
            _session = session;
            _track = track;
        }
        if (track.Length == 0) return;
        // Another decoder or a speaker layout is a fact. An empty answer is only "not known yet".
        if ((!string.IsNullOrEmpty(decoder) && decoder != "orender") || channels is not (0 or 2) ||
            (!string.IsNullOrEmpty(codec) && codec is not ("truehd" or "eac3")))
        {
            RendererReady = Confirmed = false;
            Count = null;
            return;
        }
        int? measured = Measure(codec, decoder, profile, channels);
        RendererReady = decoder == "orender" && channels == 2;
        if (measured == null) return;
        Count = measured;
        if (measured > 0) Confirmed = true;
    }

    // Only the renderer publishes a measured count. A filename or track
    // title saying Atmos cannot establish that objects were decoded.
    internal static int? Measure(string? codec, string? decoder, string? profile, int channels)
    {
        if (decoder != "orender" || codec is not ("truehd" or "eac3") || channels != 2 ||
            string.IsNullOrEmpty(profile)) return null;
        var match = Regex.Match(profile, @"\b([0-9]+) objects?\b");
        return match.Success && int.TryParse(match.Groups[1].Value, out int count) ? count : 0;
    }

    /// <summary>The low shelf belongs to rendered objects only. Quiet scenes keep it: taking it off there changes the level.</summary>
    public int Bass(int wanted) => Confirmed ? Math.Clamp(wanted, 0, 6) : 0;
}

/// <summary>Headphones or not, from what Windows says about an output.</summary>
internal static class WindowsHeadphones
{
    // Windows calls many Bluetooth speakers "Headphones", both as a type and in the name
    private static readonly string[] Speakers =
    [
        " jbl charge ", " jbl flip ", " jbl xtreme ", " jbl pulse ", " jbl clip ", " jbl go ", " boombox ", " partybox ",
        " marshall emberton ", " emberton ", " marshall willen ", " marshall middleton ", " marshall acton ",
        " marshall stanmore ", " marshall woburn ", " marshall kilburn ", " marshall stockwell ", " sonos roam ", " sonos move ",
        " ue boom ", " megaboom ", " wonderboom ", " soundlink flex ", " soundlink mini ", " soundlink micro ", " soundlink revolve ",
        " soundbar ", " nakamichi "
    ];
    // Wireless receivers often say "Speakers" as their type: the model name decides
    private static readonly string[] Models =
    [
        " headphone ", " headphones ", " headset ", " earphone ", " earphones ", " earbud ", " earbuds ", " buds ", " buds2 ",
        " buds3 ", " airpods ", " rig 900 ", " wh 1000x", " wf 1000x", " maxwell ", " arctis ", " inzone ", " sonos ace ",
        " marshall major ", " marshall monitor ", " akg n700"
    ];

    internal static bool Is(uint form, string? name)
    {
        // SPDIF and HDMI carry a receiver or a television, whatever a monitor is called
        if (form is 8 or 9) return false;
        string words = " " + Regex.Replace((name ?? "").ToLowerInvariant(), "[^a-z0-9]+", " ").Trim() + " ";
        if (Speakers.Any(words.Contains)) return false;
        return form is 3 or 5 || Models.Any(words.Contains);
    }
}
