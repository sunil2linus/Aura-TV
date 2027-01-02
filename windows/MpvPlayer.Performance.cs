namespace AuraTV;

internal sealed partial class MpvPlayer
{
    private readonly WindowsDropGuard _guard = new();
    private readonly WindowsHdrLut _hdrLut = new();
    private string _guardMode = "auto";
    private bool _lutActive;
    private bool _trimLutActive;
    private bool _hasTrim;
    private bool _fastSdrEligible, _sceneSdr;
    // Once the scene meter has failed on this GPU every later video uses the fixed curve. Stream Info says so.
    private volatile bool _meterFailed;
    private WindowsSdrPlan _sdrPlan;
    private bool _sdrLut, _sdrLuma, _sdrColor, _sdrSpatial;
    private string SdrStatus => !_activeSdrEnhance ? "Off" :
        _sdrLuma ? (_sdrLut ? "Performance (Tier 1) · Luma + color LUT" : "Performance (Tier 1) · Luma") :
        _sdrLut ? "Performance (Tier 1) · Color LUT" : $"libplacebo GPU · {WindowsSdrShader.TierLabel(_activeSdrTier)}";

    private bool CanUseFastSdr(string? matrix) =>
        !_splitSdr && !_sceneSdr && EffectiveGamut == "bt709" &&
        _activeSdrTier == WindowsSdrShader.TierPerformance && _gpuInfo.IsLowPowerIntegrated &&
        (!_sdrSpatial || matrix is "bt.709" or "bt.601") &&
        _api.GetString(_mpv, "current-vo") == "gpu-next";

    private WindowsSdrPlan.Source SdrSource()
    {
        double fps = _api.GetDouble(_mpv, "container-fps");
        if (fps <= 0) fps = Volatile.Read(ref _lastVideoFps);
        return new((int)_api.GetInt64(_mpv, "video-params/w"), (int)_api.GetInt64(_mpv, "video-params/h"), fps,
            _api.GetString(_mpv, "video-params/gamma") ?? "", _api.GetString(_mpv, "video-params/primaries") ?? "");
    }

    private WindowsSdrPlan PlanSdr(string[] tone)
    {
        int Percent(int i) => tone.Length > i && tone.Length >= 10 &&
            int.TryParse(tone[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n)
            ? Math.Clamp(n, 0, 100) : 0;
        _sdrRequest = new(Percent(6), Percent(7), Percent(8), Percent(9), Percent(11),
            tone.Length >= 11 ? tone[10] : "auto", WindowsSdrPlan.IsFixedScene(tone));
        return WindowsSdrPlan.Decide(_sdrRequest, SdrSource(), _guard.Sdr, _gpuInfo.IsLowPowerIntegrated, !_meterFailed);
    }
    private WindowsSdrPlan.Request _sdrRequest;

    // The size, frame rate and transfer can arrive after the file was opened. Apply again only if they change the answer.
    private void RefreshSdrPlan()
    {
        if (_isHdrSource || _isLive || _mpvPicture || !_prepared) return;
        if (PlanSdr(_pendingTone.Split(',')) != _sdrPlan || SdrTransfer() != _sdrTransfer) ApplyToneString(_pendingTone);
    }

    // SDR for a Rec.709 picture leaves in the transfer it came in, so nothing is converted and zero effects change no
    // pixel. A wide gamut needs the conversion, and the display then expects gamma 2.2.
    private string SdrTransfer() => EffectiveGamut == "bt709" &&
        _api.GetString(_mpv, "video-params/gamma") is null or "" or "bt.1886" ? "bt.1886" : "gamma2.2";
    private string _sdrTransfer = "";

    private void ApplySdrBase()
    {
        // The HDR target peak does not belong here: with 135 nits mpv tone maps SDR's 203 nit white as well, which
        // lifts the midtones and flattens the highlights of every SDR video before any Aura setting.
        _api.mpv_set_property_string(_mpv, "target-peak", "auto");
        _sdrTransfer = SdrTransfer();
        _api.mpv_set_property_string(_mpv, "target-trc", _sdrTransfer);
        _activeTargetPeak = 0;
    }

    private void OnShaderError()
    {
        lock (_lock)
        {
            if (!_sceneSdr || _meterFailed) return;
            _meterFailed = true;
            _log?.Invoke("MPV", "Scene meter unavailable, using the fixed SDR curve: " + _lastShaderError);
            if (_prepared && !_isHdrSource) ApplyToneString(_pendingTone);
        }
    }

    private void ApplySdr(WindowsSdrPlan plan)
    {
        _sdrPlan = plan;
        int detail = plan.Spatial ? _sdrRequest.Detail : 0, deband = plan.Spatial ? _sdrRequest.Deband : 0;
        int contrast = plan.Color ? _sdrRequest.Contrast : 0, vibrance = plan.Color ? _sdrRequest.Vibrance : 0;
        int brightness = plan.Color ? _sdrRequest.Brightness : 0, tier = plan.Tier;
        _sdrSpatial = plan.Spatial;
        _sdrColor = plan.Color;
        _sceneSdr = plan.Meter;
        _activeSdrEnhance = plan.Enhance;
        _activeSdrTier = plan.Tier;
        _sdrLuma = false;
        _fastSdrEligible = CanUseFastSdr(_api.GetString(_mpv, "video-params/colormatrix"));
        if (_fastSdrEligible)
        {
            if (_sdrColor)
            {
                try
                {
                    string path = _hdrLut.GetPath(new(0, false, 0, 0, 22, true, contrast, vibrance, brightness));
                    _sdrLut = _api.mpv_set_property_string(_mpv, "target-lut", path) >= 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Invoke("MPV", "SDR color LUT unavailable: " + ex.GetType().Name);
                }
            }
            if (!_sdrColor || _sdrLut)
            {
                _sdrLuma = _sdrSpatial;
                ApplyUserShader("aura-sdr-enhance", _sdrLuma ? WindowsSdrShader.BuildLuma(detail, deband) : null);
                return;
            }
        }
        ApplyUserShader("aura-sdr-enhance", _activeSdrEnhance
            ? WindowsSdrShader.BuildSdrEnhanceGlsl(detail, contrast, vibrance, deband, tier, brightness, _splitSdr, _sceneSdr,
                plan.Structure, plan.MeterGamma, plan.MeterLuma) : null);
    }

    private long _lastDropReport;
    private long _lastReportTicks;
    private string EffectiveGamut => _isLive || _guard.Temporary709
        ? "bt709" : _sdrGamut;

    internal static string ResolveAfr(string? mode, bool lowGpu) =>
        string.IsNullOrWhiteSpace(mode) || mode == "auto" ? (lowGpu ? "off" : "seamless") : NormalizeAfrMode(mode);

    private void SetGuardMode(string value)
    {
        string mode = value is "off" or "wide" ? value : "auto";
        if (_guardMode == mode) return;
        _guardMode = mode;
        RestoreRequestedPicture();
    }

    private void RestoreRequestedPicture()
    {
        lock (_lock)
        {
            _guard.Reset();
            ClearLut();
            ApplyVideoPipelineInternal();
            if (_prepared) ApplyToneString(_pendingTone);
        }
    }

    private void ClearLut()
    {
        if (!_available || _mpv == IntPtr.Zero) return;
        if (_lutActive) _api.mpv_set_property_string(_mpv, "lut", "");
        if (_trimLutActive || _sdrLut) _api.mpv_set_property_string(_mpv, "target-lut", "");
        _lutActive = _trimLutActive = _sdrLut = false;
    }

    // Unlike "lut-type=conversion", target-lut runs AFTER mpv reshapes and
    // tone maps each frame. Never apply the HDR10 conversion cube to DV.
    private bool TryApplyOutputTrim(int shadows, int mid, int gamma)
    {
        if (!_hasTrim || !_gpuInfo.IsLowPowerIntegrated ||
            _api.GetString(_mpv, "current-vo") != "gpu-next") return false;
        try
        {
            string path = _hdrLut.GetPath(new(0, false, shadows, mid, gamma, OutputTrim: true));
            if (_api.mpv_set_property_string(_mpv, "target-lut", path) < 0) return false;
            _trimLutActive = true;
            _api.mpv_set_property_string(_mpv, "glsl-shaders", "");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke("MPV", "Output trim LUT unavailable: " + ex.GetType().Name);
            return false;
        }
    }

    private bool SupportsHdrLut()
    {
        // A conversion LUT replaces normal tone mapping. Never feed it HLG,
        // Dolby Vision, unverified color spaces or a different GPU backend.
        if (_hdrKind != "HDR10" || _api.GetString(_mpv, "current-vo") != "gpu-next" ||
            _api.GetString(_mpv, "video-params/gamma") != "pq" ||
            _api.GetString(_mpv, "video-params/primaries") != "bt.2020" ||
            _api.GetString(_mpv, "video-params/colormatrix") != "bt.2020-ncl" ||
            _api.GetInt64(_mpv, "current-tracks/video/dolby-vision-profile") > 0) return false;
        return _sdrGamut == "bt2020" || (UsesSignaledColorspaceHint(_sdrGamut) &&
            _confirmedSwapchainColorspace == "RGB_FULL_G22_NONE_P2020");
    }

    private bool TryApplyHdrLut(int peak, int shadows, int mid, int gamma)
    {
        if (_guard.Current != WindowsDropGuard.Stage.WideLut || !SupportsHdrLut()) return false;
        try
        {
            string path = _hdrLut.GetPath(new(peak, _sdrGamut == "p3", shadows, mid, gamma));
            if (_api.mpv_set_property_string(_mpv, "lut-type", "conversion") < 0 ||
                _api.mpv_set_property_string(_mpv, "lut", path) < 0) return false;
            _lutActive = true;
            _api.mpv_set_property_string(_mpv, "glsl-shaders", "");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke("MPV", "HDR LUT unavailable: " + ex.GetType().Name);
            return false;
        }
    }

    private void MonitorOutput(int session, long now, double position)
    {
        if (_isLive || _guardMode == "off") return;
        lock (_lock)
        {
            if (session != _session || !_prepared || !_available || _mpvPicture) return;
            if (!_isHdrSource && !_activeSdrEnhance && _guard.Sdr != WindowsDropGuard.SdrStage.Paused) return;
            if (!_wantPlay || _pendingSeekId != 0 || _buffering)
            {
                _guard.RestartSampling();
                return;
            }
            long drops = _api.GetInt64(_mpv, "frame-drop-count", -1);
            if (drops < 0) return;
            if (now - _lastReportTicks >= 15000 && drops > _lastDropReport)
                LogRenderStats(now, drops);
            bool sustained = _guard.SustainedDrops(now, position, drops);
            if (_guard.TryRecover())
            {
                ClearLut();
                ApplyVideoPipelineInternal();
                ApplyToneString(_pendingTone);
                _log?.Invoke("MPV", "Restored requested picture after smooth playback");
                return;
            }
            if (!sustained) return;
            if (!_isHdrSource)
            {
                if (!_guard.AdvanceSdr(_activeSdrTier, _sdrSpatial, _sdrColor, _sceneSdr)) return;
                LogRenderStats(now, drops);
                ApplyToneString(_pendingTone);
                _log?.Invoke("MPV", $"SDR guard voDrop={drops} stage={_guard.Sdr} processing={SdrStatus}");
                return;
            }
            bool allow709 = !_dvDisplayMapping && _guardMode == "auto" && UsesSignaledColorspaceHint(_sdrGamut);
            bool canUseLut = _guard.Current == WindowsDropGuard.Stage.Original &&
                _sdrGamut != "bt709" && _hdrKind == "HDR10" && SupportsHdrLut();
            if (!_guard.Advance(canUseLut, allow709,
                canSimplify: !_lutActive, canSkipTrim: _hasTrim)) return;
            LogRenderStats(now, drops);
            ApplyVideoPipelineInternal();
            ApplyToneString(_pendingTone);
            _log?.Invoke("MPV", $"HDR guard voDrop={drops} requested={_sdrGamut} active={EffectiveGamut} stage={_guard.Current} lut={_lutActive} trimLut={_trimLutActive}");
        }
    }
}
