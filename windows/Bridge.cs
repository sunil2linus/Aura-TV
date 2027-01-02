using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    private readonly TorrentScraper _scraper;
    private readonly WindowsUpdater _updater;
    private readonly List<string> _vodLogs = new();
    private readonly object _logLock = new();
    private double _brightness = 1.0;

    internal Bridge(
        AuraShell shell,
        MpvPlayer player,
        HelperServer helper,
        SecureStore secure,
        DebridClient debrid,
        TorrentScraper scraper,
        WindowsUpdater updater)
    {
        _shell = shell;
        _player = player;
        _helper = helper;
        _secure = secure;
        _debrid = debrid;
        _scraper = scraper;
        _updater = updater;
    }

    private void AuraCallback(int reqId, string jsonPayload)
    {
        // Mirrors MainActivity.java auraCb: passes a JSON-escaped string to window.__auraCb(reqId, str)
        _shell.EvalScript($"window.__auraCb&&window.__auraCb({reqId},{JsonSerializer.Serialize(jsonPayload ?? "")});");
    }

    // ---- Platform & capabilities ----
    public string platform() => "windows";
    // The running executable may have a different version from OTA web assets.
    internal static string PackageVersion => typeof(Bridge).Assembly.GetName().Version!.ToString(4);
    public string version() => PackageVersion;
    public string model() => "Windows Desktop";
    public bool isTv() => true;
    public bool isMobile() => false;
    public bool isShield() => false;
    public bool isWifi() => true;
    public bool canUhd() => true;
    public bool supportsExoSdr() => true;
    public bool supportsNativeMultiview() => true;
    public bool supportsCatalogScan() => false;
    public bool isCatalogScanRunning() => false;
    public void catalogScan(bool on, int left, string title, string text) { }
    public string request() => "";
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
    /// <summary>What this program's helper has. Pages ask it before they offer anything of it.</summary>
    public string helperFeatures() => HelperServer.Features;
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
    public string audioDevices() => _player.AudioDevicesJson();
    public string audioStatus() => _player.AudioStatusJson();
    public bool setAuraAtmos(bool on) => _player.SetAuraAtmos(on);
    public bool adjustAudioStage(string spec) => _player.AdjustAudioStage(spec);
    public bool audioRouteChanged() => _player.AudioRouteChanged();
    public void suspend() => _player.Pause();
    public void restore() { }

    // ---- Live picture tuning (wired to libmpv) ----
    public bool supportsSdrBrightness() => true;
    // Picture choices an older app does not know. The page sends them only when they are listed here.
    public string sdrFeatures() => "scene";
    public bool previewSdrSplit(int session, string values) => _player.AdjustTone(session, values, split: true);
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
    // The shared player requests immersive mode on mobile. Window mode belongs to the desktop user.
    public void setFullscreen(bool on) { }
    public void toggleFullscreen() => _shell.ToggleFullscreen();
    public void toggleMiniPlayer() => _shell.ToggleMiniPlayer();
    public void setDisplayMode(string mode) { }
    public void setOrientation(string o) { }
    public void setAutoPiPEnabled(bool on) { }
    public string viewportInfo() => _shell.ViewportInfoJson();
    public void exit() => _shell.ExitApp();
    public void background() => _shell.MinimizeApp();

    // ---- External links ----
    public bool openLink(string url) => OpenBrowser(url);
    public bool openExternal(string url, string title) => OpenBrowser(url);
    private static bool OpenBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return false;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return true; }
        catch { return false; }
    }

    // ---- Text editing & stubs ----
    public void typeText(string cur, string hint) { }
    public void typeEnd() { }
    public bool editing() => false;
    public bool leftEdge() => false;
    public string audioVad() => _player.AudioVadJson();
    public string mvCapacity() => _shell.MultiviewCapacity();
    public bool mvPlay(int idx, string url, int x, int y, int w, int h) => _shell.PlayTile(idx, url, x, y, w, h);
    public void mvRect(int idx, int x, int y, int w, int h) => _shell.MoveTile(idx, x, y, w, h);
    public void mvStop(int idx) { if (idx > 0) _shell.StopTiles(idx); }
    public void mvStopAll() => _shell.StopTiles();

    // ---- Debrid & On-Device Torrent Scrapers (1:1 Android MainActivity contract) ----
    public string debridStatus() => _debrid.StatusJson();
    public bool setDebridKey(string service, string key)
        => service is "rd" or "tb" && key != null && _debrid.SetKeys(service == "rd" ? key : null, service == "tb" ? key : null);
    public void setScrapersEnabled(bool on) => _debrid.SetScrapersEnabled(on);
    public void setScraperIndexes(string json) => _scraper.SetIndexes(json);

    public void testDebridAsync(int reqId, string service, string key)
    {
        Task.Run(async () =>
        {
            string res = await _debrid.TestAsync(service, key);
            AuraCallback(reqId, res);
        });
    }

    public void resolveDebridAsync(int reqId, string debridUri)
    {
        Task.Run(async () =>
        {
            try
            {
                string url = await _debrid.ResolveAsync(debridUri);
                AuraCallback(reqId, JsonSerializer.Serialize(new { url, error = "" }));
            }
            catch (DebridClient.ProviderBlockedException b)
            {
                AuraCallback(reqId, JsonSerializer.Serialize(new { url = "", error = b.Message, retryAt = b.UntilMs }));
            }
            catch (Exception ex)
            {
                AuraCallback(reqId, JsonSerializer.Serialize(new { url = "", error = ex.Message ?? "Debrid resolution failed" }));
            }
        });
    }

    public void scrapeAsync(int reqId, string type, string imdb, string title, int year, int season, int ep)
    {
        Task.Run(async () =>
        {
            var res = await _scraper.ScrapeAsync(type, imdb, title, year, season, ep, background: false);
            AuraCallback(reqId, res.StreamsJson());
        });
    }

    public void scrapeWithStatusAsync(int reqId, string type, string imdb, string title, int year, int season, int ep, bool background)
    {
        Task.Run(async () =>
        {
            var res = await _scraper.ScrapeAsync(type, imdb, title, year, season, ep, background);
            AuraCallback(reqId, res.StatusJson());
        });
    }

    // ---- In-app Windows Auto-Updater (matches Android installApkUpdate contract) ----
    public bool canInstallApks() => true;
    public void openUnknownSources() { }
    public void installPackageUpdate(string version) => _updater.Start(version ?? "");
    /// <summary>Pages before 1.5.0.195, after a web rollback. The address they send is not used.</summary>
    public void installApkUpdate(string url) => _updater.StartFromOlderPage();
    public string readyApkVersion() => _updater.ReadyVersion;
    public void reopenApkInstaller() => _updater.Restart();
    /// <summary>Shows the checked ZIP and the program's folder, for an update by hand.</summary>
    public bool showUpdatePackage()
    {
        string zip = _updater.SavedPackage;
        if (zip.Length == 0 || !File.Exists(zip)) return false;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppContext.BaseDirectory.TrimEnd('\\')}\"") { UseShellExecute = false });
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = false });
            return true;
        }
        catch { return false; }
    }
    /// <summary>Once after an update was undone: {"version","reason"}, otherwise nothing.</summary>
    public string takeUndoneUpdate() => UpdateSwap.TakeUndone(AppContext.BaseDirectory) is { } u
        ? JsonSerializer.Serialize(new { version = u.Version, reason = u.Reason }) : "";

    // ---- Diagnostics, Logs & Crash reporting ----
    public void vodLog(string tag, string msg)
    {
        lock (_logLock)
        {
            _vodLogs.Add($"{DateTime.Now:HH:mm:ss.fff} [{tag}] {msg}");
            if (_vodLogs.Count > 1500) _vodLogs.RemoveAt(0);
        }
    }

    public void clearVodLog() { lock (_logLock) _vodLogs.Clear(); }

    public string exportVodLog(bool share)
    {
        lock (_logLock) return string.Join("\n", _vodLogs);
    }

    public string exportDiagLog(string metaJson)
    {
        try
        {
            bool viewOnly = false;
            if (!string.IsNullOrWhiteSpace(metaJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(metaJson);
                    viewOnly = doc.RootElement.TryGetProperty("viewOnly", out var vo) && vo.ValueKind == JsonValueKind.True;
                }
                catch { }
            }
            // What the page knows: its settings and its own last lines, which the log of the player alone does not say
            string page = "";
            try
            {
                using var meta = JsonDocument.Parse(metaJson ?? "");
                if (meta.RootElement.TryGetProperty("settings", out var st)) page += "settings " + st.GetRawText() + "\n";
                if (meta.RootElement.TryGetProperty("jsLogs", out var js) && js.ValueKind == JsonValueKind.Array)
                    page += string.Join("\n", js.EnumerateArray().Take(300).Select(l => "[page] " + l)) + "\n";
            }
            catch (JsonException) { }
            string header = $"Aura TV Windows {version()} | OS={Environment.OSVersion} | mpv={(_player.IsAvailable ? "ok" : _player.UnavailableReason)}\n";
            string logs;
            lock (_logLock) logs = string.Join("\n", _vodLogs);
            string full = HelperServer.Redact(header + page + logs + "\n");
            string tail = full.Length > 4500 ? "...(earlier lines omitted)...\n" + full[^4500..] : full;
            byte[] bytes = Encoding.UTF8.GetBytes(full);

            if (viewOnly)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = true, saved = false, shared = false, path = "", filename = "",
                    bytes = bytes.Length, token = "", urls = Array.Empty<string>(), tail
                });
            }

            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            string fname = $"AuraTV-diag-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            string path = Path.Combine(downloads, fname);
            File.WriteAllBytes(path, bytes);

            var (token, urls) = _helper.ShareLog(fname, full);
            return JsonSerializer.Serialize(new
            {
                ok = true, saved = true, shared = false, sharePending = false,
                path, filename = fname, bytes = bytes.Length, token, urls, tail
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    public string crashReport() => "";
    public void crashDone() { }
}
