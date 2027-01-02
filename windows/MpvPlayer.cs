using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AuraTV;

/// <summary>Hardware-accelerated libmpv video engine implementing Aura TV's APLAndroid player contract.</summary>
internal sealed partial class MpvPlayer : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly Action<string, string, int> _emit;
    private readonly Action<int, int, int, int> _onRect;
    private readonly Func<bool> _isFullscreen;
    private readonly Action<string, string>? _log;
    private readonly WindowsDisplayRefresh _displayRefresh = new();
    private readonly WindowsGpuProbe.GpuInfo _gpuInfo = WindowsGpuProbe.ProbePreferred();
    private readonly object _lock = new();
    // Serialize bridge/native calls with handle replacement. The reader owns
    // the current handle until Join and must never wait for this gate.
    private readonly object _engineGate = new();
    private readonly ref struct EngineAccess
    {
        private readonly object _gate;
        public EngineAccess(object gate) { _gate = gate; Monitor.Enter(gate); }
        public void Dispose() => Monitor.Exit(_gate);
    }

    private MpvNative _api = null!;
    private volatile bool _objectEngine;
    private volatile bool _stopReader;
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
    private long _startMs;
    private readonly Dictionary<string, string> _pendingHeaders = new(StringComparer.OrdinalIgnoreCase);

    private const string DefaultToneString = "auto,75,0,22,0,0";

    private volatile int _toneSessionId;
    private volatile bool _isLive;
    private volatile bool _sessionHasTone;
    private volatile bool _isHdrSource;
    private volatile bool _mpvPicture;
    private bool _splitSdr;
    private volatile bool _customDvMapping;
    private volatile bool _dvDisplayMapping;
    private volatile bool _baseLayer;
    private volatile string _hdrKind = "";
    private volatile string _activeMethod = "fit";
    private volatile string _audioMode = "auto";
    private volatile string _audioDevice = "auto";
    private WindowsSoundstage.StageProfile _audioStage = WindowsSoundstage.Default;
    private volatile string _sdrGamut = "bt709";
    private volatile string _afrMode = "seamless";
    private volatile string _pendingTone = DefaultToneString;
    private volatile int _activeTargetPeak = 135;
    private volatile bool _activeAdaptive = true;
    private volatile bool _activeComputePeak;
    private volatile int _activeSdrTier;
    private volatile bool _activeSdrEnhance;
    private volatile string _confirmedSwapchainFormat = "";
    private volatile string _confirmedSwapchainColorspace = "";
    private volatile string _lastShaderError = "";
    private double _lastVideoFps;
    private readonly PictureFiles _shaders = new();

    private long _lastTimeEmitTicks;

    public bool IsAvailable => _available;
    /// <summary>What the channel with sound introduces itself as</summary>
    public string Agent { get { lock (_lock) return _pendingHeaders.TryGetValue("User-Agent", out string? ua) && ua.Length > 0 ? ua : "AuraTV/1.5 (Windows)"; } }
    public string UnavailableReason => _unavailableReason;
    internal string LastShaderError => _lastShaderError;
    internal WindowsGpuProbe.GpuInfo GpuInfo => _gpuInfo;

    public MpvPlayer(
        IntPtr videoHwnd,
        Action<string, string, int> emitEvent,
        Action<int, int, int, int> onRect,
        Func<bool>? isFullscreen = null,
        Action<string, string>? log = null)
    {
        _hwnd = videoHwnd;
        _emit = emitEvent;
        _onRect = onRect;
        _isFullscreen = isFullscreen ?? (() => false);
        _log = log;
        _afrMode = ResolveAfr("auto", _gpuInfo.IsLowPowerIntegrated);
        InitMpv();
    }

    internal static bool ShouldUseHdrComputePeak(bool adaptiveRequested, string? hdrKind, bool lowPowerGpu)
    {
        if (!adaptiveRequested || lowPowerGpu) return false;
        // Dolby Vision streams carry per-frame dynamic RPU metadata natively in libplacebo;
        // running a 4K compute-shader histogram on top adds a redundant pass and D3D11 UAV sync barrier.
        if (string.Equals(hdrKind, "Dolby Vision", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    internal static bool ShouldUseInterpolation(string? afrMode, bool lowPowerGpu)
        => string.Equals(NormalizeAfrMode(afrMode), "seamless", StringComparison.Ordinal) && !lowPowerGpu;

    internal static double ParseVoPassesMs(string? voPassesJson, string group = "fresh")
    {
        if (string.IsNullOrWhiteSpace(voPassesJson)) return -1;
        try
        {
            using var doc = JsonDocument.Parse(voPassesJson);
            if (!doc.RootElement.TryGetProperty(group, out var fresh) || fresh.ValueKind != JsonValueKind.Array)
                return -1;
            double totalNs = 0;
            int count = 0;
            foreach (var pass in fresh.EnumerateArray())
            {
                if (pass.TryGetProperty("avg", out var avg) && avg.TryGetDouble(out double ns) && ns > 0)
                {
                    totalNs += ns;
                    count++;
                }
            }
            return count > 0 ? Math.Round(totalNs / 1_000_000.0, 2) : -1;
        }
        catch { return -1; }
    }

    private void InitMpv(MpvNative? objects = null)
    {
        try
        {
            _stopReader = false;
            _objectEngine = objects != null;
            _api = objects ?? MpvNative.Default.Value;
            WindowsAudioProbe.EnsureOpenAlHrtfConfig();
            _mpv = _api.mpv_create();
            if (_mpv == IntPtr.Zero)
            {
                _unavailableReason = "mpv_create failed";
                return;
            }
            bool lowGpu = _gpuInfo.IsLowPowerIntegrated;
            string shaderCacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AuraTV", "shader-cache");
            try { Directory.CreateDirectory(shaderCacheDir); } catch { }

            long wid = _hwnd.ToInt64();
            _api.mpv_set_option(_mpv, "wid", MpvNative.FormatInt64, ref wid);
            _api.mpv_set_option_string(_mpv, "vo", "gpu-next,gpu");
            _api.mpv_set_option_string(_mpv, "hwdec", "d3d11va,auto-safe");
            _api.mpv_set_option_string(_mpv, "vd-lavc-dr", "yes");
            _api.mpv_set_option_string(_mpv, "gpu-context", "d3d11");
            if (_gpuInfo.SelectAdapter && _api.mpv_set_option_string(_mpv, "d3d11-adapter", _gpuInfo.AdapterName) < 0)
                _log?.Invoke("MPV", "Preferred D3D11 adapter unavailable, using system default");
            _api.mpv_set_option_string(_mpv, "d3d11-flip", "yes");
            _api.mpv_set_option_string(_mpv, "swapchain-depth", "3");
            _api.mpv_set_option_string(_mpv, "gpu-shader-cache", "yes");
            _api.mpv_set_option_string(_mpv, "gpu-shader-cache-dir", shaderCacheDir);
            // Fast 4K pipeline: hardware bilinear chroma upscaling eliminates 2 full-4K Lanczos passes (~24% GPU savings)
            // and hdr-contrast-recovery=0 eliminates 3 full-4K blur-pyramid passes (~20% GPU savings).
            _api.mpv_set_option_string(_mpv, "cscale", "bilinear");
            _api.mpv_set_option_string(_mpv, "dscale", "bilinear");
            _api.mpv_set_option_string(_mpv, "scale", lowGpu ? "bilinear" : "spline36");
            if (lowGpu) _api.mpv_set_option_string(_mpv, "fbo-format", "rgb10_a2");
            _api.mpv_set_option_string(_mpv, "target-colorspace-hint", "no");
            _api.mpv_set_option_string(_mpv, "d3d11-output-format", "rgb10_a2");
            _api.mpv_set_option_string(_mpv, "target-trc", "gamma2.2");
            _api.mpv_set_option_string(_mpv, "target-prim", "bt.709");
            _api.mpv_set_option_string(_mpv, "tone-mapping", "spline");
            _api.mpv_set_option_string(_mpv, "gamut-mapping-mode", "perceptual");
            _api.mpv_set_option_string(_mpv, "hdr-compute-peak", lowGpu ? "no" : "yes");
            _api.mpv_set_option_string(_mpv, "hdr-peak-percentile", "99.8");
            _api.mpv_set_option_string(_mpv, "hdr-peak-decay-rate", "20");
            _api.mpv_set_option_string(_mpv, "hdr-scene-threshold-low", "1");
            _api.mpv_set_option_string(_mpv, "hdr-scene-threshold-high", "3");
            _api.mpv_set_option_string(_mpv, "hdr-contrast-recovery", "0");
            _api.mpv_set_option_string(_mpv, "target-peak", "135");
            _api.mpv_set_option_string(_mpv, "dither-depth", "auto");
            _api.mpv_set_option_string(_mpv, "dither", lowGpu ? "ordered" : "fruit");
            _api.mpv_set_option_string(_mpv, "video-sync", lowGpu ? "audio" : "display-resample");
            _api.mpv_set_option_string(_mpv, "interpolation", lowGpu ? "no" : "yes");
            _api.mpv_set_option_string(_mpv, "tscale", "oversample");
            _api.mpv_set_option_string(_mpv, "idle", "yes");
            _api.mpv_set_option_string(_mpv, "keep-open", "no");
            _api.mpv_set_option_string(_mpv, "osc", "no");
            _api.mpv_set_option_string(_mpv, "osd-level", "0");
            _api.mpv_set_option_string(_mpv, "input-default-bindings", "no");
            _api.mpv_set_option_string(_mpv, "input-vo-keyboard", "no");
            _api.mpv_set_option_string(_mpv, "ytdl", "no");
            _api.mpv_set_option_string(_mpv, "sub-auto", "no");
            _api.mpv_set_option_string(_mpv, "sid", "no");
            _api.mpv_set_option_string(_mpv, "sub-visibility", "no");
            _api.mpv_set_option_string(_mpv, "audio-client-name", "Aura TV");
            _api.mpv_set_option_string(_mpv, "ao", "wasapi");
            _api.mpv_set_option_string(_mpv, "audio-exclusive", "no");
            _api.mpv_set_option_string(_mpv, "audio-spdif", "");
            _api.mpv_set_option_string(_mpv, "audio-channels", "7.1,5.1,stereo");
            _api.mpv_set_option_string(_mpv, "ad-lavc-ac3drc", "0");
            _api.mpv_set_option_string(_mpv, "ad-lavc-downmix", "no");
            // The optional engine's FFmpeg is built without libsoxr.
            if (!_objectEngine) _api.mpv_set_option_string(_mpv, "audio-swresample-o", "resampler=soxr,precision=20");
            _api.mpv_set_option_string(_mpv, "audio-normalize-downmix", "yes");
            _api.mpv_set_option_string(_mpv, "audio-pitch-correction", "yes");
            _api.mpv_set_option_string(_mpv, "audio-stream-silence", "yes");
            _api.mpv_set_option_string(_mpv, "gapless-audio", _objectEngine ? "weak" : "yes");
            _api.mpv_set_option_string(_mpv, "openal-direct-channels", "no");
            _api.mpv_set_option_string(_mpv, "network-timeout", "20");
            _api.mpv_set_option_string(_mpv, "cache", "yes");
            _api.mpv_set_option_string(_mpv, "demuxer-max-bytes", "192MiB");
            _api.mpv_set_option_string(_mpv, "demuxer-max-back-bytes", "48MiB");

            if (_objectEngine) WindowsObjectAudio.Configure(_api, _mpv, _audioStage);
            int err = _api.mpv_initialize(_mpv);
            if (err < 0)
            {
                _unavailableReason = _api.ErrorString(err);
                _api.mpv_terminate_destroy(_mpv);
                _mpv = IntPtr.Zero;
                return;
            }

            _api.mpv_observe_property(_mpv, 1, "time-pos", MpvNative.FormatDouble);
            _api.mpv_observe_property(_mpv, 2, "duration", MpvNative.FormatDouble);
            _api.mpv_observe_property(_mpv, 3, "paused-for-cache", MpvNative.FormatFlag);
            _api.mpv_observe_property(_mpv, 4, "sub-text", MpvNative.FormatString);
            _api.mpv_observe_property(_mpv, 5, "video-params/primaries", MpvNative.FormatString);
            _api.mpv_observe_property(_mpv, 6, "video-params/gamma", MpvNative.FormatString);
            _api.mpv_observe_property(_mpv, 7, "video-params/colormatrix", MpvNative.FormatString);
            _api.mpv_observe_property(_mpv, 8, "container-fps", MpvNative.FormatDouble);
            _api.mpv_observe_property(_mpv, 9, "current-tracks/video/dolby-vision-profile", MpvNative.FormatInt64);
            _api.mpv_observe_property(_mpv, 10, "current-tracks/sub/codec", MpvNative.FormatString);
            // The renderer says what it found some packets after the file opened, and again on every other track
            for (int i = 0; i < ObjectProperties.Length; i++)
                _api.mpv_observe_property(_mpv, (ulong)(11 + i), ObjectProperties[i], MpvNative.FormatString);
            _api.mpv_request_log_messages(_mpv, "v");

            _unavailableReason = "";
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

    /// <summary>Something is playing, paused or about to start.</summary>
    public bool HasMedia => _prepared || _wantPlay;

    public void OpenSession(string url, int session)
    {
        using var access = new EngineAccess(_engineGate);
        lock (_lock)
        {
            _guard.Reset();
            ClearLut();
            _lastDropReport = 0;
            _lastReportTicks = Environment.TickCount64;
            _session = session;
            _prepared = false;
            _wantPlay = false;
            _buffering = false;
            _durationSec = 0;
            _positionSec = 0;
            _pendingSeekId = 0;
            _pendingUrl = url ?? "";
            _startMs = 0;
            _pendingHeaders.Clear();
            _compareAtmos = false;
            _isLive = false;
            _splitSdr = _mpvPicture = _baseLayer = _dvDisplayMapping = _customDvMapping = false;
            _sessionHasTone = false;
            _pendingTone = DefaultToneString;
            _isHdrSource = false;
            _hdrKind = "";
            _activeTargetPeak = 135;
            _activeAdaptive = true;
            _activeSdrTier = 0;
            _activeSdrEnhance = false;
            Volatile.Write(ref _lastVideoFps, 0);
        }
    }

    public void SetProperty(string key, string value)
    {
        using var access = new EngineAccess(_engineGate);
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
            else if (key.Equals("AURA_START_MS", StringComparison.OrdinalIgnoreCase))
            {
                _startMs = long.TryParse(value, out long ms) ? Math.Max(0, ms) : 0;
            }
            else if (key.Equals("AURA_IS_LIVE", StringComparison.OrdinalIgnoreCase))
            {
                _isLive = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (key == "AURA_WIN_DV_MAPPING" && !_isLive)
            {
                _customDvMapping = value == "custom";
                if (_prepared && _hdrKind == "Dolby Vision") RestoreRequestedPicture();
            }
            else if (key == "AURA_WIN_PICTURE" && !_isLive)
            {
                bool useMpv = value == "mpv";
                if (_mpvPicture == useMpv) return;
                _splitSdr = false;
                _mpvPicture = useMpv;
                if (_prepared) RestoreRequestedPicture();
            }
            else if (key == "AURA_WIN_BASE_LAYER" && !_isLive && _prepared)
            {
                // Never strip metadata from a DV-only stream. Only Profile 7 has
                // a known HDR10 base here. Leave other video filters untouched.
                bool enable = value == "1";
                if (_baseLayer == enable || !CanCompareBaseLayer()) return;
                if (_api.mpv_set_property_string(_mpv, "file-local-options/vf",
                    enable ? BaseLayerFilter : "") >= 0)
                {
                    _baseLayer = enable;
                    RefreshPictureSource();
                }
            }
            else if (key.Equals("AURA_SDR_TONE", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    _pendingTone = value;
                    _sessionHasTone = true;
                }
                if (_prepared && !_isLive)
                {
                    if (!_isHdrSource) _guard.RestoreSdr();
                    ApplyToneString(_pendingTone);
                }
            }
            else if (key.Equals("AURA_SDR_GAMUT", StringComparison.OrdinalIgnoreCase))
            {
                SetSdrGamut(value);
            }
            else if (key.Equals("AURA_HDR_GUARD", StringComparison.OrdinalIgnoreCase))
            {
                SetGuardMode(value);
            }
            else if (key.Equals("AURA_AFR", StringComparison.OrdinalIgnoreCase))
            {
                SetAfrMode(value);
            }
            else if (key.Equals("AURA_INSTALL_OBJECT_AUDIO", StringComparison.OrdinalIgnoreCase))
            {
                if (value == "install") WindowsObjectAudio.Install();
            }
            else if (key.Equals("AURA_INSTALL_BRIR", StringComparison.OrdinalIgnoreCase))
            {
                if (value == "install") WindowsObjectAudio.InstallBrir();
            }
            else if (key.Equals("AURA_HEADPHONE_BASS", StringComparison.OrdinalIgnoreCase))
            {
                _bass = int.TryParse(value, out var gain) ? Math.Clamp(gain, 0, 6) : 0;
                if (_prepared) UpdateBass();
            }
            else if (key.Equals("AURA_SURROUND", StringComparison.OrdinalIgnoreCase))
            {
                SetSurround(value);
            }
            else if (key.Equals("AURA_SURROUND_OUTPUT", StringComparison.OrdinalIgnoreCase))
            {
                _surroundAllowed = value;
                UpdateSurround();
            }
            else if (key.Equals("AURA_ATMOS", StringComparison.OrdinalIgnoreCase))
            {
                _auraAtmos = value != "off";
                _compareAtmos = value == "compare";
            }
            else if (key.Equals("AURA_AUDIO_MODE", StringComparison.OrdinalIgnoreCase))
            {
                SetAudioMode(value);
            }
            else if (key.Equals("AURA_AUDIO_DEVICE", StringComparison.OrdinalIgnoreCase))
            {
                SetAudioDevice(value);
            }
            else if (key.Equals("AURA_AUDIO_STAGE", StringComparison.OrdinalIgnoreCase))
            {
                SetAudioStage(value);
            }
        }
    }

    internal static string NormalizeSdrGamut(string? gamut)
    {
        string g = (gamut ?? "").Trim().ToLowerInvariant();
        return g switch
        {
            "bt2020_signaled" or "bt2020-signaled" => "bt2020_signaled",
            "bt2020" or "bt.2020" or "2020" => "bt2020",
            "p3" or "display-p3" or "display_p3" or "dci-p3" => "p3",
            _ => "bt709"
        };
    }

    internal static string MpvTargetPrimForGamut(string gamut) => NormalizeSdrGamut(gamut) switch
    {
        "bt2020" or "bt2020_signaled" => "bt.2020",
        "p3" => "display-p3",
        _ => "bt.709"
    };

    internal static bool UsesSignaledColorspaceHint(string gamut) => NormalizeSdrGamut(gamut) is "p3" or "bt2020_signaled";

    internal static string GamutDisplayLabel(string gamut) => NormalizeSdrGamut(gamut) switch
    {
        "bt2020_signaled" => "BT.2020 G2.2 (Signaled)",
        "bt2020" => "BT.2020 G2.2 (Manual Untagged)",
        "p3" => "Display-P3 G2.2 (Signaled)",
        _ => "Rec.709 G2.2"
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

    // Zero is the mpv automatic peak. Scale manual adjustments around SDR reference white.
    internal static int OutputPeak(int white, bool dvDisplayMapping) => !dvDisplayMapping
        ? TargetPeakForPaperWhite(white)
        : white == 75 ? 0 : (int)Math.Round(100.0 * TargetPeakForPaperWhite(white) / TargetPeakForPaperWhite(75));

    public void SetSdrGamut(string? gamut)
    {
        using var access = new EngineAccess(_engineGate);
        string next = NormalizeSdrGamut(gamut);
        if (_sdrGamut == next) return;
        _sdrGamut = next;
        RestoreRequestedPicture();
    }

    public void SetAfrMode(string? mode)
    {
        using var access = new EngineAccess(_engineGate);
        _afrMode = ResolveAfr(mode, _gpuInfo.IsLowPowerIntegrated);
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

    /// <summary>Resets all per-session picture properties so HDR, SDR, and Live TV sessions never leak state.</summary>
    private void ResetPicturePropertiesInternal()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        try
        {
            double zero = 0.0;
            _api.mpv_set_property(_mpv, "sharpen", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "contrast", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "saturation", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "gamma", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "brightness", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property_string(_mpv, "deband", "no");
            _guard.Reset();
            ClearLut();
            _api.mpv_set_property_string(_mpv, "glsl-shaders", "");
            bool defaultPeak = ShouldUseHdrComputePeak(true, "", _gpuInfo.IsLowPowerIntegrated);
            _api.mpv_set_property_string(_mpv, "hdr-compute-peak", defaultPeak ? "yes" : "no");
            _api.mpv_set_property_string(_mpv, "target-peak", "135");
            _api.mpv_set_property_string(_mpv, "hdr-contrast-recovery", "0");
            _api.mpv_set_property_string(_mpv, "target-trc", "gamma2.2");
            _api.mpv_set_property_string(_mpv, "target-prim", "bt.709");
            _api.mpv_set_property_string(_mpv, "target-colorspace-hint", "no");
            _api.mpv_set_property_string(_mpv, "target-colorspace-hint-mode", "target");
            _activeTargetPeak = 135;
            _activeAdaptive = true;
            _activeComputePeak = defaultPeak;
            _activeSdrTier = 0;
            _activeSdrEnhance = false;
        }
        catch { }
    }

    private const string BaseLayerFilter = "@aura-base:format=dolbyvision=no";
    private long DolbyProfile => _api.GetInt64(_mpv, "current-tracks/video/dolby-vision-profile");
    private bool CanCompareBaseLayer() => DolbyProfile == 7 &&
        _api.GetString(_mpv, "vf") == (_baseLayer ? BaseLayerFilter : "");

    private void RefreshPictureSource()
    {
        _hdrKind = DetectHdrKind(_api.GetString(_mpv, "video-params/gamma"),
            _api.GetString(_mpv, "video-params/colormatrix"), _api.GetDouble(_mpv, "video-params/sig-peak"),
            DolbyProfile, _baseLayer);
        _isHdrSource = _hdrKind.Length != 0;
        RestoreRequestedPicture();
    }

    // Preserve mpv's DV metadata and tone mapper. An explicit wide SDR output
    // still needs the selected target primaries, transfer and signaling.
    private bool AutomaticColor => _mpvPicture || (_dvDisplayMapping && EffectiveGamut == "bt709");

    private void ApplyVideoPipelineInternal()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        try
        {
            // DV carries its own dynamic metadata. Start from the same display
            // transform as mpv default and apply only the requested Aura trims.
            _dvDisplayMapping = !_mpvPicture && !_isLive && !_customDvMapping &&
                !_baseLayer && _hdrKind == "Dolby Vision";
            if ((_mpvPicture || _dvDisplayMapping) && !_isLive)
            {
                // Reset only color/tone controls. Keep the same decoder, surface,
                // audio clock and tracks so a paused frame can be compared in place.
                ClearLut();
                _api.mpv_set_property_string(_mpv, "glsl-shaders", "");
                _activeSdrEnhance = _hasTrim = false;
                foreach (string key in new[] { "target-prim", "target-trc", "target-peak",
                    "target-colorspace-hint", "target-colorspace-hint-mode", "tone-mapping",
                    "gamut-mapping-mode", "hdr-compute-peak", "hdr-peak-percentile" })
                {
                    string? original = _api.GetString(_mpv, "option-info/" + key + "/default-value");
                    if (string.IsNullOrEmpty(original) || _api.mpv_set_property_string(_mpv, key, original) < 0)
                    {
                        _log?.Invoke("MPV", "Cannot restore default " + key);
                        _mpvPicture = _dvDisplayMapping = false;
                        break;
                    }
                }
                if (AutomaticColor) return;
            }
            string gamut = EffectiveGamut;
            bool signaled = UsesSignaledColorspaceHint(gamut);
            _api.mpv_set_property_string(_mpv, "target-trc", "gamma2.2");
            _api.mpv_set_property_string(_mpv, "target-prim", MpvTargetPrimForGamut(gamut));
            _api.mpv_set_property_string(_mpv, "target-colorspace-hint-mode", "target");
            _api.mpv_set_property_string(_mpv, "target-colorspace-hint", signaled ? "yes" : "no");
            if (_dvDisplayMapping) return;
            _api.mpv_set_property_string(_mpv, "hdr-peak-percentile", "99.8");
            _api.mpv_set_property_string(_mpv, "tone-mapping", "spline");
            _api.mpv_set_property_string(_mpv, "gamut-mapping-mode", _guard.Efficient ? "relative" : "perceptual");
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
                _api.mpv_set_property_string(_mpv, "video-sync", "audio");
                _api.mpv_set_property_string(_mpv, "interpolation", "no");
            }
            else if (m == "always")
            {
                _api.mpv_set_property_string(_mpv, "video-sync", "display-resample");
                _api.mpv_set_property_string(_mpv, "interpolation", "no");
                double fps = Volatile.Read(ref _lastVideoFps);
                if (_prepared && _isFullscreen() && fps > 0)
                    _displayRefresh.MatchFrameRate(_hwnd, fps);
                else if (!_isFullscreen())
                    _displayRefresh.Restore();
            }
            else // "seamless": smooth 24p resampling with zero HDMI blackout
            {
                _displayRefresh.Restore();
                bool interp = ShouldUseInterpolation(m, _gpuInfo.IsLowPowerIntegrated);
                _api.mpv_set_property_string(_mpv, "video-sync", "display-resample");
                _api.mpv_set_property_string(_mpv, "interpolation", interp ? "yes" : "no");
                if (interp) _api.mpv_set_property_string(_mpv, "tscale", "oversample");
            }
        }
        catch { }
    }

    internal static string NormalizeAudioMode(string? mode)
    {
        string m = (mode ?? "").Trim().ToLowerInvariant();
        return m is "objects" or "spatial" or "passthrough" or "hrtf" or "stereo" ? m : "auto";
    }

    public string GetAudioMode() => _audioMode;
    public string GetAudioDevice() => _audioDevice;
    public string GetAudioStage()
    {
        lock (_lock) return WindowsSoundstage.FormatSpec(_audioStage);
    }

    public bool AdjustAudioStage(string? spec)
    {
        using var access = new EngineAccess(_engineGate);
        lock (_lock) return SetAudioStage(spec);
    }

    private bool SetAudioStage(string? spec)
    {
        var next = WindowsSoundstage.Parse(spec);
        _audioStage = next;
        bool live = _objectEngine && _available && _mpv != IntPtr.Zero;
        if (live || WindowsObjectAudio.State == "ready")
            return WindowsObjectAudio.ApplyStage(next, sendLive: live);
        return true;
    }

    public void SetAudioMode(string? mode)
    {
        using var access = new EngineAccess(_engineGate);
        string norm = NormalizeAudioMode(mode);
        _audioMode = norm;
    }

    public void SetAudioDevice(string? device)
    {
        using var access = new EngineAccess(_engineGate);
        string norm = string.IsNullOrWhiteSpace(device) ? "auto" : device.Trim();
        _audioDevice = norm;
    }

    private void ApplyAudioSettingsInternal()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        // A decoder change takes effect at the next loadfile boundary.
        string mode = EffectiveAudioMode;
        string dev = _audioDevice;
        try
        {
            if (mode == "hrtf")
            {
                WindowsAudioProbe.EnsureOpenAlHrtfConfig();
                _api.mpv_set_property_string(_mpv, "ao", "openal,wasapi");
                _api.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                _api.mpv_set_property_string(_mpv, "audio-spdif", "");
                _api.mpv_set_property_string(_mpv, "audio-channels", "7.1,5.1,stereo");
                _api.mpv_set_property_string(_mpv, "openal-direct-channels", "no");
                _api.mpv_set_property_string(_mpv, "audio-device", "openal");
            }
            else if (mode == "passthrough")
            {
                _api.mpv_set_property_string(_mpv, "ao", "wasapi");
                _api.mpv_set_property_string(_mpv, "audio-exclusive", "yes");
                _api.mpv_set_property_string(_mpv, "audio-spdif", _audioMode == "auto" ? _autoFormats : "ac3,eac3,dts,dts-hd,truehd");
                _api.mpv_set_property_string(_mpv, "audio-channels", "7.1,5.1,stereo");
                _api.mpv_set_property_string(_mpv, "audio-device", dev);
            }
            else if (mode == "stereo")
            {
                _api.mpv_set_property_string(_mpv, "ao", "wasapi");
                _api.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                _api.mpv_set_property_string(_mpv, "audio-spdif", "");
                _api.mpv_set_property_string(_mpv, "audio-channels", "stereo");
                _api.mpv_set_property_string(_mpv, "audio-device", dev);
            }
            // Object tracks arrive as a binaural pair. Ordinary tracks retain
            // their channel layout through the standard shared PCM path.
            else
            {
                _api.mpv_set_property_string(_mpv, "ao", "wasapi");
                _api.mpv_set_property_string(_mpv, "audio-exclusive", "no");
                _api.mpv_set_property_string(_mpv, "audio-spdif", "");
                _api.mpv_set_property_string(_mpv, "audio-channels", "7.1,5.1,stereo");
                _api.mpv_set_property_string(_mpv, "audio-device", dev);
            }
        }
        catch { }
    }

    public string AudioDevicesJson()
    {
        using var access = new EngineAccess(_engineGate);
        var list = new List<object>
        {
            new { name = "auto", description = "Auto (Windows Default)" }
        };
        if (_available && _mpv != IntPtr.Zero)
        {
            try
            {
                string? raw = _api.GetString(_mpv, "audio-device-list");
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
        using var access = new EngineAccess(_engineGate);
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
                currentAo = _api.GetString(_mpv, "current-ao") ?? "";
                outCh = _api.GetString(_mpv, "audio-out-params/channels") ?? "";
                outFmt = _api.GetString(_mpv, "audio-out-params/format") ?? "";
                outRate = (int)_api.GetInt64(_mpv, "audio-out-params/samplerate");
            }
            catch { }
        }
        var heard = ObjectState();
        if (!_prepared) lock (_lock)
        {
            // With nothing open, what Settings may promise for the next film on this output
            ReadSurroundRoute(probe);
            _surroundNow = WindowsSurround.Decide(new() { On = _surroundSettings.On, Mode = _audioMode, Route = _surroundRoute,
                Spatial = _surroundSpatial, Allowed = _surroundEndpoint == _surroundAllowed });
        }
        WindowsSoundstage.StageProfile stage;
        lock (_lock) stage = _audioStage;
        bool passthroughActive = outFmt.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase);
        return JsonSerializer.Serialize(new
        {
            mode,
            device = dev,
            endpointName = probe.FriendlyName,
            spatialActive = probe.SpatialActive,
            spatialFormat = probe.SpatialFormat,
            objectPack = WindowsObjectAudio.State,
            brirPack = WindowsObjectAudio.BrirState,
            activeMode = _playingOutput,
            objectActive = _prepared && _objectEngine && _available && _auraAtmos,
            isHeadphones = WindowsAudioProbe.IsHeadphone(probe),
            atmosSwitch = _prepared && _objectEngine && _available && !_isLive,
            atmosOn = _auraAtmos,
            atmosCompare = _compareAtmos,
            // Separate facts: a renderer that runs, objects seen in this track, and how many now (null: not measured)
            rendererReady = heard.Ready,
            objectsConfirmed = heard.Confirmed,
            audioObjects = heard.Count,
            bassRequested = _bass,
            bassApplied = _activeBass,
            surround = SurroundStatus(),
            audioStage = WindowsSoundstage.FormatSpec(stage),
            audioStageLabel = WindowsSoundstage.DisplayLabel(stage, WindowsObjectAudio.BrirState == "ready"),
            maxDynamicObjects = probe.MaxDynamicObjects,
            hasHeightChannels = probe.HasHeightChannels,
            currentAo,
            outChannels = outCh,
            outFormat = outFmt,
            outRate,
            passthroughActive
        });
    }

    private void ReleaseEngine()
    {
        _available = false;
        _stopReader = true;
        IntPtr handle = _mpv;
        if (handle == IntPtr.Zero) return;
        // Finish reading handle-owned events before switching the function table.
        if (_eventThread != null) _api.mpv_wakeup(handle);
        _eventThread?.Join();
        _eventThread = null;
        _mpv = IntPtr.Zero;
        _activeBass = 0;
        _activeSurround = "";
        _confirmedSwapchainFormat = _confirmedSwapchainColorspace = _lastShaderError = "";
        _api.mpv_terminate_destroy(handle);
    }

    private void SelectEngine()
    {
        if (_audioMode == "auto" || _compareAtmos) SelectAutomaticOutput();
        MpvNative? requested = !_isLive && EffectiveAudioMode == "objects" ? WindowsObjectAudio.TryLoad() : null;
        if (requested == null) _compareAtmos = false;
        if (_audioMode == "auto" && requested == null && _autoMode == "objects") _autoMode = "spatial";
        if (_available && _objectEngine == (requested != null)) return;
        ReleaseEngine();
        if (_disposed) return;
        InitMpv(requested);
        if (!_available && requested != null)
        {
            _compareAtmos = false;
            _autoMode = "spatial";
            _log?.Invoke("MPV", "Object engine unavailable, restoring standard mpv");
            ReleaseEngine();
            InitMpv();
        }
        SetVolume(GetVolume());
    }

    public void Prepare()
    {
        using var access = new EngineAccess(_engineGate);
        if (_disposed) return;
        SelectEngine();
        _lastEndpoint = null;
        _playingMode = _audioMode;
        _playingDevice = _audioDevice;
        _playingOutput = EffectiveAudioMode;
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
                _api.mpv_set_property_string(_mpv, "user-agent", ua);
            }
            else
            {
                _api.mpv_set_property_string(_mpv, "user-agent", "AuraTV/1.5 (Windows)");
            }

            var extra = headers.Where(kv => !kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                               .Select(kv => $"{kv.Key}: {kv.Value}")
                               .ToList();
            _api.mpv_set_property_string(_mpv, "http-header-fields", extra.Count > 0 ? string.Join(",", extra) : "");
            _api.mpv_set_property_string(_mpv, "pause", "yes");
            _api.mpv_set_property_string(_mpv, "sid", "no");
            _api.mpv_set_property_string(_mpv, "sub-visibility", "no");
            _subsEnabled = false;
            ResetPicturePropertiesInternal();
            ApplyVideoPipelineInternal();
            ApplyAfrInternal();
            if (_activeBass != 0) SetBassFilter(0);
            lock (_lock) { StopListening(); RemoveSurround(); _surroundFailure = ""; _surroundNow = new("ordinary", _surroundSettings.On ? "waiting" : "off"); }
            ApplyAudioSettingsInternal();
            ApplyAtmosDecoder();
            if (_objectEngine)
            {
                WindowsSoundstage.StageProfile prepStage;
                lock (_lock) prepStage = _audioStage;
                WindowsObjectAudio.WriteStageConfig(prepStage);
            }
            ApplyMethodInternal(_activeMethod);
            // Pass the offset as a per-file option so reopening for a new
            // renderer cannot play the start of the movie before seeking.
            int result = !_isLive && _startMs > 0
                ? _api.Command(_mpv, "loadfile", url, "replace", "-1",
                    "start=" + (_startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture))
                : _api.Command(_mpv, "loadfile", url, "replace");
            if (result < 0) _emit("error", JsonSerializer.Serialize(_api.ErrorString(result)), sess);
        }
        catch (Exception ex)
        {
            _emit("error", JsonSerializer.Serialize(ex.Message), sess);
        }
    }

    public void Play()
    {
        using var access = new EngineAccess(_engineGate);
        _wantPlay = true;
        if (_available && _mpv != IntPtr.Zero)
            _api.mpv_set_property_string(_mpv, "pause", "no");
    }

    public void Pause()
    {
        using var access = new EngineAccess(_engineGate);
        _wantPlay = false;
        lock (_lock) _guard.RestartSampling();
        if (_available && _mpv != IntPtr.Zero)
            _api.mpv_set_property_string(_mpv, "pause", "yes");
    }

    public void Stop()
    {
        using var access = new EngineAccess(_engineGate);
        if (_prepared && _wantPlay) Pause();
        if (_prepared && _available && _mpv != IntPtr.Zero)
        {
            try
            {
                long voDrop = _api.GetInt64(_mpv, "frame-drop-count");
                long decDrop = _api.GetInt64(_mpv, "decoder-frame-drop-count");
                long delayed = _api.GetInt64(_mpv, "vo-delayed-frame-count");
                string? passes = _api.GetString(_mpv, "vo-passes");
                double fresh = ParseVoPassesMs(passes);
                double redraw = ParseVoPassesMs(passes, "redraw");
                LogRenderStats(Environment.TickCount64, voDrop);
                string? sync = _api.GetString(_mpv, "video-sync");
                _log?.Invoke("MPV", $"stop voDrop={voDrop} decDrop={decDrop} delayed={delayed} voMs={fresh:0.##} redrawMs={redraw:0.##} sync={sync} hdr={_hdrKind} gamut={EffectiveGamut} lut={_lutActive}");
            }
            catch { }
        }
        lock (_lock)
        {
            _wantPlay = false;
            _prepared = false;
        }
        _durationSec = 0;
        _positionSec = 0;
        Volatile.Write(ref _lastVideoFps, 0);
        if (_available && _mpv != IntPtr.Zero)
        {
            _api.Command(_mpv, "stop");
            lock (_lock) { SetBassFilter(0); StopListening(); RemoveSurround(); }
        }
        ResetPicturePropertiesInternal();
        _displayRefresh.Restore();
    }

    public void Close()
    {
        using var access = new EngineAccess(_engineGate);
        if (_prepared && _wantPlay) Pause();
        lock (_lock)
        {
            _session++;
            _prepared = false;
            _wantPlay = false;
            _durationSec = 0;
            _positionSec = 0;
            _pendingUrl = "";
            _toneSessionId = 0;
            _isLive = false;
            _sessionHasTone = false;
            _pendingTone = DefaultToneString;
            Volatile.Write(ref _lastVideoFps, 0);
        }
        if (_available && _mpv != IntPtr.Zero)
        {
            _api.Command(_mpv, "stop");
            lock (_lock) { SetBassFilter(0); StopListening(); RemoveSurround(); }
        }
        ResetPicturePropertiesInternal();
        _displayRefresh.Restore();
    }

    public void Seek(long ms, int id)
    {
        using var access = new EngineAccess(_engineGate);
        _pendingSeekId = id;
        lock (_lock) _guard.RestartSampling();
        _speech.Clear();
        double sec = Math.Max(0, ms) / 1000.0;
        _positionSec = sec;
        if (_available && _mpv != IntPtr.Zero)
        {
            _api.Command(_mpv, "seek", sec.ToString("0.###", CultureInfo.InvariantCulture), "absolute");
        }
    }

    public double DurationMs() { double d = Volatile.Read(ref _durationSec); return d > 0 ? d * 1000.0 : 0; }
    public double PositionMs() { double p = Volatile.Read(ref _positionSec); return p > 0 ? p * 1000.0 : 0; }

    public void SetRect(int x, int y, int w, int h) => _onRect(x, y, w, h);

    public void SetMethod(string method)
    {
        using var access = new EngineAccess(_engineGate);
        _activeMethod = string.IsNullOrEmpty(method) ? "fit" : method;
        ApplyMethodInternal(_activeMethod);
    }

    private void ApplyMethodInternal(string method)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        string m = method.ToLowerInvariant();
        if (m.Contains("full") || m == "fill")
        {
            _api.mpv_set_property_string(_mpv, "keepaspect", "yes");
            _api.mpv_set_property_string(_mpv, "panscan", "1.0");
        }
        else if (m.Contains("auto") || m == "auto")
        {
            _api.mpv_set_property_string(_mpv, "keepaspect", "yes");
            _api.mpv_set_property_string(_mpv, "panscan", "0.0");
        }
        else
        {
            _api.mpv_set_property_string(_mpv, "keepaspect", "yes");
            _api.mpv_set_property_string(_mpv, "panscan", "0.0");
        }
    }

    public void SetVolume(double vol01)
    {
        using var access = new EngineAccess(_engineGate);
        double v = Math.Clamp(vol01, 0.0, 1.0);
        Volatile.Write(ref _volume, v);
        if (_available && _mpv != IntPtr.Zero)
        {
            double mpvVol = v * 100.0;
            _api.mpv_set_property(_mpv, "volume", MpvNative.FormatDouble, ref mpvVol);
        }
    }

    public double GetVolume() => Volatile.Read(ref _volume);

    public void SetSubtitles(bool on)
    {
        using var access = new EngineAccess(_engineGate);
        _subsEnabled = on;
        ApplySubtitleVisibility();
    }

    // The page draws text subtitles itself from sub-text, which mpv reports even while hidden. mpv
    // only draws the picture formats, where sub-text is empty; drawing both shows each line twice.
    internal static bool IsPictureSubtitle(string? codec) => codec is
        "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle" or "xsub" or "dvb_teletext" or "arib_caption";

    private void ApplySubtitleVisibility()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        bool draw = _subsEnabled && IsPictureSubtitle(_api.GetString(_mpv, "current-tracks/sub/codec"));
        _api.mpv_set_property_string(_mpv, "sub-visibility", draw ? "yes" : "no");
    }

    public void SetSubtitleDelay(long ms)
    {
        using var access = new EngineAccess(_engineGate);
        if (_available && _mpv != IntPtr.Zero)
        {
            double sec = ms / 1000.0;
            _api.mpv_set_property(_mpv, "sub-delay", MpvNative.FormatDouble, ref sec);
        }
    }

    public void SetAudioDelay(long ms)
    {
        using var access = new EngineAccess(_engineGate);
        if (_available && _mpv != IntPtr.Zero)
        {
            double sec = ms / 1000.0;
            _api.mpv_set_property(_mpv, "audio-delay", MpvNative.FormatDouble, ref sec);
        }
    }

    public void SelectTrack(string type, int index)
    {
        using var access = new EngineAccess(_engineGate);
        if (!_available || _mpv == IntPtr.Zero) return;
        string t = (type ?? "").ToUpperInvariant();
        if (t == "AUDIO")
        {
            // Made for the old track's channels; the new track says what it has in a moment
            lock (_lock) { StopListening(); RemoveSurround(); }
            _api.mpv_set_property_string(_mpv, "aid", index > 0 ? index.ToString(CultureInfo.InvariantCulture) : "auto");
        }
        else if (t == "TEXT")
        {
            if (index > 0)
            {
                _api.mpv_set_property_string(_mpv, "sub-visibility", "no");
                _api.mpv_set_property_string(_mpv, "sid", index.ToString(CultureInfo.InvariantCulture));
                _subsEnabled = true;
                ApplySubtitleVisibility();
            }
            else
            {
                _api.mpv_set_property_string(_mpv, "sid", "no");
                _api.mpv_set_property_string(_mpv, "sub-visibility", "no");
                _subsEnabled = false;
            }
        }
        else if (t == "VIDEO")
            _api.mpv_set_property_string(_mpv, "vid", index > 0 ? index.ToString(CultureInfo.InvariantCulture) : "auto");
    }

    public string TracksJson()
    {
        using var access = new EngineAccess(_engineGate);
        if (!_available || _mpv == IntPtr.Zero) return "[]";
        try
        {
            string? raw = _api.GetString(_mpv, "track-list");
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
                string codecProfile = tr.TryGetProperty("codec-profile", out var cpp) ? (cpp.GetString() ?? "") : "";
                string codecDesc = tr.TryGetProperty("codec-desc", out var cdp) ? (cdp.GetString() ?? "") : "";
                int ch = tr.TryGetProperty("demux-channel-count", out var chp) ? chp.GetInt32() : 0;
                long br = tr.TryGetProperty("demux-bitrate", out var brp) && brp.ValueKind == JsonValueKind.Number ? brp.GetInt64() : 0;
                bool commentary = tr.TryGetProperty("commentary", out var cmp) && cmp.ValueKind == JsonValueKind.True;
                bool visualImpaired = tr.TryGetProperty("visual-impaired", out var vip) && vip.ValueKind == JsonValueKind.True;
                bool hearingImpaired = tr.TryGetProperty("hearing-impaired", out var hip) && hip.ValueKind == JsonValueKind.True;
                bool isAtmos = title.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                            || title.Contains("joc", StringComparison.OrdinalIgnoreCase)
                            || codecProfile.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                            || codecDesc.Contains("atmos", StringComparison.OrdinalIgnoreCase);
                var extra = new Dictionary<string, object>
                {
                    ["language"] = lang,
                    ["track_lang"] = lang,
                    ["name"] = title,
                    ["fourCC"] = codec,
                    ["codec"] = codec
                };
                if (!string.IsNullOrEmpty(codecProfile)) extra["codec_profile"] = codecProfile;
                if (ch > 0) extra["channels"] = ch;
                if (br > 0) extra["bitrate"] = br;
                if (isAtmos) extra["atmos"] = true;
                if (commentary) extra["commentary"] = true;
                if (visualImpaired) extra["visual_impaired"] = true;
                if (hearingImpaired) extra["hearing_impaired"] = true;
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
        using var access = new EngineAccess(_engineGate);
        if (!_available || _mpv == IntPtr.Zero) return "[]";
        try
        {
            string? raw = _api.GetString(_mpv, "track-list");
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

    public int ToneSession() => _prepared && _available && !_isLive && !_mpvPicture ? _toneSessionId : 0;
    public string ToneMode() => ToneSession() != 0 ? (_isHdrSource ? "hdr" : "sdr") : "";

    public bool AdjustTone(int session, string values, bool split = false)
    {
        using var access = new EngineAccess(_engineGate);
        lock (_lock)
        {
            if (!_available || _mpv == IntPtr.Zero || !_prepared || _isLive || _mpvPicture || session <= 0 || session != _toneSessionId || (split && _isHdrSource)) return false;
            if (!string.IsNullOrWhiteSpace(values))
            {
                _pendingTone = values;
                _sessionHasTone = true;
            }
            _splitSdr = split;
            if (_isHdrSource) _guard.ResumeTrims();
            else _guard.RestoreSdr();
            ApplyToneString(values);
            return true;
        }
    }

    private void ApplyUserShader(string prefix, string? glslContent)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        if (string.IsNullOrEmpty(glslContent))
        {
            _api.mpv_set_property_string(_mpv, "glsl-shaders", "");
            return;
        }
        try
        {
            string path = _shaders.Create(prefix, "glsl");
            File.WriteAllText(path, glslContent);
            _api.mpv_set_property_string(_mpv, "glsl-shaders", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _api.mpv_set_property_string(_mpv, "glsl-shaders", "");
            _log?.Invoke("MPV", $"Picture shader unavailable ({ex.GetType().Name})");
        }
    }

    private void ApplyToneString(string values)
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        if (_mpvPicture && !_isLive) return;
        if (_isLive)
        {
            ResetPicturePropertiesInternal();
            if (!_isHdrSource) ApplySdrBase();
            return;
        }
        if (string.IsNullOrWhiteSpace(values)) values = DefaultToneString;
        try
        {
            // Always clear global mpv filters first so no setting bleeds across HDR <-> SDR transitions.
            double zero = 0.0;
            _api.mpv_set_property(_mpv, "sharpen", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "contrast", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "saturation", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "gamma", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property(_mpv, "brightness", MpvNative.FormatDouble, ref zero);
            _api.mpv_set_property_string(_mpv, "deband", "no");

            string[] v = values.Split(',');
            if (_isHdrSource)
            {
                _splitSdr = false;
                if (_sdrLut) ClearLut();
                _activeSdrEnhance = false;
                _activeSdrTier = 0;

                bool adaptive = v.Length < 1 || !v[0].Equals("fixed", StringComparison.OrdinalIgnoreCase);
                int white = v.Length >= 2 && int.TryParse(v[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int wp) ? Math.Clamp(wp, 55, 90) : 75;
                int shadows = v.Length >= 3 && int.TryParse(v[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sp) ? Math.Clamp(sp, 0, 3) : 0;
                int gamma10 = v.Length >= 4 && int.TryParse(v[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gp) ? Math.Clamp(gp, 18, 25) : 22;
                int mid = v.Length >= 5 && int.TryParse(v[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mp) ? Math.Clamp(mp, -3, 3) : 0;

                int peak = OutputPeak(white, _dvDisplayMapping);
                bool computePeak = !_guard.Efficient && ShouldUseHdrComputePeak(adaptive, _hdrKind, _gpuInfo.IsLowPowerIntegrated);
                _activeAdaptive = adaptive;
                _activeComputePeak = computePeak;
                _activeTargetPeak = peak;

                _api.mpv_set_property_string(_mpv, "hdr-compute-peak",
                    _dvDisplayMapping && adaptive && !_guard.Efficient ? "auto" : computePeak ? "yes" : "no");
                _api.mpv_set_property_string(_mpv, "target-peak", peak == 0 ? "auto" : peak.ToString(CultureInfo.InvariantCulture));
                _api.mpv_set_property_string(_mpv, "hdr-contrast-recovery", "0");
                _hasTrim = shadows != 0 || mid != 0 || gamma10 != 22;
                if (_trimLutActive && (_guard.Current == WindowsDropGuard.Stage.WideLut ||
                    _guard.Current == WindowsDropGuard.Stage.Neutral || !_hasTrim)) ClearLut();
                if (TryApplyHdrLut(peak, shadows, mid, gamma10)) return;
                if (_lutActive) ClearLut();
                if (_guard.Current != WindowsDropGuard.Stage.Neutral &&
                    TryApplyOutputTrim(shadows, mid, gamma10)) return;
                ClearLut();
                string? hdrGlsl = _hasTrim && _guard.Current != WindowsDropGuard.Stage.Neutral
                    ? WindowsSdrShader.BuildHdrTrimGlsl(shadows, mid, gamma10) : null;
                ApplyUserShader("aura-hdr-trim", hdrGlsl);
            }
            else
            {
                ClearLut();
                // Restore HDR tone-mapping defaults cleanly so previous HDR sessions cannot leak.
                bool defaultPeak = ShouldUseHdrComputePeak(true, "", _gpuInfo.IsLowPowerIntegrated);
                _activeAdaptive = true;
                _activeComputePeak = defaultPeak;
                _api.mpv_set_property_string(_mpv, "hdr-compute-peak", defaultPeak ? "yes" : "no");
                ApplySdrBase();
                _api.mpv_set_property_string(_mpv, "hdr-contrast-recovery", "0");

                ApplySdr(PlanSdr(v));
            }
        }
        catch { }
    }

    public string StatsJson()
    {
        using var access = new EngineAccess(_engineGate);
        if (!_available || _mpv == IntPtr.Zero) return "{}";
        try
        {
            int w = (int)_api.GetInt64(_mpv, "video-params/w");
            int h = (int)_api.GetInt64(_mpv, "video-params/h");
            double fps = _api.GetDouble(_mpv, "container-fps");
            if (fps <= 0) fps = _api.GetDouble(_mpv, "estimated-vf-fps");
            string vcodec = _api.GetString(_mpv, "video-codec") ?? "";
            string acodec = _api.GetString(_mpv, "audio-codec-name") ?? "";
            string acodecDesc = _api.GetString(_mpv, "audio-codec") ?? "";
            string hwdec = _api.GetString(_mpv, "hwdec-current") ?? "software";
            string primaries = _api.GetString(_mpv, "video-params/primaries") ?? "";
            string gamma = _api.GetString(_mpv, "video-params/gamma") ?? "";
            string matrix = _api.GetString(_mpv, "video-params/colormatrix") ?? "";
            double sigPeak = _api.GetDouble(_mpv, "video-params/sig-peak");
            long vbr = _api.GetInt64(_mpv, "video-bitrate");
            long abr = _api.GetInt64(_mpv, "audio-bitrate");
            int ch = (int)_api.GetInt64(_mpv, "audio-params/channel-count");
            int rate = (int)_api.GetInt64(_mpv, "audio-params/samplerate");
            string currentAo = _api.GetString(_mpv, "current-ao") ?? "";
            string outCh = _api.GetString(_mpv, "audio-out-params/channels") ?? "";
            string outFmt = _api.GetString(_mpv, "audio-out-params/format") ?? "";
            int outRate = (int)_api.GetInt64(_mpv, "audio-out-params/samplerate");
            long dropped = _api.GetInt64(_mpv, "frame-drop-count");
            long decDropped = _api.GetInt64(_mpv, "decoder-frame-drop-count");
            long voDelayed = _api.GetInt64(_mpv, "vo-delayed-frame-count");
            string? passes = _api.GetString(_mpv, "vo-passes");
            double voMs = ParseVoPassesMs(passes);
            double redrawMs = ParseVoPassesMs(passes, "redraw");
            double buffered = _api.GetDouble(_mpv, "demuxer-cache-duration");

            long profile = DolbyProfile;
            string hdr = DetectHdrKind(gamma, matrix, sigPeak, profile, _baseLayer);
            string activeGamut = EffectiveGamut;
            string gamutShort = activeGamut switch
            {
                "bt2020_signaled" => "BT.2020 Signaled",
                "bt2020" => "BT.2020 Manual",
                "p3" => "Display-P3 Signaled",
                _ => "Rec.709"
            };
            uint swHz = _displayRefresh.ActiveSwitchedHz;
            string afrTag = swHz > 0 ? $" · {swHz} Hz" : "";
            string toneModeTag = _activeComputePeak ? "Adaptive" : "Fixed";
            string sdrOutput = _mpvPicture && !_isLive ? "mpv default · automatic display mapping"
                : _dvDisplayMapping ? "Dolby Vision · mpv display mapping" + (AutomaticColor ? "" : $" · {gamutShort} SDR") +
                    (_activeTargetPeak > 0 ? $" · {_activeTargetPeak} nit" : "") +
                    (_activeAdaptive && !_guard.Efficient ? "" : " · Fixed") + afrTag
                : string.IsNullOrEmpty(hdr)
                ? $"libmpv D3D11 ({gamutShort} SDR{afrTag})"
                : _lutActive ? $"HDR10 → {gamutShort} · 3D LUT · {_activeTargetPeak} nit"
                : $"{hdr} → SDR · spline · {_activeTargetPeak} nit · {toneModeTag}{afrTag}";

            var noteParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_gpuInfo.AdapterName)) noteParts.Add(_gpuInfo.AdapterName);

            string vdecNote = string.Join(" · ", noteParts);

            string confirmedSwap = FormatConfirmedSwapchain(_confirmedSwapchainFormat, _confirmedSwapchainColorspace);

            string mode = _playingOutput;
            string dev = _playingDevice;
            var probe = CurrentEndpoint(mode == "hrtf" || dev == "auto" ? null : dev);
            string audioOutput = FormatAudioOutputSummary(mode, currentAo, outCh, outFmt, outRate);
            bool trackAtmos = acodecDesc.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                           || SelectedAudioTrackHasAtmos();

            var heard = ObjectState();
            int objects = heard.Count ?? 0;
            bool rendered = heard.Confirmed;
            if (_objectEngine)
            {
                if (rendered)
                {
                    trackAtmos = true;
                    // Report the source layout independently of the headphone pair.
                    ch = (int)_api.GetInt64(_mpv, "current-tracks/audio/demux-channel-count", 0);
                }
            }
            WindowsSoundstage.StageProfile stage;
            lock (_lock) stage = _audioStage;
            bool surrounds = _activeSurround.Length > 0;
            var o = new Dictionary<string, object>
            {
                ["surround"] = SurroundStatus(),
                ["w"] = w,
                ["h"] = h,
                ["fps"] = Math.Round(fps, 2),
                ["vcodec"] = vcodec,
                ["vdec"] = $"libmpv ({hwdec})",
                ["vdecNote"] = vdecNote,
                ["acodec"] = acodec,
                ["channels"] = ch,
                ["rate"] = rate,
                ["vbitrate"] = vbr,
                ["abitrate"] = abr,
                ["dropped"] = dropped,
                ["decDropped"] = decDropped,
                ["voDelayed"] = voDelayed,
                ["buffered"] = Math.Round(buffered, 1),
                ["sdrOutput"] = sdrOutput,
                ["sdrColor"] = AutomaticColor && !_isLive ? "Automatic (mpv)" : _guard.Temporary709
                    ? "Rec.709 · temporary" : !_isHdrSource && _sdrTransfer == "bt.1886"
                    ? "Requested: Rec.709 · source transfer unchanged" : $"Requested: {GamutDisplayLabel(activeGamut)}",
                ["videoSync"] = _api.GetString(_mpv, "video-sync") ?? "",
                ["hdrGuard"] = _lutActive ? "Wide gamut · 3D LUT" :
                    _guard.Current == WindowsDropGuard.Stage.Neutral ? "Efficient · trims paused" :
                    _guard.Efficient ? (_dvDisplayMapping ? "Fixed peak for smooth playback" : "Efficient gamut mapping") :
                    _guard.Temporary709 ? "Rec.709 for this video" : "",
                ["trimLut"] = _trimLutActive,
                ["gpuPasses"] = FormatGpuPasses(passes),
                ["sdrBuffer"] = confirmedSwap,
                ["audioOutput"] = audioOutput,
                ["audioProcessing"] = (_playingMode == "auto" ? "Automatic" : "Manual") + " · " +
                    (surrounds ? "Aura Surround" + (trackAtmos ? " · Atmos bed" : "") : mode == "passthrough" ? "Bitstream preferred" : mode == "objects" ? (_auraAtmos ? "Headphone renderer requested" : "Aura Atmos off") :
                    mode == "hrtf" ? "HRTF requested" : mode == "stereo" ? "Stereo" : "Windows shared PCM"),
                ["audioMetadata"] = rendered ? "Rendered in Aura" :
                    surrounds && trackAtmos ? "Channel bed only, without the Atmos objects" :
                    !trackAtmos ? "" : outFmt.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase) ? "Bitstream · Receiver unverified" :
                    outFmt.Length == 0 ? "Pending" : "Original objects not sent",
                ["audioBass"] = surrounds ? (_surroundSettings.BassDb > 0 ? $"+{_surroundSettings.BassDb} dB at 90 Hz" : "Reference") : rendered ? (_activeBass > 0 ? $"+{_activeBass} dB at 90 Hz" : "Reference") : "",
                ["audioSpatial"] = probe.SpatialActive,
                ["audioEndpoint"] = probe.FriendlyName,
                ["audioSpatialFormat"] = (mode is "spatial" or "objects") && currentAo == "wasapi" &&
                    !outFmt.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase) ? probe.SpatialFormat : "",
                ["audioObjects"] = objects,
                ["objectsConfirmed"] = rendered,
                ["objectStatus"] = _playingMode == "auto" && mode == "spatial" && !_isLive && WindowsAudioProbe.IsHeadphone(probe)
                    ? probe.SpatialActive ? "Using Windows spatial sound · Turn it off for Aura objects" :
                      probe.SpatialFormat == "Unknown" ? "Windows spatial state unknown · Shared PCM" : "Object pack unavailable · Shared PCM"
                    : mode != "objects" ? "" : !_auraAtmos ? "Off · Ordinary sound" : objects > 0 ? "Binaural · " + objects + " objects" :
                    rendered ? "Binaural · No objects at this moment" :
                    _isLive ? "Live TV · Standard audio" : !_objectEngine ? "Pack unavailable · Standard audio" :
                    "Standard audio · No objects detected",
                ["objectStage"] = mode == "objects" && rendered
                    ? WindowsSoundstage.DisplayLabel(stage, WindowsObjectAudio.BrirState == "ready") : "",
                ["audioDelivery"] = rendered ? "Object render → headphone PCM" : surrounds ? "Aura Surround → headphone PCM" : AudioDelivery(outFmt, trackAtmos, ch, (int)_api.GetInt64(_mpv, "audio-out-params/channel-count"))
            };
            var surface = ReadSurface(w, h);
            if (surface.Length > 0) o["videoSurface"] = surface;
            if (voMs >= 0) o["voMs"] = voMs;
            if (redrawMs >= 0) o["redrawMs"] = redrawMs;
            if (!_isLive && _prepared)
            {
                o["winPicture"] = _mpvPicture ? "mpv" : "aura";
                if (profile == 7 && CanCompareBaseLayer()) o["winBaseLayer"] = _baseLayer;
            }
            if (!string.IsNullOrEmpty(hdr)) o["hdr"] = _baseLayer ? "DV P7 · HDR10 base layer" :
                profile > 0 && hdr == "Dolby Vision" ? $"Dolby Vision P{profile}" : hdr;
            else if (!_isLive)
            {
                o["sdrQuality"] = SdrStatus + (_activeSdrEnhance && _sdrPlan.TierReasonLabel.Length > 0 ? " · " + _sdrPlan.TierReasonLabel : "");
                if (_activeSdrEnhance)
                {
                    o["sdrScene"] = _sdrPlan.SceneLabel;
                    if (_sdrRequest.Detail > 0 && !_sdrSpatial) o["sdrPaused"] = "Detail";
                }
                string size = SourceToOutput(_api.GetString(_mpv, "osd-dimensions"), w, h);
                if (size.Length > 0) o["sdrSize"] = size;
                string levels = _api.GetString(_mpv, "video-params/colorlevels") ?? "";
                if (levels.Length > 0) o["sdrRange"] = levels == "full" ? "Full" : "Limited, expanded once";
                o["sdrGuard"] = _guard.Sdr switch
                {
                    WindowsDropGuard.SdrStage.High => "High for smooth playback",
                    WindowsDropGuard.SdrStage.Performance => "Performance for smooth playback",
                    WindowsDropGuard.SdrStage.ColorOnly => "Detail and de-banding paused",
                    WindowsDropGuard.SdrStage.Paused => "SDR enhancement paused",
                    _ => ""
                };
            }
            if (trackAtmos) o["audioAtmos"] = true;
            if (!string.IsNullOrEmpty(primaries)) o["sdrDetection"] = $"{primaries} / {(string.IsNullOrEmpty(gamma) ? "sdr" : gamma)}";
            return JsonSerializer.Serialize(o);
        }
        catch { return "{}"; }
    }

    internal static string FormatConfirmedSwapchain(string? format, string? colorspace)
    {
        if (string.IsNullOrEmpty(format) && string.IsNullOrEmpty(colorspace))
            return "Swapchain unverified";
        if (string.IsNullOrEmpty(colorspace)) return format!;
        if (string.IsNullOrEmpty(format)) return colorspace!;
        return $"{format} · {colorspace}";
    }

    internal static void ParseSwapchainLogLine(string prefix, string text, ref string format, ref string colorspace)
    {
        if (string.IsNullOrEmpty(text)) return;
        // Example from libplacebo:
        // "Initial swap chain configuration: format: R10G10B10A2_UNORM, color space: RGB_FULL_G22_NONE_P709."
        // "New swap chain configuration received from hint: format: R10G10B10A2_UNORM, color space: RGB_FULL_G22_NONE_P2020."
        int fmtIdx = text.IndexOf("format:", StringComparison.OrdinalIgnoreCase);
        int cspIdx = text.IndexOf("color space:", StringComparison.OrdinalIgnoreCase);
        if (fmtIdx >= 0 && cspIdx > fmtIdx)
        {
            string f = text[(fmtIdx + 7)..cspIdx].Trim().TrimEnd(',');
            string c = text[(cspIdx + 12)..].Trim().TrimEnd('.', '!', ' ');
            if (!string.IsNullOrEmpty(f)) format = f;
            if (!string.IsNullOrEmpty(c)) colorspace = c;
            return;
        }
        // Fallback from vo/gpu-next/d3d11:
        // "Selected swapchain format R10G10B10A2_UNORM (24), attempting to utilize it."
        // "Swapchain successfully configured to color space RGB_FULL_G22_NONE_P709 (0)!"
        int selFmt = text.IndexOf("Selected swapchain format ", StringComparison.OrdinalIgnoreCase);
        if (selFmt >= 0)
        {
            string rest = text[(selFmt + 26)..].Trim();
            int sp = rest.IndexOf(' ');
            if (sp > 0) format = rest[..sp].Trim();
        }
        int cfgCsp = text.IndexOf("configured to color space ", StringComparison.OrdinalIgnoreCase);
        if (cfgCsp >= 0)
        {
            string rest = text[(cfgCsp + 26)..].Trim();
            int sp = rest.IndexOf(' ');
            if (sp > 0) colorspace = rest[..sp].Trim().TrimEnd('!', '.');
        }
    }

    internal static string DetectHdrKind(string? gamma, string? colormatrix, double sigPeak,
        long profile = 0, bool baseLayer = false)
    {
        if (profile == 7 && baseLayer) return "HDR10";
        string g = gamma ?? "";
        string m = colormatrix ?? "";
        if (m.Contains("dolby", StringComparison.OrdinalIgnoreCase) || g.Contains("dolby", StringComparison.OrdinalIgnoreCase))
            return "Dolby Vision";
        if (g.Equals("pq", StringComparison.OrdinalIgnoreCase)) return profile > 0 ? "Dolby Vision" : "HDR10";
        if (g.Equals("hlg", StringComparison.OrdinalIgnoreCase)) return "HLG";
        if (sigPeak > 1.05) return "HDR10";
        return "";
    }

    private bool SelectedAudioTrackHasAtmos()
    {
        try
        {
            string? raw = _api.GetString(_mpv, "track-list");
            if (string.IsNullOrEmpty(raw)) return false;
            using var doc = JsonDocument.Parse(raw);
            foreach (var tr in doc.RootElement.EnumerateArray())
            {
                if (!tr.TryGetProperty("selected", out var sp) || sp.ValueKind != JsonValueKind.True) continue;
                string kind = tr.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                if (kind != "audio") continue;
                string title = tr.TryGetProperty("title", out var tlp) ? (tlp.GetString() ?? "") : "";
                string prof = tr.TryGetProperty("codec-profile", out var pp) ? (pp.GetString() ?? "") : "";
                string desc = tr.TryGetProperty("codec-desc", out var dp) ? (dp.GetString() ?? "") : "";
                if (title.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("joc", StringComparison.OrdinalIgnoreCase)
                    || prof.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("atmos", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Formats verified live audio backend telemetry without assuming unverified channel counts,
    /// HRTF activation, or specific Windows Spatial Audio encoder brands.
    /// </summary>
    internal static string FormatAudioOutputSummary(
        string mode,
        string currentAo,
        string outChannels,
        string outFormat,
        int outRate)
    {
        string khz = outRate >= 1000 ? $"{Math.Round(outRate / 100.0) / 10.0:0.#} kHz" : "";
        string ao = currentAo ?? "";

        if (outFormat.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase))
        {
            string bsCodec = outFormat["spdif-".Length..].ToUpperInvariant();
            return $"WASAPI Exclusive · Bitstream ({bsCodec})";
        }

        string fmtLabel = outFormat switch
        {
            "float" => "32-bit float",
            "s32" => "32-bit",
            "s24" => "24-bit",
            "s16" => "16-bit",
            _ => outFormat
        };
        string chain = string.Join(" ", new[] { outChannels, fmtLabel, khz }.Where(s => !string.IsNullOrEmpty(s)));
        if (string.IsNullOrEmpty(chain)) chain = "Format pending";

        // Only report OpenAL HRTF when current-ao is actually openal (never when it fell back to wasapi).
        if (ao.Equals("openal", StringComparison.OrdinalIgnoreCase))
        {
            string inCh = string.IsNullOrEmpty(outChannels) ? "PCM" : outChannels;
            return $"OpenAL Soft · {inCh} -> 3D Binaural HRTF";
        }

        string backend = string.IsNullOrEmpty(ao)
            ? "Audio output pending"
            : ao.Equals("wasapi", StringComparison.OrdinalIgnoreCase)
                ? (mode == "passthrough" ? "WASAPI" : "WASAPI Shared")
                : ao.ToUpperInvariant();

        if (mode == "hrtf")
            return $"{backend} (HRTF fallback) · {chain}";

        return $"{backend} · {chain}";
    }

    internal static int RenderedObjectCount(string codec, string? decoder, string? profile, int decodedChannels) =>
        WindowsObjectEvidence.Measure(codec, decoder, profile, decodedChannels) ?? 0;

    internal static string AudioDelivery(string format, bool atmos, int decoded, int output)
    {
        if (string.IsNullOrEmpty(format)) return "";
        if (format.StartsWith("spdif-", StringComparison.OrdinalIgnoreCase)) return "Encoded bitstream";
        string pcm = decoded > 0 && output > 0 && output < decoded
            ? $"PCM downmix · {decoded} → {output} channels" : "PCM";
        return atmos ? pcm + " · No Atmos objects" : pcm;
    }

    private void EventLoop()
    {
        while (!_disposed && !_stopReader && _mpv != IntPtr.Zero)
        {
            IntPtr evPtr = _api.mpv_wait_event(_mpv, 0.25);
            if (_stopReader || _disposed || evPtr == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(evPtr);
            if (ev.EventId == MpvNative.EventNone) continue;
            if (ev.EventId == MpvNative.EventShutdown) break;

            int sess = _session;
            switch (ev.EventId)
            {
                case MpvNative.EventLogMessage:
                    if (ev.Data != IntPtr.Zero)
                    {
                        var lm = Marshal.PtrToStructure<MpvNative.MpvEventLogMessage>(ev.Data);
                        string pfx = lm.Prefix != IntPtr.Zero ? (Marshal.PtrToStringUTF8(lm.Prefix) ?? "") : "";
                        if (_listening && pfx == "ffmpeg" && lm.Text != IntPtr.Zero) _speech.Read(Marshal.PtrToStringUTF8(lm.Text) ?? "");
                        if (_activeSurround.Length > 0)
                            WatchSurround(lm.Text != IntPtr.Zero ? (Marshal.PtrToStringUTF8(lm.Text) ?? "") : "");
                        if (pfx.Contains("d3d11", StringComparison.OrdinalIgnoreCase)
                            || pfx.Contains("libplacebo", StringComparison.OrdinalIgnoreCase))
                        {
                            string txt = lm.Text != IntPtr.Zero ? (Marshal.PtrToStringUTF8(lm.Text) ?? "") : "";
                            string lvl = lm.Level != IntPtr.Zero ? (Marshal.PtrToStringUTF8(lm.Level) ?? "") : "";
                            if (lvl.Equals("error", StringComparison.OrdinalIgnoreCase)
                                && (txt.Contains("shader", StringComparison.OrdinalIgnoreCase)
                                    || txt.Contains("glsl", StringComparison.OrdinalIgnoreCase)
                                    || txt.Contains("compile", StringComparison.OrdinalIgnoreCase)
                                    || txt.Contains("hook", StringComparison.OrdinalIgnoreCase)))
                            {
                                _lastShaderError = txt.Trim();
                                OnShaderError();
                            }
                            string fmt = _confirmedSwapchainFormat;
                            string csp = _confirmedSwapchainColorspace;
                            ParseSwapchainLogLine(pfx, txt, ref fmt, ref csp);
                            _confirmedSwapchainFormat = fmt;
                            _confirmedSwapchainColorspace = csp;
                        }
                    }
                    break;

                case MpvNative.EventFileLoaded:
                    _durationSec = _api.GetDouble(_mpv, "duration");
                    string gamma = _api.GetString(_mpv, "video-params/gamma") ?? "";
                    string matrix = _api.GetString(_mpv, "video-params/colormatrix") ?? "";
                    double sigPeak = _api.GetDouble(_mpv, "video-params/sig-peak");
                    _hdrKind = DetectHdrKind(gamma, matrix, sigPeak, DolbyProfile, _baseLayer);
                    _isHdrSource = !string.IsNullOrEmpty(_hdrKind);
                    double fps = _api.GetDouble(_mpv, "container-fps");
                    if (fps <= 0) fps = _api.GetDouble(_mpv, "estimated-vf-fps");
                    Volatile.Write(ref _lastVideoFps, fps);
                    _toneSessionId = _isLive ? 0 : sess;
                    _prepared = true;
                    UpdateAudioFilters();
                    ApplyVideoPipelineInternal();
                    ApplyToneString(_isLive ? "" : (_sessionHasTone ? _pendingTone : DefaultToneString));
                    ApplyAfrInternal();
                    if (_objectEngine)
                    {
                        WindowsSoundstage.StageProfile loadedStage;
                        lock (_lock) loadedStage = _audioStage;
                        WindowsObjectAudio.SendLiveStage(loadedStage);
                    }
                    try
                    {
                        int vw = (int)_api.GetInt64(_mpv, "video-params/w");
                        int vh = (int)_api.GetInt64(_mpv, "video-params/h");
                        string hw = _api.GetString(_mpv, "hwdec-current") ?? "none";
                        string voCur = _api.GetString(_mpv, "current-vo") ?? "";
                        _log?.Invoke("MPV", $"loaded {vw}x{vh}@{fps:0.##} hdr={(_isHdrSource ? _hdrKind : string.IsNullOrEmpty(gamma) ? "pending" : "sdr")} afr={_afrMode} vo={voCur} hwdec={hw} gpu=\"{_gpuInfo.AdapterName}\" vram={_gpuInfo.DedicatedVramMb}MB lowGpu={_gpuInfo.IsLowPowerIntegrated} computePeak={_activeComputePeak}");
                    }
                    catch { }
                    lock (_lock) { _guard.RestartSampling(); }
                    _emit("prepared", "null", sess);
                    if (_wantPlay) _api.mpv_set_property_string(_mpv, "pause", "no");
                    break;

                case MpvNative.EventAudioReconfig:
                    if (_prepared) UpdateAudioFilters();
                    break;

                case MpvNative.EventPlaybackRestart:
                    UpdateAudioFilters();
                    lock (_lock) { _guard.RestartSampling(); }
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
                            _emit("error", JsonSerializer.Serialize(_api.ErrorString(ef.Error)), sess);
                    }
                    break;

                case MpvNative.EventPropertyChange:
                    if (ev.ReplyUserdata >= 11 && ev.ReplyUserdata < 11 + (ulong)ObjectProperties.Length) { if (_prepared) UpdateAudioFilters(); break; }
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
                            MonitorOutput(sess, now, t);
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
                            lock (_lock) { _guard.RestartSampling(); }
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
                    else if (name == "current-tracks/sub/codec")
                    {
                        ApplySubtitleVisibility();
                    }
                    else if ((name == "video-params/gamma" || name == "video-params/colormatrix" ||
                        name == "video-params/primaries" || name == "current-tracks/video/dolby-vision-profile") && _prepared)
                    {
                        string g = _api.GetString(_mpv, "video-params/gamma") ?? "";
                        string m = _api.GetString(_mpv, "video-params/colormatrix") ?? "";
                        double pk = _api.GetDouble(_mpv, "video-params/sig-peak");
                        string kind = DetectHdrKind(g, m, pk, DolbyProfile, _baseLayer);
                        bool nextHdr = !string.IsNullOrEmpty(kind);
                        if (_isLive)
                        {
                            // A channel can name its colors only after the first frame, or change them later.
                            lock (_lock)
                            {
                                if (sess != _session || !_prepared) break;
                                _hdrKind = kind;
                                if (nextHdr == _isHdrSource && (nextHdr || SdrTransfer() == _sdrTransfer)) break;
                                _isHdrSource = nextHdr;
                                ApplyToneString("");
                            }
                            break;
                        }
                        if (nextHdr != _isHdrSource || !string.Equals(kind, _hdrKind, StringComparison.Ordinal)
                            || (_lutActive && !SupportsHdrLut()))
                        {
                            lock (_lock)
                            {
                                if (sess != _session || !_prepared) break;
                                _hdrKind = kind;
                                _isHdrSource = nextHdr;
                                RestoreRequestedPicture();
                                _log?.Invoke("MPV", $"source {(_isHdrSource ? _hdrKind : "SDR")} gamma={g} matrix={m} gamut={EffectiveGamut}");
                            }
                        }
                        // FILE_LOADED may precede the first decoded frame. Retry
                        // the plane selection without resetting drop protection.
                        else if (!nextHdr)
                        {
                            lock (_lock)
                            {
                                if (sess != _session || !_prepared) break;
                                if (_activeSdrEnhance && _gpuInfo.IsLowPowerIntegrated && _fastSdrEligible != CanUseFastSdr(m))
                                    ApplyToneString(_pendingTone);
                                else RefreshSdrPlan();
                            }
                        }
                    }
                    else if (name == "container-fps" && prop.Format == MpvNative.FormatDouble && prop.Data != IntPtr.Zero)
                    {
                        double lateFps = Marshal.PtrToStructure<double>(prop.Data);
                        if (lateFps > 0 && Math.Abs(lateFps - Volatile.Read(ref _lastVideoFps)) > 0.05)
                        {
                            Volatile.Write(ref _lastVideoFps, lateFps);
                            lock (_lock) { if (sess == _session) RefreshSdrPlan(); }
                            if (_prepared && _afrMode == "always" && _isFullscreen())
                                _displayRefresh.MatchFrameRate(_hwnd, lateFps);
                        }
                    }
                    break;
            }
        }
    }

    public void Dispose()
    {
        using var access = new EngineAccess(_engineGate);
        if (_disposed) return;
        _disposed = true;
        _available = false;
        ReleaseEngine();
        _displayRefresh.Dispose();
        _hdrLut.Dispose();
        _shaders.Dispose();
    }
}
