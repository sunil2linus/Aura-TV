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
    private volatile string _activeMethod = "fit";

    private long _lastTimeEmitTicks;

    public bool IsAvailable => _available;
    public string UnavailableReason => _unavailableReason;

    public MpvPlayer(IntPtr videoHwnd, Action<string, string, int> emitEvent, Action<int, int, int, int> onRect)
    {
        _hwnd = videoHwnd;
        _emit = emitEvent;
        _onRect = onRect;
        InitMpv();
    }

    private void InitMpv()
    {
        try
        {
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
            MpvNative.mpv_set_option_string(_mpv, "tone-mapping", "bt.2446a");
            MpvNative.mpv_set_option_string(_mpv, "hdr-compute-peak", "yes");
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
                ApplyToneString(value);
            }
        }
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
        }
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
                var extra = new Dictionary<string, object>
                {
                    ["language"] = lang,
                    ["track_lang"] = lang,
                    ["name"] = title,
                    ["fourCC"] = codec,
                    ["codec"] = codec
                };
                if (ch > 0) extra["channels"] = ch;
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
        ApplyToneString(values);
        return true;
    }

    private void ApplyToneString(string values)
    {
        if (!_available || _mpv == IntPtr.Zero || string.IsNullOrWhiteSpace(values)) return;
        try
        {
            string[] v = values.Split(',');
            if (v.Length >= 10 && !_isHdrSource)
            {
                int detail = Math.Clamp(int.Parse(v[6], CultureInfo.InvariantCulture), 0, 100);
                int contrast = Math.Clamp(int.Parse(v[7], CultureInfo.InvariantCulture), 0, 100);
                int vibrance = Math.Clamp(int.Parse(v[8], CultureInfo.InvariantCulture), 0, 100);
                int deband = Math.Clamp(int.Parse(v[9], CultureInfo.InvariantCulture), 0, 100);
                double sharp = detail * 0.012;
                double cont = contrast * 0.12;
                double sat = vibrance * 0.18;
                MpvNative.mpv_set_property(_mpv, "sharpen", MpvNative.FormatDouble, ref sharp);
                MpvNative.mpv_set_property(_mpv, "contrast", MpvNative.FormatDouble, ref cont);
                MpvNative.mpv_set_property(_mpv, "saturation", MpvNative.FormatDouble, ref sat);
                MpvNative.mpv_set_property_string(_mpv, "deband", deband > 0 ? "yes" : "no");
            }
            else if (v.Length >= 5 && _isHdrSource)
            {
                int gamma10 = Math.Clamp(int.Parse(v[3], CultureInfo.InvariantCulture), 18, 25);
                int mid = Math.Clamp(int.Parse(v[4], CultureInfo.InvariantCulture), -3, 3);
                double gamma = (22 - gamma10) * 4.0 + mid * 2.5;
                MpvNative.mpv_set_property(_mpv, "gamma", MpvNative.FormatDouble, ref gamma);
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
            string hwdec = MpvNative.GetString(_mpv, "hwdec-current") ?? "software";
            string primaries = MpvNative.GetString(_mpv, "video-params/primaries") ?? "";
            string gamma = MpvNative.GetString(_mpv, "video-params/gamma") ?? "";
            long vbr = MpvNative.GetInt64(_mpv, "video-bitrate");
            long abr = MpvNative.GetInt64(_mpv, "audio-bitrate");
            int ch = (int)MpvNative.GetInt64(_mpv, "audio-params/channel-count");
            int rate = (int)MpvNative.GetInt64(_mpv, "audio-params/samplerate");
            long dropped = MpvNative.GetInt64(_mpv, "frame-drop-count");
            double buffered = MpvNative.GetDouble(_mpv, "demuxer-cache-duration");

            string hdr = "";
            if (gamma.Equals("pq", StringComparison.OrdinalIgnoreCase)) hdr = "HDR10";
            else if (gamma.Equals("hlg", StringComparison.OrdinalIgnoreCase)) hdr = "HLG";
            else if (gamma.Contains("dolby", StringComparison.OrdinalIgnoreCase)) hdr = "Dolby Vision";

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
                ["sdrOutput"] = string.IsNullOrEmpty(hdr) ? "libmpv Direct3D11 (SDR)" : $"libmpv libplacebo ({hdr} -> SDR)"
            };
            if (!string.IsNullOrEmpty(hdr)) o["hdr"] = hdr;
            if (!string.IsNullOrEmpty(primaries)) o["sdrColor"] = primaries;
            return JsonSerializer.Serialize(o);
        }
        catch { return "{}"; }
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
                    _isHdrSource = gamma.Equals("pq", StringComparison.OrdinalIgnoreCase)
                                || gamma.Equals("hlg", StringComparison.OrdinalIgnoreCase)
                                || gamma.Contains("dolby", StringComparison.OrdinalIgnoreCase);
                    _toneSessionId = sess;
                    _prepared = true;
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
                    break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _available = false;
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
