namespace AuraTV;

internal sealed partial class MpvPlayer
{
    private string _playingMode = "auto", _playingDevice = "auto", _playingOutput = "spatial";
    private WindowsAudioProbe.AudioEndpointInfo? _lastEndpoint;
    private string? _lastEndpointKey;
    private long _lastEndpointTime;
    private WindowsAudioProbe.AudioEndpointInfo CurrentEndpoint(string? device)
    {
        long now = Environment.TickCount64;
        if (_lastEndpoint == null || device != _lastEndpointKey || now - _lastEndpointTime >= 1800)
        {
            _lastEndpoint = WindowsAudioProbe.Probe(device);
            _lastEndpointKey = device;
            _lastEndpointTime = now;
        }
        return _lastEndpoint;
    }

    private string _autoMode = "spatial", _autoFormats = "", _route = "", _candidate = "";
    private volatile int _bass, _activeBass;
    private bool _compareAtmos;
    private string EffectiveAudioMode => _compareAtmos ? "objects" : _audioMode == "auto" ? _autoMode : _audioMode;

    private static string RouteKey(WindowsAudioProbe.AudioEndpointInfo ep) =>
        ep.DeviceId + "|" + ep.SpatialFormat + "|" + WindowsObjectAudio.State;

    private void SelectAutomaticOutput()
    {
        var ep = WindowsAudioProbe.Probe(_audioDevice, queryFormats: true);
        ReadSurroundRoute(ep);
        _compareAtmos = _compareAtmos && CanCompareAtmos(ep, _isLive);
        _autoMode = WindowsAudioProbe.AutomaticMode(ep, WindowsObjectAudio.State == "ready", _isLive);
        _autoFormats = ep.Bitstreams;
        _route = RouteKey(ep);
        _candidate = "";
    }

    internal static bool CanCompareAtmos(WindowsAudioProbe.AudioEndpointInfo ep, bool live) =>
        !live && ep.FormFactor is not (8 or 9) && WindowsAudioProbe.IsHeadphone(ep);

    public bool AudioRouteChanged()
    {
        using var access = new EngineAccess(_engineGate);
        if (!_prepared || _disposed) return false;
        if (_playingMode != _audioMode || _playingDevice != _audioDevice) return true;
        if (_audioMode != "auto" && !_compareAtmos) return false;
        var ep = CurrentEndpoint(_audioDevice);
        string key = RouteKey(ep);
        // Debounce endpoint churn while a USB or HDMI device connects.
        if (ep.DeviceId.Length == 0 || key == _route) { _candidate = ""; return false; }
        if (key != _candidate) { _candidate = key; return false; }
        _candidate = "";
        return true;
    }

    // A stereo low shelf after binaural rendering. Trim the input by the
    // shelf gain so a full-scale bass tone keeps its original peak level.
    internal static string BassFilter(int gain) => gain is >= 1 and <= 6
        ? $"@auraBass:lavfi=[volume=-{gain}dB,bass=f=90:t=q:w=0.707:g={gain}]" : "";

    private void SetBassFilter(int gain)
    {
        if (_activeBass == gain) return;
        // "add" puts a filter with the same label in the place of the old one: never two, and no moment without it
        int result = gain > 0 ? _api.Command(_mpv, "af", "add", BassFilter(gain)) : _api.Command(_mpv, "af", "remove", "@auraBass");
        if (result >= 0) _activeBass = gain;
    }

    // "Aura Atmos" On / Off. The object engine holds both decoders: only the audio track opens again, at the
    // same moment, and the picture goes on. False: the standard engine is loaded, the page opens the file again.
    private volatile bool _auraAtmos = true;

    private void ApplyAtmosDecoder()
    {
        if (_objectEngine) _api.mpv_set_property_string(_mpv, "ad", _auraAtmos ? "orender" : "");
    }

    public bool SetAuraAtmos(bool on)
    {
        using var access = new EngineAccess(_engineGate);
        _auraAtmos = on;
        if (!_objectEngine || !_prepared || !_available || _mpv == IntPtr.Zero) return false;
        string? track = _api.GetString(_mpv, "aid");
        if (string.IsNullOrEmpty(track) || track is "no" or "auto") return false;
        lock (_lock) { _objects.Reset(); SetBassFilter(0); _listening = false; RemoveSurround(); }
        ApplyAtmosDecoder();
        _api.mpv_set_property_string(_mpv, "aid", "no");
        return _api.mpv_set_property_string(_mpv, "aid", track) >= 0;
    }

    private readonly WindowsObjectEvidence _objects = new();
    private static readonly string[] ObjectProperties =
    [
        "current-tracks/audio/id", "current-tracks/audio/decoder", "current-tracks/audio/codec-profile", "audio-params/channel-count",
        "audio-params/samplerate", "audio-params/channels"
    ];

    private (bool Ready, bool Confirmed, int? Count) ObjectState()
    {
        lock (_lock)
        {
            if (!_prepared || !_objectEngine || !_available || _mpv == IntPtr.Zero || !_auraAtmos) _objects.Reset();
            else _objects.Observe(_session, _api.GetString(_mpv, "current-tracks/audio/id"),
                _api.GetString(_mpv, "audio-codec-name"),
                _api.GetString(_mpv, "current-tracks/audio/decoder"),
                _api.GetString(_mpv, "current-tracks/audio/codec-profile"),
                (int)_api.GetInt64(_mpv, "audio-params/channel-count"));
            return (_objects.RendererReady, _objects.Confirmed, _objects.Count);
        }
    }

    private void UpdateBass()
    {
        lock (_lock)
        {
            if (!_prepared || !_objectEngine || !_available || _mpv == IntPtr.Zero) return;
            ObjectState();
            SetBassFilter(_objects.Bass(_bass));
        }
    }

    private void UpdateAudioFilters()
    {
        UpdateBass();
        UpdateSurround();
    }
}
