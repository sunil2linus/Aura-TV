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
        if (_activeBass != 0 && _api.Command(_mpv, "af", "remove", "@auraBass") < 0) return;
        _activeBass = 0;
        if (gain > 0 && _api.Command(_mpv, "af", "add", BassFilter(gain)) >= 0) _activeBass = gain;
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
        lock (_lock) SetBassFilter(0);
        ApplyAtmosDecoder();
        _api.mpv_set_property_string(_mpv, "aid", "no");
        return _api.mpv_set_property_string(_mpv, "aid", track) >= 0;
    }

    private int ActiveObjects() => RenderedObjectCount(_api.GetString(_mpv, "audio-codec-name") ?? "",
            _api.GetString(_mpv, "current-tracks/audio/decoder"),
            _api.GetString(_mpv, "current-tracks/audio/codec-profile"),
            (int)_api.GetInt64(_mpv, "audio-params/channel-count"));

    private void UpdateBass()
    {
        lock (_lock)
        {
            if (!_prepared || !_objectEngine || !_available || _mpv == IntPtr.Zero || (_bass == 0 && _activeBass == 0)) return;
            SetBassFilter(ActiveObjects() > 0 ? _bass : 0);
        }
    }
}
