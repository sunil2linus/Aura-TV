using System.Runtime.InteropServices;

namespace AuraTV;

/// <summary>
/// One Multiview channel without sound: an mpv of its own with plain scaling, no sound output, no subtitles and a small
/// buffer. MpvPlayer keeps everything else (sound, media keys, picture modes, resume).
/// </summary>
internal sealed class WindowsTile : IDisposable
{
    private static int _open;
    /// <summary>Tiles whose decoder and window are not released yet</summary>
    public static int Open => Volatile.Read(ref _open);

    private const int VoInitFailed = -15;
    private readonly MpvNative _api;
    private readonly IntPtr _mpv;
    private readonly Thread? _events;
    private readonly Action<string> _failed;
    private readonly Action _ready;
    private volatile bool _stop;
    private int _disposed;
    private bool _told;

    /// <param name="failed">"decoder": no room for one more video. "stream": this channel.</param>
    public WindowsTile(IntPtr window, string url, string agent, WindowsGpuProbe.GpuInfo gpu, Action<string> failed, Action ready)
    {
        _failed = failed;
        _ready = ready;
        _api = MpvNative.Default.Value;
        _mpv = _api.mpv_create();
        if (_mpv == IntPtr.Zero) throw new InvalidOperationException("mpv_create");
        long wid = window.ToInt64();
        _api.mpv_set_option(_mpv, "wid", MpvNative.FormatInt64, ref wid);
        foreach (var (name, value) in Options(agent, gpu)) _api.mpv_set_option_string(_mpv, name, value);
        int result = _api.mpv_initialize(_mpv);
        if (result < 0)
        {
            _api.mpv_terminate_destroy(_mpv);
            throw new InvalidOperationException(_api.ErrorString(result));
        }
        Interlocked.Increment(ref _open);
        _events = new Thread(Listen) { IsBackground = true, Name = "aura-tile-events" };
        _events.Start();
        if (_api.Command(_mpv, "loadfile", url, "replace") < 0) Fail("stream");
    }

    internal static (string, string)[] Options(string agent, WindowsGpuProbe.GpuInfo gpu) =>
    [
        ("config", "no"), ("vo", "gpu-next,gpu"), ("gpu-context", "d3d11"), ("hwdec", "d3d11va,auto-safe"),
        .. gpu.SelectAdapter ? new[] { ("d3d11-adapter", gpu.AdapterName) } : [],
        ("scale", "bilinear"), ("cscale", "bilinear"), ("dscale", "bilinear"), ("hdr-compute-peak", "no"),
        ("target-colorspace-hint", "no"), ("target-trc", "gamma2.2"), ("target-prim", "bt.709"), ("video-sync", "audio"),
        ("audio", "no"), ("ao", "null"), ("sid", "no"), ("sub-auto", "no"), ("ytdl", "no"), ("osc", "no"), ("osd-level", "0"),
        ("input-default-bindings", "no"), ("input-vo-keyboard", "no"), ("input-media-keys", "no"), ("stop-screensaver", "no"),
        ("idle", "yes"), ("keep-open", "no"), ("network-timeout", "20"), ("cache", "yes"),
        ("demuxer-max-bytes", "32MiB"), ("demuxer-max-back-bytes", "0"), ("user-agent", agent)
    ];

    internal static string Why(int error) => error == VoInitFailed ? "decoder" : "stream";

    private void Fail(string why)
    {
        if (_told || _stop) return;
        _told = true;
        _failed(why);
    }

    private void Listen()
    {
        bool first = false;
        while (!_stop)
        {
            IntPtr at = _api.mpv_wait_event(_mpv, 0.5);
            if (_stop || at == IntPtr.Zero) continue;
            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(at);
            if (ev.EventId == MpvNative.EventShutdown) return;
            if (ev.EventId == MpvNative.EventPlaybackRestart && !first) { first = true; _ready(); }
            if (ev.EventId != MpvNative.EventEndFile || ev.Data == IntPtr.Zero) continue;
            var end = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(ev.Data);
            // A channel has no end of its own: one that ends has stopped
            if (end.Reason == MpvNative.EndFileReasonError) Fail(Why(end.Error));
            else if (end.Reason == MpvNative.EndFileReasonEof) Fail("stream");
        }
    }

    /// <summary>A minimized window gives its decoder back; the channel is joined again where it is when it returns.</summary>
    public void Show(bool on)
    {
        if (Volatile.Read(ref _disposed) == 0) _api.mpv_set_property_string(_mpv, "vid", on ? "auto" : "no");
    }

    /// <summary>
    /// Call on the window's thread. mpv takes its picture window down together with the thread that made ours, so the wait
    /// for it happens elsewhere; gone runs when the decoder is released.
    /// </summary>
    public Task Close(Action? gone = null)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return Task.CompletedTask;
        _stop = true;
        _api.mpv_wakeup(_mpv);
        return Task.Run(() =>
        {
            _events?.Join();
            _api.mpv_terminate_destroy(_mpv);
            Interlocked.Decrement(ref _open);
            gone?.Invoke();
        });
    }

    public void Dispose() => Close();
}
