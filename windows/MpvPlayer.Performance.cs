namespace AuraTV;

internal sealed partial class MpvPlayer
{
    private readonly WindowsDropGuard _guard = new();
    private readonly WindowsHdrLut _hdrLut = new();
    private string _guardMode = "auto";
    private bool _lutActive;
    private bool _trimLutActive;
    private bool _hasTrim;
    private bool _fastSdrEligible;
    private bool _sdrLut, _sdrLuma, _sdrColor, _sdrSpatial;
    private string SdrStatus => !_activeSdrEnhance ? "Off" :
        _sdrLuma ? (_sdrLut ? "Performance (Tier 1) · Luma + color LUT" : "Performance (Tier 1) · Luma") :
        _sdrLut ? "Performance (Tier 1) · Color LUT" : $"libplacebo GPU · {WindowsSdrShader.TierLabel(_activeSdrTier)}";

    private bool CanUseFastSdr(string? matrix) =>
        _activeSdrTier == WindowsSdrShader.TierPerformance && _gpuInfo.IsLowPowerIntegrated &&
        (!_sdrSpatial || matrix is "bt.709" or "bt.601") &&
        MpvNative.GetString(_mpv, "current-vo") == "gpu-next";

    private void ApplySdr(int detail, int contrast, int vibrance, int deband, int tier)
    {
        if (_guard.Sdr != WindowsDropGuard.SdrStage.Original) tier = WindowsSdrShader.TierPerformance;
        if (_guard.Sdr is WindowsDropGuard.SdrStage.ColorOnly or WindowsDropGuard.SdrStage.Paused)
            deband = detail = 0;
        if (_guard.Sdr == WindowsDropGuard.SdrStage.Paused) vibrance = contrast = 0;
        _sdrSpatial = detail > 0 || deband > 0;
        _sdrColor = vibrance > 0 || contrast > 0;
        _activeSdrEnhance = _sdrSpatial || _sdrColor;
        _activeSdrTier = _activeSdrEnhance ? tier : 0;
        _sdrLuma = false;
        _fastSdrEligible = CanUseFastSdr(MpvNative.GetString(_mpv, "video-params/colormatrix"));
        if (_fastSdrEligible)
        {
            if (_sdrColor)
            {
                try
                {
                    string path = _hdrLut.GetPath(new(0, false, 0, 0, 22, true, contrast, vibrance));
                    _sdrLut = MpvNative.mpv_set_property_string(_mpv, "target-lut", path) >= 0;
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
            ? WindowsSdrShader.BuildSdrEnhanceGlsl(detail, contrast, vibrance, deband, tier) : null);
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
        if (_lutActive) MpvNative.mpv_set_property_string(_mpv, "lut", "");
        if (_trimLutActive || _sdrLut) MpvNative.mpv_set_property_string(_mpv, "target-lut", "");
        _lutActive = _trimLutActive = _sdrLut = false;
    }

    // Unlike "lut-type=conversion", target-lut runs AFTER mpv reshapes and
    // tone maps each frame. Never apply the HDR10 conversion cube to DV.
    private bool TryApplyOutputTrim(int shadows, int mid, int gamma)
    {
        if (!_hasTrim || !_gpuInfo.IsLowPowerIntegrated ||
            MpvNative.GetString(_mpv, "current-vo") != "gpu-next") return false;
        try
        {
            string path = _hdrLut.GetPath(new(0, false, shadows, mid, gamma, OutputTrim: true));
            if (MpvNative.mpv_set_property_string(_mpv, "target-lut", path) < 0) return false;
            _trimLutActive = true;
            MpvNative.mpv_set_property_string(_mpv, "glsl-shaders", "");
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
        if (_hdrKind != "HDR10" || MpvNative.GetString(_mpv, "current-vo") != "gpu-next" ||
            MpvNative.GetString(_mpv, "video-params/gamma") != "pq" ||
            MpvNative.GetString(_mpv, "video-params/primaries") != "bt.2020" ||
            MpvNative.GetString(_mpv, "video-params/colormatrix") != "bt.2020-ncl" ||
            MpvNative.GetInt64(_mpv, "current-tracks/video/dolby-vision-profile") > 0) return false;
        return _sdrGamut == "bt2020" || (UsesSignaledColorspaceHint(_sdrGamut) &&
            _confirmedSwapchainColorspace == "RGB_FULL_G22_NONE_P2020");
    }

    private bool TryApplyHdrLut(int peak, int shadows, int mid, int gamma)
    {
        if (_guard.Current != WindowsDropGuard.Stage.WideLut || !SupportsHdrLut()) return false;
        try
        {
            string path = _hdrLut.GetPath(new(peak, _sdrGamut == "p3", shadows, mid, gamma));
            if (MpvNative.mpv_set_property_string(_mpv, "lut-type", "conversion") < 0 ||
                MpvNative.mpv_set_property_string(_mpv, "lut", path) < 0) return false;
            _lutActive = true;
            MpvNative.mpv_set_property_string(_mpv, "glsl-shaders", "");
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
        if (!_gpuInfo.IsLowPowerIntegrated || _isLive) return;
        lock (_lock)
        {
            if (session != _session || !_prepared || !_available) return;
            if (!_isHdrSource && !_activeSdrEnhance) return;
            if (!_wantPlay || _pendingSeekId != 0 || _buffering)
            {
                _guard.RestartSampling();
                return;
            }
            long drops = MpvNative.GetInt64(_mpv, "frame-drop-count", -1);
            if (drops < 0) return;
            if (now - _lastReportTicks >= 15000 && drops > _lastDropReport)
                LogRenderStats(now, drops);
            if (_guardMode == "off" || !_guard.SustainedDrops(now, position, drops)) return;
            if (!_isHdrSource)
            {
                if (!_guard.AdvanceSdr(_activeSdrTier, _sdrSpatial, _sdrColor)) return;
                LogRenderStats(now, drops);
                ApplyToneString(_pendingTone);
                _log?.Invoke("MPV", $"SDR guard voDrop={drops} stage={_guard.Sdr} processing={SdrStatus}");
                return;
            }
            bool allow709 = _guardMode == "auto" && UsesSignaledColorspaceHint(_sdrGamut);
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
