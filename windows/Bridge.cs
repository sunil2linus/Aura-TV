using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AuraTV;

/// <summary>COM-visible host bridge exposed to Aura TV's web app as window.APLAndroid.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDual)]
public sealed class Bridge
{
    private readonly AuraShell _shell;
    private readonly MpvPlayer _player;
    private readonly HelperServer _helper;
    private readonly SecureStore _secure;
    private readonly DebridClient _debrid;
    private readonly List<string> _vodLogs = new();
    private readonly object _logLock = new();
    private double _brightness = 1.0;

    internal Bridge(AuraShell shell, MpvPlayer player, HelperServer helper, SecureStore secure, DebridClient debrid)
    {
        _shell = shell;
        _player = player;
        _helper = helper;
        _secure = secure;
        _debrid = debrid;
    }

    // ---- Platform & capabilities ----
    public string platform() => "windows";
    public string version() => "1.5.0.155";
    public string model() => "Windows Desktop";
    public bool isTv() => true;
    public bool isShield() => false;
    public bool isWifi() => true;
    public bool canUhd() => true;
    public bool supportsExoSdr() => true;
    public bool supportsNativeMultiview() => false;
    public string memory()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            long totalMb = Math.Max(4096, info.TotalAvailableMemoryBytes / (1024 * 1024));
            return JsonSerializer.Serialize(new { total = totalMb, small = false });
        }
        catch { return "{\"total\":8192,\"small\":false}"; }
    }
    public void light(bool on) { }

    // ---- Helper & secure storage ----
    public void startHelper() => _helper.Start();
    public string helperToken() => _helper.Token;
    public string secureGet(string key) => _secure.Get(key);
    public bool secureSet(string key, string value) => _secure.Set(key, value);

    // ---- Player (libmpv) ----
    public void open(string url) => _player.OpenSession(url, 0);
    public void openSession(string url, int session) => _player.OpenSession(url, session);
    public void prepare() => _player.Prepare();
    public void play() => _player.Play();
    public void pause() => _player.Pause();
    public void stop() => _player.Stop();
    public void close() => _player.Close();
    public void seek(double ms, int id) => _player.Seek((long)ms, id);
    public double duration() => _player.DurationMs();
    public double position() => _player.PositionMs();
    public void rect(int x, int y, int w, int h) => _player.SetRect(x, y, w, h);
    public void method(string m) => _player.SetMethod(m);
    public string tracks() => _player.TracksJson();
    public string current() => _player.CurrentTracksJson();
    public void select(string type, int index) => _player.SelectTrack(type, index);
    public void subtitles(bool on) => _player.SetSubtitles(on);
    public void subtitleDelay(double ms) => _player.SetSubtitleDelay((long)ms);
    public void audioDelay(double ms) => _player.SetAudioDelay((long)ms);
    public void property(string key, string value) => _player.SetProperty(key, value);
    public string stats() => _player.StatsJson();
    public void suspend() => _player.Pause();
    public void restore() { }

    // ---- Live picture tuning (wired to libmpv) ----
    public int toneSession() => _player.ToneSession();
    public string toneMode() => _player.ToneMode();
    public bool adjustTone(int session, string values) => _player.AdjustTone(session, values);

    // ---- Volume & brightness ----
    public double getVolume() => _player.GetVolume();
    public void setVolume(double v) => _player.SetVolume(v);
    public double getBrightness() => _brightness;
    public void setBrightness(double b) => _brightness = Math.Clamp(b, 0.1, 1.0);
    public void resetBrightness() => _brightness = 1.0;

    // ---- Window & desktop chrome ----
    public void setFullscreen(bool on) => _shell.SetFullscreen(on);
    public void toggleFullscreen() => _shell.ToggleFullscreen();
    public void toggleMiniPlayer() => _shell.ToggleMiniPlayer();
    public void setDisplayMode(string mode) { }
    public void setOrientation(string o) { }
    public void setAutoPiPEnabled(bool on) { }
    public string viewportInfo() => _shell.ViewportInfoJson();
    public void exit() => _shell.ExitApp();
    public void background() => _shell.MinimizeApp();

    // ---- External links ----
    public void openLink(string url) => OpenBrowser(url);
    public void openExternal(string url, string title) => OpenBrowser(url);
    private static void OpenBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ---- Text editing & stubs ----
    public void typeText(string cur, string hint) { }
    public void typeEnd() { }
    public bool editing() => false;
    public bool leftEdge() => false;
    public string audioVad(string url, double startSec, double durSec) => "";
    public void mvPlay(int idx, string url, int x, int y, int w, int h) { }
    public void mvStop(int idx) { }
    public void mvStopAll() { }

    // ---- Debrid & scraper bridge ----
    public void setDebridKeys(string rd, string tb, string ad, string pm) => _debrid.SetKeys(rd, tb, ad, pm);
    public string debridStatus() => _debrid.StatusJson();
    public void setScrapersEnabled(bool on) { }
    public void setScraperIndexes(string json) { }

    public void testDebridAsync(string cbId, string provider, string key)
    {
        Task.Run(async () =>
        {
            string res = await _debrid.TestAsync(provider, key);
            _shell.EvalScript($"window.__aplDebridTest && window.__aplDebridTest({JsonSerializer.Serialize(cbId)}, {res});");
        });
    }

    public void resolveDebridAsync(string cbId, string url)
    {
        Task.Run(async () =>
        {
            string res = await _debrid.ResolveAsync(url);
            _shell.EvalScript($"window.__aplDebridResolve && window.__aplDebridResolve({JsonSerializer.Serialize(cbId)}, {res});");
        });
    }

    public void scrapeWithStatusAsync(string cbId, string queryJson)
    {
        // On-device torrent scraper port comes in Phase 2; return clean empty list so Stremio addons work seamlessly.
        _shell.EvalScript($"window.__aplScrapeResult && window.__aplScrapeResult({JsonSerializer.Serialize(cbId)}, {{\"items\":[],\"status\":[]}});");
    }

    // ---- Logs & crash reporting ----
    public void vodLog(string tag, string msg)
    {
        lock (_logLock)
        {
            _vodLogs.Add($"{DateTime.Now:HH:mm:ss.fff} [{tag}] {msg}");
            if (_vodLogs.Count > 1000) _vodLogs.RemoveAt(0);
        }
    }
    public void clearVodLog() { lock (_logLock) _vodLogs.Clear(); }
    public string exportVodLog()
    {
        lock (_logLock) return string.Join("\n", _vodLogs);
    }
    public string exportDiagLog() => exportVodLog();
    public string crashReport() => "";
    public void crashDone() { }
}
