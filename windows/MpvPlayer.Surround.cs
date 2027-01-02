namespace AuraTV;

/// <summary>Aura Surround in this player: see WindowsSurround. Nothing here touches the saved setting.</summary>
internal sealed partial class MpvPlayer
{
    private WindowsSurround.Settings _surroundSettings;
    private string _surroundAllowed = "";       // the output the viewer vouches for (spatial_unknown)
    private string _surroundFailure = "";       // for this video
    private string _activeSurround = "";        // the filter in mpv's chain, "" for none
    private WindowsSurround.Decision _surroundNow = new("ordinary", "off");
    // From the moment the video opened: a change of output opens it again (AudioRouteChanged)
    private string _surroundRoute = "unknown", _surroundSpatial = "unknown", _surroundEndpoint = "";
    private readonly Queue<long> _audioUnderruns = new();
    private long _surroundSince;

    private void SetSurround(string? spec)
    {
        var next = WindowsSurround.Settings.Parse(spec);
        if (next.On && !_surroundSettings.On) _surroundFailure = "";
        _surroundSettings = next;
        UpdateSurround();
    }

    private void ReadSurroundRoute(WindowsAudioProbe.AudioEndpointInfo ep)
    {
        _surroundEndpoint = ep.FriendlyName;
        _surroundRoute = ep.FormFactor is 8 or 9 ? "hdmi" : WindowsAudioProbe.IsHeadphone(ep) ? "headphones"
            : ep.DeviceId.Length == 0 ? "unknown" : "speaker";
        _surroundSpatial = ep.SpatialFormat switch { "Off" => "off", "Unknown" => "unknown", _ => "on" };
    }

    private void UpdateSurround()
    {
        lock (_lock)
        {
            if (!_available || _mpv == IntPtr.Zero) return;
            if (!_prepared) { RemoveSurround(); return; }
            ObjectState();
            string layout = _api.GetString(_mpv, "audio-params/channels") ?? "";
            int decoded = (int)_api.GetInt64(_mpv, "audio-params/channel-count");
            int hz = (int)_api.GetInt64(_mpv, "audio-params/samplerate");
            var facts = new WindowsSurround.Facts
            {
                On = _surroundSettings.On,
                Mode = _compareAtmos ? "objects" : _playingMode,
                Dry = _objectEngine && !_auraAtmos && SelectedAudioTrackHasAtmos(),
                Route = _surroundRoute,
                Objects = _objects.RendererReady,
                Spatial = _surroundSpatial,
                Allowed = _surroundEndpoint == _surroundAllowed,
                Live = _isLive,
                Failed = _surroundFailure,
                Source = (int)_api.GetInt64(_mpv, "current-tracks/audio/demux-channel-count"),
                Decoded = decoded,
                KnownLayout = decoded is not (6 or 8) || layout is "5.1" or "5.1(side)" or "7.1",
                Rate = hz
            };
            var before = _surroundNow;
            _surroundNow = WindowsSurround.Decide(facts);
            // Until the decoder has said what it delivers, there is nothing to make the filter for
            if (_surroundNow.Processor != "surround" || decoded == 0 || hz == 0) RemoveSurround();
            else
            {
                string key = $"{hz},{decoded},{_surroundSettings}";
                if (key != _activeSurround)
                {
                    int result;
                    // "add" puts a filter with the same label in the place of the old one
                    try { result = _api.Command(_mpv, "af", "add", WindowsSurround.Filter(hz, decoded, _surroundSettings)); }
                    catch (Exception e) when (e is InvalidDataException or KeyNotFoundException) { result = -1; }
                    if (result >= 0) { _activeSurround = key; _surroundSince = Environment.TickCount64; _audioUnderruns.Clear(); }
                    else FailSurround("renderer_error");
                }
            }
            if (before != _surroundNow)
                _log?.Invoke("AUDIO", $"surround={_surroundNow.Processor} reason={_surroundNow.Reason} source={facts.Source}ch decoded={layout} hz={hz}");
        }
    }

    private void RemoveSurround()
    {
        if (_activeSurround.Length == 0) return;
        _api.Command(_mpv, "af", "remove", WindowsSurround.Label);
        _activeSurround = "";
    }

    private void FailSurround(string reason)
    {
        RemoveSurround();
        _surroundFailure = reason;
        _surroundNow = new("ordinary", reason);
        _log?.Invoke("AUDIO", "surround stopped for this video: " + reason);
    }

    // mpv's own words, from its event thread. Both are only in the log.
    private void WatchSurround(string text)
    {
        bool failed = text.Contains("Disabling filter") && text.Contains("auraSurround");
        if (!failed && !text.Contains("Audio device underrun detected")) return;
        lock (_lock)
        {
            if (_activeSurround.Length == 0) return;
            if (failed) { FailSurround("renderer_error"); return; }
            long now = Environment.TickCount64;
            // Not the start, and not a slow network
            if (_buffering || now - _surroundSince < 5000) return;
            if (!CountUnderrun(_audioUnderruns, now)) return;
            FailSurround("underruns");
        }
    }

    /// <summary>Eight in ten seconds, as on Android.</summary>
    internal static bool CountUnderrun(Queue<long> seen, long now)
    {
        seen.Enqueue(now);
        while (seen.Count > 0 && now - seen.Peek() > 10000) seen.Dequeue();
        return seen.Count >= 8;
    }

    private object SurroundStatus()
    {
        lock (_lock)
        {
            return new
            {
                requested = _surroundSettings.On,
                output = _surroundEndpoint,
                eligible = _surroundNow.Processor == "surround",
                running = _activeSurround.Length > 0,
                processor = _surroundNow.Processor,
                reason = _surroundNow.Reason,
                channels = _activeSurround.Length > 0 ? (int)_api.GetInt64(_mpv, "audio-params/channel-count") : 0,
                bass = _surroundSettings.BassDb,
                latencyUs = WindowsSurround.LatencyUs
            };
        }
    }
}
