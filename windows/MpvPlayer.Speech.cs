namespace AuraTV;

internal sealed partial class MpvPlayer
{
    private readonly WindowsSpeech _speech = new();
    private volatile bool _listening;

    /// <summary>
    /// The first call starts to listen, so a film whose subtitles nobody synchronizes is not measured. The page then asks
    /// for about 15 seconds of playing, as it does on Android.
    /// </summary>
    public string AudioVadJson()
    {
        using var access = new EngineAccess(_engineGate);
        if (!_available || _mpv == IntPtr.Zero || !_prepared || _isLive) return "{}";
        // Sound that leaves as the original bitstream is not decoded: there is nothing to listen to.
        bool passthrough = (_api.GetString(_mpv, "audio-params/format") ?? "").StartsWith("spdif-", StringComparison.OrdinalIgnoreCase);
        int hz = (int)_api.GetInt64(_mpv, "audio-params/samplerate");
        lock (_lock)
            if (!_listening && !passthrough && hz > 0)
            {
                _speech.Clear();
                _listening = true;
                int result = _api.Command(_mpv, "af", "add", WindowsSpeech.Filter(hz));
                if (result < 0) _listening = false;
                _log?.Invoke("SUBS", $"auto-sync listens={_listening} hz={hz} result={result}");
            }
        return _speech.Json(passthrough, PositionMs());
    }

    /// <summary>Call under _lock.</summary>
    private void StopListening()
    {
        if (!_listening) return;
        _listening = false;
        _api.Command(_mpv, "af", "remove", WindowsSpeech.Label);
        _speech.Clear();
    }
}
