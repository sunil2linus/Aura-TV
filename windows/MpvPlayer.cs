using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AuraTV;

/// <summary>Hardware-accelerated libmpv video engine implementing Aura TV's APLAndroid player contract.</summary>
internal sealed class MpvPlayer : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly Action<string, string, int> _emit;
    private readonly Action<int, int, int, int> _onRect;
    private readonly Func<bool> _isFullscreen;
    private readonly WindowsDisplayRefresh _displayRefresh = new();
    private readonly object _lock = new();

    private IntPtr _mpv;
    private Thread? _eventThread;
    private volatile bool _disposed;
    private volatile bool _available;
    private string _unavailableReason = "";

    private volatile int _session;
    private volatile bool _prepared;
    private volatile bool _wantPlay;
    private volatile bool _buffering;
    private volatile int _pendingSeekId;
    private double _durationSec;
    private double _positionSec;
    private double _volume = 1.0;
    private volatile bool _subsEnabled;
    private volatile string _pendingUrl = "";
    private readonly Dictionary<string, string> _pendingHeaders = new(StringComparer.OrdinalIgnoreCase);

    private volatile int _toneSessionId;
    private volatile bool _isHdrSource;
    private volatile string _hdrKind = "";
    private volatile string _activeMethod = "fit";
    private volatile string _audioMode = "spatial";
    private volatile string _audioDevice = "auto";
    private volatile string _sdrGamut = "bt709";
    private volatile string _afrMode = "seamless";
    private volatile string _pendingTone = "auto,75,0,22,0,0";
    private volatile int _activeTargetPeak = 135;
    private volatile bool _activeAdaptive = true;
    private double _lastVideoFps;
    private int _shaderSlot;

    private long _lastTimeEmitTicks;

    public bool IsAvailable => _available;
    public string UnavailableReason => _unavailableReason;

    public MpvPlayer(
        IntPtr videoHwnd,
        Action<string, string, int> emitEvent,
        Action<int, int, int, int> onRect,
        Func<bool>? isFullscreen = null)
    {
        _hwnd = videoHwnd;
        _emit = emitEvent;
        _onRect = onRect;
        _isFullscreen = isFullscreen ?? (() => false);
        InitMpv();
    }

    private void InitMpv()
    {
        try
        {
            WindowsAudioProbe.EnsureOpenAlHrtfConfig();
            _mpv = MpvNative.mpv_create();
            if (_mpv == IntPtr.Zero)
            {
                _unavailableReason = "mpv_create failed";
                return;
            }
            long wid = _hwnd.ToInt64();
            MpvNative.mpv_set_option(_mpv, "wid", MpvNative.FormatInt64, ref wid);
            MpvNative.mpv_set_option_string(_mpv, "vo", "gpu-next,gpu");
            MpvNative.mpv_set_option_string(_mpv, "hwdec", "auto-safe");
            MpvNative.mpv_set_option_string(_mpv, "gpu-context", "d3d11");
            MpvNative.mpv_set_option_string(_mpv, "target-colorspace-hint", "no");
            MpvNative.mpv_set_option_string(_mpv, "d3d11-output-format", "rgb10_a2");
            MpvNative.mpv_set_option_string(_mpv, "target-trc", "gamma2.2");
            MpvNative.mpv_set_option_string(_mpv, "target-prim", "bt.709");
            MpvNative.mpv_set_option_string(_mpv, "tone-mapping", "spline");
            MpvNative.mpv_set_option_string(_mpv, "gamut-mapping-mode", "perceptual");
            MpvNative.mpv_set_option_string(_mpv, "hdr-compute-peak", "yes");
            MpvNative.mpv_set_option_string(_mpv, "hdr-peak-percentile", "99.8");
            MpvNative.mpv_set_option_string(_mpv, "hdr-peak-decay-rate", "20");
            MpvNative.mpv_set_option_string(_mpv, "hdr-scene-threshold-low", "1");
            MpvNative.mpv_set_option_string(_mpv, "hdr-scene-threshold-high", "3");
            MpvNative.mpv_set_option_string(_mpv, "hdr-contrast-recovery", "0.3");
            MpvNative.mpv_set_option_string(_mpv, "hdr-contrast-smoothness", "3.5");
            MpvNative.mpv_set_option_string(_mpv, "target-peak", "135");
            MpvNative.mpv_set_option_string(_mpv, "dither-depth", "auto");
            MpvNative.mpv_set_option_string(_mpv, "dither", "fruit");
            MpvNative.mpv_set_option_string(_mpv, "video-sync", "display-resample");
            MpvNative.mpv_set_option_string(_mpv, "interpolation", "yes");
            MpvNative.mpv_set_option_string(_mpv, "tscale", "oversample");
            MpvNative.mpv_set_option_string(_mpv, "idle", "yes");
            MpvNative.mpv_set_option_string(_mpv, "keep-open", "no");
            MpvNative.mpv_set_option_string(_mpv, "osc", "no");
            MpvNative.mpv_set_option_string(_mpv, "osd-level", "0");
            MpvNative.mpv_set_option_string(_mpv, "input-default-bindings", "no");
            MpvNative.mpv_set_option_string(_mpv, "input-vo-keyboard", "no");
            MpvNative.mpv_set_option_string(_mpv, "ytdl", "no");
            MpvNative.mpv_set_option_string(_mpv, "sub-auto", "no");
            MpvNative.mpv_set_option_string(_mpv, "sid", "no");
            MpvNative.mpv_set_option_string(_mpv, "sub-visibility", "no");
            MpvNative.mpv_set_option_string(_mpv, "audio-client-name", "Aura TV");
            MpvNative.mpv_set_option_string(_mpv, "ao", "wasapi");
            MpvNative.mpv_set_option_string(_mpv, "audio-exclusive", "no");
            MpvNative.mpv_set_option_string(_mpv, "audio-spdif", "");
            MpvNative.mpv_set_option_string(_mpv, "audio-channels", "7.1,5.1,stereo");
            MpvNative.mpv_set_option_string(_mpv, "ad-lavc-ac3drc", "0");
            MpvNative.mpv_set_option_string(_mpv, "ad-lavc-downmix", "no");
            MpvNative.mpv_set_option_string(_mpv, "audio-swresample-o", "resampler=soxr,precision=28");
            MpvNative.mpv_set_option_string(_mpv, "audio-normalize-downmix", "yes");
            MpvNative.mpv_set_option_string(_mpv, "audio-pitch-correction", "yes");
            MpvNative.mpv_set_option_string(_mpv, "audio-stream-silence", "yes");
            MpvNative.mpv_set_option_string(_mpv, "gapless-audio", "yes");
            MpvNative.mpv_set_option_string(_mpv, "openal-direct-channels", "no");
            MpvNative.mpv_set_option_string(_mpv, "network-timeout", "20");
            MpvNative.mpv_set_option_string(_mpv, "cache", "yes");
            MpvNative.mpv_set_option_string(_mpv, "demuxer-max-bytes", "96MiB");
            MpvNative.mpv_set_option_string(_mpv, "demuxer-max-back-bytes", "32MiB");

            int err = MpvNative.mpv_initialize(_mpv);
            if (err < 0)
            {
                _unavailableReason = MpvNative.ErrorString(err);
                MpvNative.mpv_terminate_destroy(_mpv);
                _mpv = IntPtr.Zero;
                return;
            }

            MpvNative.mpv_observe_property(_mpv, 1, "time-pos", MpvNative.FormatDouble);
            MpvNative.mpv_observe_property(_mpv, 2, "duration", MpvNative.FormatDouble);
            MpvNative.mpv_observe_property(_mpv, 3, "paused-for-cache", MpvNative.FormatFlag);
            MpvNative.mpv_observe_property(_mpv, 4, "sub-text", MpvNative.FormatString);
            MpvNative.mpv_observe_property(_mpv, 5, "video-params/primaries", MpvNative.FormatString);
            MpvNative.mpv_observe_property(_mpv, 6, "video-params/gamma", MpvNative.FormatString);
            MpvNative.mpv_observe_property(_mpv, 7, "video-params/colormatrix", MpvNative.FormatString);

            _available = true;
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "aura-mpv-events" };
            _eventThread.Start();
        }
        catch (DllNotFoundException)
        {
            _unavailableReason = "mpv-2.dll not found next to AuraTV.exe";
        }
        catch (Exception ex)
        {
            _unavailableReason = ex.Message;
        }
    }

    public void OpenSession(string url, int session)
    {
        lock (_lock)
        {
            _session = session;
            _prepared = false;
            _wantPlay = false;
            _buffering = false;
            _durationSec = 0;
            _positionSec = 0;
            _pendingSeekId = 0;
            _pendingUrl = url ?? "";
            _pendingHeaders.Clear();
            _isHdrSource = false;
            _hdrKind = "";
            Volatile.Write(ref _lastVideoFps, 0);
        }
    }

    public void SetProperty(string key, string value)
    {
        if (string.IsNullOrEmpty(key)) return;
        lock (_lock)
        {
            if (key.Equals("USER_AGENT", StringComparison.OrdinalIgnoreCase))
            {
                _pendingHeaders["User-Agent"] = value;
            }
            else if (key.Equals("CUSTOM_HEADER", StringComparison.OrdinalIgnoreCase) && value.Contains(':'))
            {
                int idx = value.IndexOf(':');
                string hk = value[..idx].Trim();
                string hv = value[(idx + 1)..].Trim();
                if (!string.IsNullOrEmpty(hk)) _pendingHeaders[hk] = hv;
            }
            else if (key.Equals("AURA_SDR_TONE", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(value)) _pendingTone = value;
                if (_prepared) ApplyToneString(_pendingTone);
            }
            else if (key.Equals("AURA_SDR_GAMUT", StringComparison.OrdinalIgnoreCase))
            {
                SetSdrGamut(value);
            }
            else if (key.Equals("AURA_AFR", StringComparison.OrdinalIgnoreCase))
            {
                SetAfrMode(value);
            }
            else if (key.Equals("AURA_AUDIO_MODE", StringComparison.OrdinalIgnoreCase))
            {
                SetAudioMode(value, reloadNow: _prepared);
            }
            else if (key.Equals("AURA_AUDIO_DEVICE", StringComparison.OrdinalIgnoreCase))
            {
                SetAudioDevice(value, reloadNow: _prepared);
            }
        }
    }

    internal static string NormalizeSdrGamut(string? gamut)
    {
        string g = (gamut ?? "").Trim().ToLowerInvariant();
        return g switch
        {
            "bt2020" or "bt.2020" or "2020" => "bt2020",
            "p3" or "display-p3" or "display_p3" or "dci-p3" => "p3",
            _ => "bt709"
        };
    }

    internal static string MpvTargetPrimForGamut(string gamut) => NormalizeSdrGamut(gamut) switch
    {
        "bt2020" => "bt.2020",
        "p3" => "display-p3",
        _ => "bt.709"
    };

    internal static string GamutDisplayLabel(string gamut) => NormalizeSdrGamut(gamut) switch
    {
        "bt2020" => "BT.2020 G2.2 (10-bit)",
        "p3" => "Display-P3 G2.2 (10-bit)",
        _ => "Rec.709 G2.2 (10-bit)"
    };

    internal static string NormalizeAfrMode(string? mode)
    {
        string m = (mode ?? "").Trim().ToLowerInvariant();
        return m is "off" or "seamless" or "always" ? m : "seamless";
    }

    /// <summary>
    /// Maps Aura TV's SDR Paper White percentage (60..90%, default 75%) to libplacebo target-peak nits.
    /// Lower target-peak scales HDR diffuse white up into SDR output for bright, punchy projection on 0.6-gain screens.
    /// </summary>
    internal static int TargetPeakForPaperWhite(int whitePct)
    {
        int w = Math.Clamp(whitePct, 55, 90);
        // Piecewise anchor curve matching Android RgbToneMap's 75% paper-white look:
        // 60% -> 203 nits (reference), 75% -> 135 nits (Shield default parity), 90% -> 80 nits (max lift)
        double peak = w <= 75
            ? 203.0 - (w - 60.0) * ((203.0 - 135.0) / 15.0)
            : 135.0 - (w - 75.0) * ((135.0 - 80.0) / 15.0);
        return Math.Clamp((int)Math.Round(peak), 75, 220);
    }

    public void SetSdrGamut(string? gamut)
    {
        _sdrGamut = NormalizeSdrGamut(gamut);
        ApplyVideoPipelineInternal();
    }

    public void SetAfrMode(string? mode)
    {
        _afrMode = NormalizeAfrMode(mode);
        ApplyAfrInternal();
    }

    public void OnFullscreenChanged(bool fullscreen)
    {
        double fps = Volatile.Read(ref _lastVideoFps);
        if (!fullscreen)
            _displayRefresh.Restore();
        else if (_prepared && _afrMode == "always" && fps > 0)
            _displayRefresh.MatchFrameRate(_hwnd, fps);
    }

    private void ApplyVideoPipelineInternal()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        try
        {
            MpvNative.mpv_set_property_string(_mpv, "target-colorspace-hint", "no");
            MpvNative.mpv_set_property_string(_mpv, "target-trc", "gamma2.2");
            MpvNative.mpv_set_property_string(_mpv, "target-prim", MpvTargetPrimForGamut(_sdrGamut));
            MpvNative.mpv_set_property_string(_mpv, "tone-mapping", "spline");
            MpvNative.mpv_set_property_string(_mpv, "gamut-mapping-mode", "perceptual");
        }
        catch { }
    }

    private void ApplyAfrInternal()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        try
        {
            string m = _afrMode;
            if (m == "off")
            {
                _displayRefresh.Restore();
                MpvNative.mpv_set_property_string(_mpv, "video-sync", "audio");
                MpvNative.mpv_set_property_string(_mpv, "interpolation", "no");
            }
            else if (m == "always")
            {
                MpvNative.mpv_set_property_string(_mpv, "video-sync", "display-resample");
                MpvNative.mpv_set_property_string(_mpv, "interpolation", "no");
                double fps = Volatile.Read(ref _lastVideoFps);
                if (_prepared && _isFullscreen() && fps > 0)
                    _displayRefresh.MatchFrameRate(_hwnd, fps);
                else if (!_isFullscreen())
                    _displayRefresh.Restore();
            }
            else // "seamless": smooth 24p resampling with zero HDMI blackout
            {
                _displayRefresh.Restore();
                MpvNative.mpv_set_property_string(_mpv, "video-sync", "display-resample");
                MpvNative.mpv_set_property_string(_mpv, "interpolation", "yes");
                MpvNative.mpv_set_property_string(_mpv, "tscale", "oversample");
            }
        }
        catch { }
    }

    internal static string NormalizeAudioMode(string? mode)
    {
        string m = (mode ?? "").Trim().ToLowerInvariant();
        return m is "spatial" or "passthrough" or "hrtf" or "stereo" ? m : "spatial";
    }

    public string GetAudioMode() => _audioMode;
    public string GetAudioDevice() => _audioDevice;

    public void SetAudioMode(string? mode, bool reloadNow = true)
    {
        string norm = NormalizeAudioMode(mode);
        bool changed = !string.Equals(_audioMode, norm, StringComparison.Ordinal);
        _audioMode = norm;
        ApplyAudioSettingsInternal(reloadNow && changed);
    }

    public void SetAudioDevice(string? device, bool reloadNow = true)
    {
        string norm = string.IsNullOrWhiteSpace(device) ? "auto" : device.Trim();
        bool changed = !string.Equals(_audioDevice, norm, StringComparison.Ordinal);
        _audioDevice = norm;
        ApplyAudioSettingsInternal(reloadNow && changed);
    }

    private void ApplyAudioSettingsInternal(bool reloadNow)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        string mode = _audioMode;
        string dev = _audioDevice;
        try
        {
            if (mode == "hrtf")
            {
                WindowsAudioProbe.EnsureOpenAlHrtfConfig();
                MpvNative.mpv_set_property_string(_mpv, "ao", "openal,wasapi");
                MpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                MpvNative.mpv_set_property_string(_mpv, "audio-spdif", "");
                MpvNative.mpv_set_property_string(_mpv, "audio-channels", "7.1,5.1,stereo");
                MpvNative.mpv_set_property_string(_mpv, "openal-direct-channels", "no");
                MpvNative.mpv_set_property_string(_mpv, "audio-device", "openal");
            }
            else if (mode == "passthrough")
            {
                MpvNative.mpv_set_property_string(_mpv, "ao", "wasapi");
                MpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "yes");
                MpvNative.mpv_set_property_string(_mpv, "audio-spdif", "ac3,eac3,dts,dts-hd,truehd");
                MpvNative.mpv_set_property_string(_mpv, "audio-channels", "7.1,5.1,stereo");
                MpvNative.mpv_set_property_string(_mpv, "audio-device", dev);
            }
            else if (mode == "stereo")
            {
                MpvNative.mpv_set_property_string(_mpv, "ao", "wasapi");
                MpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                MpvNative.mpv_set_property_string(_mpv, "audio-spdif", "");
                MpvNative.mpv_set_property_string(_mpv, "audio-channels", "stereo");
                MpvNative.mpv_set_property_string(_mpv, "audio-device", dev);
            }
            else // "spatial" — WASAPI shared 7.1 float into Windows Spatial Sound (Dolby Atmos for Headphones / DTS:X / Sonic)
            {
                MpvNative.mpv_set_property_string(_mpv, "ao", "wasapi");
                MpvNative.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                MpvNative.mpv_set_property_string(_mpv, "audio-spdif", "");
                MpvNative.mpv_set_property_string(_mpv, "audio-channels", "7.1,5.1,stereo");
                MpvNative.mpv_set_property_string(_mpv, "audio-device", dev);
            }

            if (reloadNow)
                MpvNative.Command(_mpv, "ao-reload");
        }
        catch { }
    }

    public string AudioDevicesJson()
    {
        var list = new List<object>
        {
            new { name = "auto", description = "Auto (Windows Default)" }
        };
        if (_available && _mpv != IntPtr.Zero)
        {
            try
            {
                string? raw = MpvNative.GetString(_mpv, "audio-device-list");
                if (!string.IsNullOrEmpty(raw))
                {
                    using var doc = JsonDocument.Parse(raw);
                    foreach (var d in doc.RootElement.EnumerateArray())
                    {
                        string name = d.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                        string desc = d.TryGetProperty("description", out var dp) ? (dp.GetString() ?? "") : "";
                        if (!name.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.IsNullOrWhiteSpace(desc)) desc = name;
                        list.Add(new { name, description = desc });
                    }
                }
            }
            catch { }
        }
        return JsonSerializer.Serialize(list);
    }

    public string AudioStatusJson()
    {
        string mode = _audioMode;
        string dev = _audioDevice;
        var probe = WindowsAudioProbe.Probe(mode == "hrtf" || dev == "auto" ? null : dev);
        string currentAo = "";
        string outCh = "";
        string outFmt = "";
        int outRate = 0;
        if (_available && _mpv != IntPtr.Zero)
        {
            try
            {
                currentAo = MpvNative.GetString(_mpv, "current-ao") ?? "";
                outCh = MpvNative.GetString(_mpv, "audio-out-params/channels") ?? "";
                outFmt = MpvNative.GetString(_mpv, "audio-out-params/format") ?? "";
                outRate = (int)MpvNative.GetInt64(_mpv, "audio-out-params/samplerate");
            }
            catch { }
        }
        bool passthroughActive = outFmt.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase);
        return JsonSerializer.Serialize(new
        {
            mode,
            device = dev,
            endpointName = probe.FriendlyName,
            spatialActive = probe.SpatialActive,
            maxDynamicObjects = probe.MaxDynamicObjects,
            hasHeightChannels = probe.HasHeightChannels,
            currentAo,
            outChannels = outCh,
            outFormat = outFmt,
            outRate,
            passthroughActive
        });
    }

    public void Prepare()
    {
        int sess;
        string url;
        Dictionary<string, string> headers;
        lock (_lock)
        {
            sess = _session;
            url = _pendingUrl;
            headers = new Dictionary<string, string>(_pendingHeaders);
        }

        if (!_available || _mpv == IntPtr.Zero)
        {
            _emit("error", JsonSerializer.Serialize("MPV_UNAVAILABLE: " + _unavailableReason), sess);
            return;
        }
        if (string.IsNullOrWhiteSpace(url))
        {
            _emit("error", JsonSerializer.Serialize("EMPTY_URL"), sess);
            return;
        }

        try
        {
            if (headers.TryGetValue("User-Agent", out string? ua) && !string.IsNullOrEmpty(ua))
            {
                MpvNative.mpv_set_property_string(_mpv, "user-agent", ua);
            }
            else
            {
                MpvNative.mpv_set_property_string(_mpv, "user-agent", "AuraTV/1.5 (Windows)");
            }

            var extra = headers.Where(kv => !kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                               .Select(kv => $"{kv.Key}: {kv.Value}")
                               .ToList();
            MpvNative.mpv_set_property_string(_mpv, "http-header-fields", extra.Count > 0 ? string.Join(",", extra) : "");
            MpvNative.mpv_set_property_string(_mpv, "pause", "yes");
            MpvNative.mpv_set_property_string(_mpv, "sid", "no");
            MpvNative.mpv_set_property_string(_mpv, "sub-visibility", "no");
            _subsEnabled = false;
            ApplyVideoPipelineInternal();
            ApplyAfrInternal();
            ApplyAudioSettingsInternal(reloadNow: false);
            ApplyMethodInternal(_activeMethod);
            int result = MpvNative.Command(_mpv, "loadfile", url, "replace");
            if (result < 0) _emit("error", JsonSerializer.Serialize(MpvNative.ErrorString(result)), sess);
        }
        catch (Exception ex)
        {
            _emit("error", JsonSerializer.Serialize(ex.Message), sess);
        }
    }

    public void Play()
    {
        _wantPlay = true;
        if (_available && _mpv != IntPtr.Zero)
            MpvNative.mpv_set_property_string(_mpv, "pause", "no");
    }

    public void Pause()
    {
        _wantPlay = false;
        if (_available && _mpv != IntPtr.Zero)
            MpvNative.mpv_set_property_string(_mpv, "pause", "yes");
    }

    public void Stop()
    {
        _wantPlay = false;
        _prepared = false;
        _durationSec = 0;
        _positionSec = 0;
        Volatile.Write(ref _lastVideoFps, 0);
        _displayRefresh.Restore();
        if (_available && _mpv != IntPtr.Zero)
            MpvNative.Command(_mpv, "stop");
    }

    public void Close()
    {
        lock (_lock)
        {
            _session++;
            _prepared = false;
            _wantPlay = false;
            _durationSec = 0;
            _positionSec = 0;
            _pendingUrl = "";
            _toneSessionId = 0;
            Volatile.Write(ref _lastVideoFps, 0);
        }
        _displayRefresh.Restore();
        if (_available && _mpv != IntPtr.Zero)
            MpvNative.Command(_mpv, "stop");
    }

    public void Seek(long ms, int id)
    {
        _pendingSeekId = id;
        double sec = Math.Max(0, ms) / 1000.0;
        _positionSec = sec;
        if (_available && _mpv != IntPtr.Zero)
        {
            MpvNative.Command(_mpv, "seek", sec.ToString("0.###", CultureInfo.InvariantCulture), "absolute");
        }
    }

    public double DurationMs() { double d = Volatile.Read(ref _durationSec); return d > 0 ? d * 1000.0 : 0; }
    public double PositionMs() { double p = Volatile.Read(ref _positionSec); return p > 0 ? p * 1000.0 : 0; }

    public void SetRect(int x, int y, int w, int h) => _onRect(x, y, w, h);

    public void SetMethod(string method)
    {
        _activeMethod = string.IsNullOrEmpty(method) ? "fit" : method;
        ApplyMethodInternal(_activeMethod);
    }

    private void ApplyMethodInternal(string method)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        string m = method.ToLowerInvariant();
        if (m.Contains("full") || m == "fill")
        {
            MpvNative.mpv_set_property_string(_mpv, "keepaspect", "yes");
            MpvNative.mpv_set_property_string(_mpv, "panscan", "1.0");
        }
        else if (m.Contains("auto") || m == "auto")
        {
            MpvNative.mpv_set_property_string(_mpv, "keepaspect", "yes");
            MpvNative.mpv_set_property_string(_mpv, "panscan", "0.0");
        }
        else
        {
            MpvNative.mpv_set_property_string(_mpv, "keepaspect", "yes");
            MpvNative.mpv_set_property_string(_mpv, "panscan", "0.0");
        }
    }

    public void SetVolume(double vol01)
    {
        double v = Math.Clamp(vol01, 0.0, 1.0);
        Volatile.Write(ref _volume, v);
        if (_available && _mpv != IntPtr.Zero)
        {
            double mpvVol = v * 100.0;
            MpvNative.mpv_set_property(_mpv, "volume", MpvNative.FormatDouble, ref mpvVol);
        }
    }

    public double GetVolume() => Volatile.Read(ref _volume);

    public void SetSubtitles(bool on)
    {
        _subsEnabled = on;
        if (_available && _mpv != IntPtr.Zero)
            MpvNative.mpv_set_property_string(_mpv, "sub-visibility", on ? "yes" : "no");
    }

    public void SetSubtitleDelay(long ms)
    {
        if (_available && _mpv != IntPtr.Zero)
        {
            double sec = ms / 1000.0;
            MpvNative.mpv_set_property(_mpv, "sub-delay", MpvNative.FormatDouble, ref sec);
        }
    }

    public void SetAudioDelay(long ms)
    {
        if (_available && _mpv != IntPtr.Zero)
        {
            double sec = ms / 1000.0;
            MpvNative.mpv_set_property(_mpv, "audio-delay", MpvNative.FormatDouble, ref sec);
        }
    }

    public void SelectTrack(string type, int index)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        string t = (type ?? "").ToUpperInvariant();
        if (t == "AUDIO")
            MpvNative.mpv_set_property_string(_mpv, "aid", index > 0 ? index.ToString(CultureInfo.InvariantCulture) : "auto");
        else if (t == "TEXT")
        {
            if (index > 0)
            {
                MpvNative.mpv_set_property_string(_mpv, "sid", index.ToString(CultureInfo.InvariantCulture));
                MpvNative.mpv_set_property_string(_mpv, "sub-visibility", "yes");
                _subsEnabled = true;
            }
            else
            {
                MpvNative.mpv_set_property_string(_mpv, "sid", "no");
                MpvNative.mpv_set_property_string(_mpv, "sub-visibility", "no");
                _subsEnabled = false;
            }
        }
        else if (t == "VIDEO")
            MpvNative.mpv_set_property_string(_mpv, "vid", index > 0 ? index.ToString(CultureInfo.InvariantCulture) : "auto");
    }

    public string TracksJson()
    {
        if (!_available || _mpv == IntPtr.Zero) return "[]";
        try
        {
            string? raw = MpvNative.GetString(_mpv, "track-list");
            if (string.IsNullOrEmpty(raw)) return "[]";
            using var doc = JsonDocument.Parse(raw);
            var list = new List<object>();
            foreach (var tr in doc.RootElement.EnumerateArray())
            {
                string kind = tr.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                string avType = kind == "audio" ? "AUDIO" : kind == "sub" ? "TEXT" : kind == "video" ? "VIDEO" : "";
                if (string.IsNullOrEmpty(avType)) continue;
                int id = tr.TryGetProperty("id", out var idp) ? idp.GetInt32() : 0;
                string lang = tr.TryGetProperty("lang", out var lp) ? (lp.GetString() ?? "") : "";
                string title = tr.TryGetProperty("title", out var tlp) ? (tlp.GetString() ?? "") : "";
                string codec = tr.TryGetProperty("codec", out var cp) ? (cp.GetString() ?? "") : "";
                int ch = tr.TryGetProperty("demux-channel-count", out var chp) ? chp.GetInt32() : 0;
                long br = tr.TryGetProperty("demux-bitrate", out var brp) && brp.ValueKind == JsonValueKind.Number ? brp.GetInt64() : 0;
                bool isAtmos = title.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                            || title.Contains("joc", StringComparison.OrdinalIgnoreCase);
                var extra = new Dictionary<string, object>
                {
                    ["language"] = lang,
                    ["track_lang"] = lang,
                    ["name"] = title,
                    ["fourCC"] = codec,
                    ["codec"] = codec
                };
                if (ch > 0) extra["channels"] = ch;
                if (br > 0) extra["bitrate"] = br;
                if (isAtmos) extra["atmos"] = true;
                list.Add(new
                {
                    type = avType,
                    index = id,
                    extra_info = JsonSerializer.Serialize(extra)
                });
            }
            return JsonSerializer.Serialize(list);
        }
        catch { return "[]"; }
    }

    public string CurrentTracksJson()
    {
        if (!_available || _mpv == IntPtr.Zero) return "[]";
        try
        {
            string? raw = MpvNative.GetString(_mpv, "track-list");
            if (string.IsNullOrEmpty(raw)) return "[]";
            using var doc = JsonDocument.Parse(raw);
            var list = new List<object>();
            foreach (var tr in doc.RootElement.EnumerateArray())
            {
                bool sel = tr.TryGetProperty("selected", out var sp) && sp.ValueKind == JsonValueKind.True;
                if (!sel) continue;
                string kind = tr.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                string avType = kind == "audio" ? "AUDIO" : kind == "sub" ? "TEXT" : kind == "video" ? "VIDEO" : "";
                if (string.IsNullOrEmpty(avType)) continue;
                int id = tr.TryGetProperty("id", out var idp) ? idp.GetInt32() : 0;
                list.Add(new { type = avType, index = id });
            }
            return JsonSerializer.Serialize(list);
        }
        catch { return "[]"; }
    }

    public int ToneSession() => _prepared && _available ? _toneSessionId : 0;
    public string ToneMode() => _prepared && _available ? (_isHdrSource ? "hdr" : "sdr") : "";

    public bool AdjustTone(int session, string values)
    {
        if (!_available || _mpv == IntPtr.Zero || session <= 0 || session != _toneSessionId) return false;
        if (!string.IsNullOrWhiteSpace(values)) _pendingTone = values;
        ApplyToneString(values);
        return true;
    }

    /// <summary>
    /// Generates a lightweight libplacebo OUTPUT hook implementing the exact true-black-preserving
    /// shadow recovery toe, midtone bell, and relative gamma trim from Android's RgbToneMap.java.
    /// </summary>
    internal static string BuildHdrTrimGlsl(int shadows, int mid, int gamma10)
    {
        double uShadows = Math.Clamp(shadows, 0, 3) * 0.85;
        double uMid = Math.Clamp(mid, -3, 3) * 0.40;
        double uGamma = Math.Clamp(gamma10, 18, 25) / 22.0;
        return string.Format(
            CultureInfo.InvariantCulture,
            """
            //!HOOK OUTPUT
            //!BIND HOOKED
            //!DESC Aura TV Shadow Recovery, Midtone & Gamma Trim

            vec4 hook() {{
                vec4 color = HOOKED_texOff(0);
                vec3 c = clamp(color.rgb, 0.0, 1.0);
                vec3 lin = pow(max(c, vec3(1e-6)), vec3(2.2));
                float gray = dot(lin, vec3(0.2627, 0.6780, 0.0593));
                if (gray > 1e-5) {{
                    float scale = 1.0;
                    float uShadows = {0:0.####};
                    if (uShadows > 0.001) {{
                        float toe = 1.0 + 36.0 * gray;
                        float lift = 1.0 + uShadows * (1.0 - gray) / (toe * toe);
                        gray *= lift;
                        scale *= lift;
                    }}
                    float uMid = {1:0.####};
                    if (abs(uMid) > 0.001) {{
                        float m = 1.0 + uMid * gray * (1.0 - gray) * (1.0 - gray);
                        gray *= m;
                        scale *= m;
                    }}
                    float uGamma = {2:0.####};
                    if (abs(uGamma - 1.0) > 0.001) {{
                        float trim = pow(max(1e-5, gray), uGamma - 1.0);
                        scale *= trim;
                    }}
                    lin = clamp(lin * scale, 0.0, 1.0);
                    c = pow(max(lin, vec3(1e-6)), vec3(1.0 / 2.2));
                    c = mix(vec3(0.0), c, step(vec3(1e-6), lin));
                }}
                return vec4(c, color.a);
            }}
            """,
            uShadows, uMid, uGamma);
    }

    private void ApplyHdrTrimShader(int shadows, int mid, int gamma10)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        if (shadows == 0 && mid == 0 && gamma10 == 22)
        {
            MpvNative.mpv_set_property_string(_mpv, "glsl-shaders", "");
            return;
        }
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV");
            Directory.CreateDirectory(dir);
            // Alternate between two filenames so libmpv immediately recompiles on live slider changes.
            int slot = Interlocked.Increment(ref _shaderSlot) & 1;
            string path = Path.Combine(dir, slot == 0 ? "aura-hdr-trim-a.glsl" : "aura-hdr-trim-b.glsl");
            File.WriteAllText(path, BuildHdrTrimGlsl(shadows, mid, gamma10));
            MpvNative.mpv_set_property_string(_mpv, "glsl-shaders", path);
        }
        catch { }
    }

    private void ApplyToneString(string values)
    {
        if (!_available || _mpv == IntPtr.Zero || string.IsNullOrWhiteSpace(values)) return;
        try
        {
            string[] v = values.Split(',');
            if (_isHdrSource)
            {
                // Keep SDR enhancement properties neutral during HDR/DV tone-mapping.
                double zero = 0.0;
                MpvNative.mpv_set_property(_mpv, "sharpen", MpvNative.FormatDouble, ref zero);
                MpvNative.mpv_set_property(_mpv, "contrast", MpvNative.FormatDouble, ref zero);
                MpvNative.mpv_set_property(_mpv, "saturation", MpvNative.FormatDouble, ref zero);
                MpvNative.mpv_set_property(_mpv, "gamma", MpvNative.FormatDouble, ref zero);
                MpvNative.mpv_set_property_string(_mpv, "deband", "no");

                bool adaptive = v.Length < 1 || !v[0].Equals("fixed", StringComparison.OrdinalIgnoreCase);
                int white = v.Length >= 2 && int.TryParse(v[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int wp) ? Math.Clamp(wp, 55, 90) : 75;
                int shadows = v.Length >= 3 && int.TryParse(v[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sp) ? Math.Clamp(sp, 0, 3) : 0;
                int gamma10 = v.Length >= 4 && int.TryParse(v[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gp) ? Math.Clamp(gp, 18, 25) : 22;
                int mid = v.Length >= 5 && int.TryParse(v[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mp) ? Math.Clamp(mp, -3, 3) : 0;

                int peak = TargetPeakForPaperWhite(white);
                _activeAdaptive = adaptive;
                _activeTargetPeak = peak;

                MpvNative.mpv_set_property_string(_mpv, "hdr-compute-peak", adaptive ? "yes" : "no");
                MpvNative.mpv_set_property_string(_mpv, "target-peak", peak.ToString(CultureInfo.InvariantCulture));
                MpvNative.mpv_set_property_string(_mpv, "hdr-contrast-recovery", adaptive ? "0.3" : "0.15");
                ApplyHdrTrimShader(shadows, mid, gamma10);
            }
            else
            {
                // SDR source: remove any HDR trim shader and apply SDR Cinema Enhancement controls.
                MpvNative.mpv_set_property_string(_mpv, "glsl-shaders", "");
                int detail = v.Length >= 10 && int.TryParse(v[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dp) ? Math.Clamp(dp, 0, 100) : 0;
                int contrast = v.Length >= 10 && int.TryParse(v[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cp) ? Math.Clamp(cp, 0, 100) : 0;
                int vibrance = v.Length >= 10 && int.TryParse(v[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out int vp) ? Math.Clamp(vp, 0, 100) : 0;
                int deband = v.Length >= 10 && int.TryParse(v[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dbp) ? Math.Clamp(dbp, 0, 100) : 0;
                double sharp = detail * 0.012;
                double cont = contrast * 0.12;
                double sat = vibrance * 0.18;
                double zero = 0.0;
                MpvNative.mpv_set_property(_mpv, "sharpen", MpvNative.FormatDouble, ref sharp);
                MpvNative.mpv_set_property(_mpv, "contrast", MpvNative.FormatDouble, ref cont);
                MpvNative.mpv_set_property(_mpv, "saturation", MpvNative.FormatDouble, ref sat);
                MpvNative.mpv_set_property(_mpv, "gamma", MpvNative.FormatDouble, ref zero);
                if (deband > 0)
                {
                    int thresh = 24 + (int)Math.Round(deband * 0.40);
                    MpvNative.mpv_set_property_string(_mpv, "deband", "yes");
                    MpvNative.mpv_set_property_string(_mpv, "deband-iterations", "2");
                    MpvNative.mpv_set_property_string(_mpv, "deband-threshold", thresh.ToString(CultureInfo.InvariantCulture));
                    MpvNative.mpv_set_property_string(_mpv, "deband-range", "16");
                    MpvNative.mpv_set_property_string(_mpv, "deband-grain", "16");
                }
                else
                {
                    MpvNative.mpv_set_property_string(_mpv, "deband", "no");
                }
            }
        }
        catch { }
    }

    public string StatsJson()
    {
        if (!_available || _mpv == IntPtr.Zero) return "{}";
        try
        {
            int w = (int)MpvNative.GetInt64(_mpv, "video-params/w");
            int h = (int)MpvNative.GetInt64(_mpv, "video-params/h");
            double fps = MpvNative.GetDouble(_mpv, "container-fps");
            if (fps <= 0) fps = MpvNative.GetDouble(_mpv, "estimated-vf-fps");
            string vcodec = MpvNative.GetString(_mpv, "video-codec") ?? "";
            string acodec = MpvNative.GetString(_mpv, "audio-codec-name") ?? "";
            string acodecDesc = MpvNative.GetString(_mpv, "audio-codec") ?? "";
            string hwdec = MpvNative.GetString(_mpv, "hwdec-current") ?? "software";
            string primaries = MpvNative.GetString(_mpv, "video-params/primaries") ?? "";
            string gamma = MpvNative.GetString(_mpv, "video-params/gamma") ?? "";
            string matrix = MpvNative.GetString(_mpv, "video-params/colormatrix") ?? "";
            double sigPeak = MpvNative.GetDouble(_mpv, "video-params/sig-peak");
            long vbr = MpvNative.GetInt64(_mpv, "video-bitrate");
            long abr = MpvNative.GetInt64(_mpv, "audio-bitrate");
            int ch = (int)MpvNative.GetInt64(_mpv, "audio-params/channel-count");
            int rate = (int)MpvNative.GetInt64(_mpv, "audio-params/samplerate");
            string currentAo = MpvNative.GetString(_mpv, "current-ao") ?? "";
            string outCh = MpvNative.GetString(_mpv, "audio-out-params/channels") ?? "";
            string outFmt = MpvNative.GetString(_mpv, "audio-out-params/format") ?? "";
            int outRate = (int)MpvNative.GetInt64(_mpv, "audio-out-params/samplerate");
            long dropped = MpvNative.GetInt64(_mpv, "frame-drop-count");
            double buffered = MpvNative.GetDouble(_mpv, "demuxer-cache-duration");

            string hdr = DetectHdrKind(gamma, matrix, sigPeak);
            string gamutShort = _sdrGamut == "bt2020" ? "BT.2020" : _sdrGamut == "p3" ? "Display-P3" : "Rec.709";
            uint swHz = _displayRefresh.ActiveSwitchedHz;
            string afrTag = swHz > 0 ? $" · {swHz} Hz" : (_afrMode == "seamless" ? " · Smooth 24p" : "");
            string sdrOutput = string.IsNullOrEmpty(hdr)
                ? $"libmpv 10-bit D3D11 ({gamutShort} SDR{afrTag})"
                : $"libmpv 10-bit libplacebo spline ({hdr} -> {gamutShort} SDR, {_activeTargetPeak} nit{(_activeAdaptive ? ", Adaptive" : "")}{afrTag})";

            string mode = _audioMode;
            string dev = _audioDevice;
            var probe = WindowsAudioProbe.Probe(mode == "hrtf" || dev == "auto" ? null : dev);
            string audioOutput = FormatAudioOutputSummary(mode, currentAo, outCh, outFmt, outRate, probe);
            bool trackAtmos = acodecDesc.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                           || SelectedAudioTrackHasAtmos();

            var o = new Dictionary<string, object>
            {
                ["w"] = w,
                ["h"] = h,
                ["fps"] = Math.Round(fps, 2),
                ["vcodec"] = vcodec,
                ["vdec"] = $"libmpv ({hwdec})",
                ["acodec"] = acodec,
                ["channels"] = ch,
                ["rate"] = rate,
                ["vbitrate"] = vbr,
                ["abitrate"] = abr,
                ["dropped"] = dropped,
                ["buffered"] = Math.Round(buffered, 1),
                ["sdrOutput"] = sdrOutput,
                ["sdrColor"] = GamutDisplayLabel(_sdrGamut),
                ["audioOutput"] = audioOutput,
                ["audioSpatial"] = probe.SpatialActive
            };
            if (trackAtmos) o["audioAtmos"] = true;
            if (!string.IsNullOrEmpty(hdr)) o["hdr"] = hdr;
            if (!string.IsNullOrEmpty(primaries)) o["sdrDetection"] = $"{primaries} / {(string.IsNullOrEmpty(gamma) ? "sdr" : gamma)}";
            return JsonSerializer.Serialize(o);
        }
        catch { return "{}"; }
    }

    internal static string DetectHdrKind(string? gamma, string? colormatrix, double sigPeak)
    {
        string g = gamma ?? "";
        string m = colormatrix ?? "";
        if (m.Contains("dolby", StringComparison.OrdinalIgnoreCase) || g.Contains("dolby", StringComparison.OrdinalIgnoreCase))
            return "Dolby Vision";
        if (g.Equals("pq", StringComparison.OrdinalIgnoreCase)) return "HDR10";
        if (g.Equals("hlg", StringComparison.OrdinalIgnoreCase)) return "HLG";
        if (sigPeak > 1.05) return "HDR10";
        return "";
    }

    private bool SelectedAudioTrackHasAtmos()
    {
        try
        {
            string? raw = MpvNative.GetString(_mpv, "track-list");
            if (string.IsNullOrEmpty(raw)) return false;
            using var doc = JsonDocument.Parse(raw);
            foreach (var tr in doc.RootElement.EnumerateArray())
            {
                if (!tr.TryGetProperty("selected", out var sp) || sp.ValueKind != JsonValueKind.True) continue;
                string kind = tr.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                if (kind != "audio") continue;
                string title = tr.TryGetProperty("title", out var tlp) ? (tlp.GetString() ?? "") : "";
                if (title.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("joc", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    internal static string FormatAudioOutputSummary(
        string mode,
        string currentAo,
        string outChannels,
        string outFormat,
        int outRate,
        WindowsAudioProbe.AudioEndpointInfo probe)
    {
        string ep = string.IsNullOrWhiteSpace(probe.FriendlyName) ? "Windows Default" : probe.FriendlyName;
        string khz = outRate >= 1000 ? $"{Math.Round(outRate / 100.0) / 10.0:0.#} kHz" : "";

        if (outFormat.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase))
        {
            string bsCodec = outFormat["spdif-".Length..].ToUpperInvariant();
            return $"WASAPI Exclusive · Bitstream ({bsCodec}) · {ep}";
        }

        if (currentAo.Equals("openal", StringComparison.OrdinalIgnoreCase) || mode == "hrtf")
        {
            string ch = string.IsNullOrEmpty(outChannels) ? "7.1" : outChannels;
            return $"OpenAL Soft · {ch} -> 3D Binaural HRTF · {ep}";
        }

        string chLabel = string.IsNullOrEmpty(outChannels) ? (mode == "stereo" ? "Stereo" : "7.1") : outChannels;
        string fmtLabel = outFormat switch
        {
            "float" => "32-bit float",
            "s32" => "32-bit",
            "s24" => "24-bit",
            "s16" => "16-bit",
            _ => outFormat
        };
        string chain = string.Join(" ", new[] { chLabel, fmtLabel, khz }.Where(s => !string.IsNullOrEmpty(s)));

        if (mode == "passthrough")
            return $"WASAPI Exclusive · {chain} · {ep}";

        if (mode == "stereo")
            return $"WASAPI Shared · {chain} · {ep}";

        string spatialTag = probe.SpatialActive
            ? "Windows Spatial Audio Active"
            : "Spatial Off in Windows Sound";
        return $"WASAPI Shared · {chain} · {spatialTag} ({ep})";
    }

    private void EventLoop()
    {
        while (!_disposed && _mpv != IntPtr.Zero)
        {
            IntPtr evPtr = MpvNative.mpv_wait_event(_mpv, 0.25);
            if (evPtr == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(evPtr);
            if (ev.EventId == MpvNative.EventNone) continue;
            if (ev.EventId == MpvNative.EventShutdown) break;

            int sess = _session;
            switch (ev.EventId)
            {
                case MpvNative.EventFileLoaded:
                    _durationSec = MpvNative.GetDouble(_mpv, "duration");
                    string gamma = MpvNative.GetString(_mpv, "video-params/gamma") ?? "";
                    string matrix = MpvNative.GetString(_mpv, "video-params/colormatrix") ?? "";
                    double sigPeak = MpvNative.GetDouble(_mpv, "video-params/sig-peak");
                    _hdrKind = DetectHdrKind(gamma, matrix, sigPeak);
                    _isHdrSource = !string.IsNullOrEmpty(_hdrKind);
                    double fps = MpvNative.GetDouble(_mpv, "container-fps");
                    if (fps <= 0) fps = MpvNative.GetDouble(_mpv, "estimated-vf-fps");
                    Volatile.Write(ref _lastVideoFps, fps);
                    _toneSessionId = sess;
                    _prepared = true;
                    ApplyVideoPipelineInternal();
                    ApplyToneString(_pendingTone);
                    ApplyAfrInternal();
                    _emit("prepared", "null", sess);
                    if (_wantPlay) MpvNative.mpv_set_property_string(_mpv, "pause", "no");
                    break;

                case MpvNative.EventPlaybackRestart:
                    if (_pendingSeekId != 0)
                    {
                        int sid = _pendingSeekId;
                        _pendingSeekId = 0;
                        _emit("seeked", sid.ToString(CultureInfo.InvariantCulture), sess);
                    }
                    if (_buffering)
                    {
                        _buffering = false;
                        _emit("buffering", "false", sess);
                    }
                    break;

                case MpvNative.EventEndFile:
                    if (ev.Data != IntPtr.Zero)
                    {
                        var ef = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(ev.Data);
                        if (ef.Reason == MpvNative.EndFileReasonEof)
                            _emit("ended", "null", sess);
                        else if (ef.Reason == MpvNative.EndFileReasonError)
                            _emit("error", JsonSerializer.Serialize(MpvNative.ErrorString(ef.Error)), sess);
                    }
                    break;

                case MpvNative.EventPropertyChange:
                    if (ev.Data == IntPtr.Zero) break;
                    var prop = Marshal.PtrToStructure<MpvNative.MpvEventProperty>(ev.Data);
                    string name = Marshal.PtrToStringUTF8(prop.Name) ?? "";
                    if (name == "time-pos" && prop.Format == MpvNative.FormatDouble && prop.Data != IntPtr.Zero)
                    {
                        double t = Marshal.PtrToStructure<double>(prop.Data);
                        _positionSec = t;
                        long now = Environment.TickCount64;
                        if (_prepared && now - _lastTimeEmitTicks >= 400)
                        {
                            _lastTimeEmitTicks = now;
                            _emit("time", ((long)(t * 1000.0)).ToString(CultureInfo.InvariantCulture), sess);
                        }
                    }
                    else if (name == "duration" && prop.Format == MpvNative.FormatDouble && prop.Data != IntPtr.Zero)
                    {
                        _durationSec = Marshal.PtrToStructure<double>(prop.Data);
                    }
                    else if (name == "paused-for-cache" && prop.Format == MpvNative.FormatFlag && prop.Data != IntPtr.Zero)
                    {
                        bool b = Marshal.ReadInt32(prop.Data) != 0;
                        if (b != _buffering)
                        {
                            _buffering = b;
                            _emit("buffering", b ? "true" : "false", sess);
                        }
                    }
                    else if (name == "sub-text" && _subsEnabled && prop.Format == MpvNative.FormatString && prop.Data != IntPtr.Zero)
                    {
                        IntPtr sp = Marshal.ReadIntPtr(prop.Data);
                        string txt = sp != IntPtr.Zero ? (Marshal.PtrToStringUTF8(sp) ?? "") : "";
                        _emit("subtitle", JsonSerializer.Serialize(txt), sess);
                    }
                    else if ((name == "video-params/gamma" || name == "video-params/colormatrix") && _prepared)
                    {
                        string g = MpvNative.GetString(_mpv, "video-params/gamma") ?? "";
                        string m = MpvNative.GetString(_mpv, "video-params/colormatrix") ?? "";
                        double pk = MpvNative.GetDouble(_mpv, "video-params/sig-peak");
                        string kind = DetectHdrKind(g, m, pk);
                        bool nextHdr = !string.IsNullOrEmpty(kind);
                        if (nextHdr != _isHdrSource || !string.Equals(kind, _hdrKind, StringComparison.Ordinal))
                        {
                            _hdrKind = kind;
                            _isHdrSource = nextHdr;
                            ApplyToneString(_pendingTone);
                        }
                    }
                    break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _available = false;
        _displayRefresh.Dispose();
        IntPtr m = _mpv;
        if (m != IntPtr.Zero)
        {
            // mpv_wait_event returns a pointer owned by the handle. Let the reader
            // finish consuming it before the UI thread releases native memory.
            try { MpvNative.mpv_wakeup(m); } catch { }
            _eventThread?.Join();
            _mpv = IntPtr.Zero;
            try { MpvNative.mpv_terminate_destroy(m); } catch { }
        }
    }
}
