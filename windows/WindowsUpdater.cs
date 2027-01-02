using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>
/// Downloads one exact version of the Windows package, checks it and then either
///   - replaces this program after it closes, when the release is signed by a key this version trusts
///     and its folder can be written to, or
///   - leaves the checked ZIP in Downloads for the user to unpack, and says why.
/// It talks to the page the way Android's installer does (window.__aplUpdateState).
/// </summary>
internal sealed partial class WindowsUpdater : IDisposable
{
    private const string Releases = "https://github.com/sunil2linus/Aura-TV/releases/download/aura-tv-windows-latest/";
    private const string VersionList = "https://raw.githubusercontent.com/sunil2linus/Aura-TV/aura-tv/app/version.json";

    internal sealed record Places(string Target, string Work, string Downloads);

    private readonly Action<string> _emitStateJson;
    private readonly Action _requestExit;
    private readonly Action<string, string>? _log;
    private readonly Func<bool> _playing;
    private readonly string _running;
    private readonly UpdateKeys _keys;
    private readonly Places _places;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lock = new();

    private bool _busy;
    private string _ready = "";
    private string _saved = "";

    public WindowsUpdater(Action<string> emitStateJson, Action requestExit, Action<string, string>? log, Func<bool> playing,
        string running, UpdateKeys? keys = null, Places? places = null, HttpMessageHandler? net = null)
    {
        _emitStateJson = emitStateJson;
        _requestExit = requestExit;
        _log = log;
        _playing = playing;
        _running = running;
        _keys = keys ?? UpdateKeys.Pinned();
        _places = places ?? new Places(AppContext.BaseDirectory.TrimEnd('\\', '/'),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV", "update"), DownloadsFolder());
        _http = net is null ? new HttpClient() : new HttpClient(net);
        _http.Timeout = TimeSpan.FromMinutes(20);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraTV/1.5 (Windows)");
    }

    /// <summary>The version waiting for a restart, or nothing.</summary>
    public string ReadyVersion { get { lock (_lock) return _ready; } }

    /// <summary>The checked ZIP of a by-hand update, for "Show in Folder".</summary>
    public string SavedPackage { get { lock (_lock) return _saved; } }

    /// <summary>The user (or the page, when nothing plays) asked for the swap: Program does it once the windows are closed.</summary>
    public bool SwapRequested { get; private set; }

    internal static bool IsAllowedUpdateUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return false;
        string host = uri.Host.ToLowerInvariant();
        if (host == "github.com") return uri.AbsolutePath.StartsWith("/sunil2linus/Aura-TV/", StringComparison.OrdinalIgnoreCase);
        return host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public void Start(string version) => Begin(() => Task.FromResult(version), olderPage: false);

    /// <summary>A page older than 1.5.0.195 (a web rollback) gives an address instead of a version, and cannot show a by-hand update.</summary>
    public void StartFromOlderPage() => Begin(async () =>
    {
        using var doc = JsonDocument.Parse(await Fetch(VersionList + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 1024 * 1024));
        return doc.RootElement.GetProperty("platforms").GetProperty("windows").GetProperty("package").GetString() ?? "";
    }, olderPage: true);

    private void Begin(Func<Task<string>> version, bool olderPage)
    {
        lock (_lock)
        {
            if (_busy) return;
            _busy = true;
        }
        _ = Task.Run(async () =>
        {
            try { await Run(version, olderPage); }
            catch (Exception e) when (!_stop.IsCancellationRequested)
            {
                _log?.Invoke("UPDATE", "failed: " + e.GetType().Name + (e is UpdateException ? " " + e.Message : ""));
                Emit("error", error: Explain(e));
            }
            catch (Exception) { }
            finally
            {
                DeleteWork();
                lock (_lock) _busy = false;
            }
        });
    }

    private static string Explain(Exception e) => e switch
    {
        UpdateException => e.Message,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "This version is not published for Windows yet.",
        HttpRequestException or TaskCanceledException => "The download did not finish. Check the internet connection.",
        IOException io when (io.HResult & 0xFFFF) is 0x70 or 0x27 or 28 => "There is not enough free disk space.",
        UnauthorizedAccessException or IOException => "A file could not be written.",
        _ => "The update could not be checked."
    };

    private async Task Run(Func<Task<string>> which, bool olderPage)
    {
        Emit("downloading");
        string version = await which();
        if (!VersionShape().IsMatch(version)) throw new UpdateException("The update's description is damaged.");
        lock (_lock) { _ready = ""; _saved = ""; }

        string baseUrl = Releases + "aura-tv-windows-x64-" + version;
        byte[] raw = await Fetch(baseUrl + ".json", UpdateManifest.MaxManifest);
        bool signed = false;
        if (_keys.Any)
        {
            // From the first version with a pinned key on, a release without a good signature is refused outright.
            byte[] sig;
            try { sig = await Fetch(baseUrl + ".json.sig", UpdateManifest.MaxManifest); }
            catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { throw new UpdateException("The update is not signed."); }
            if (!_keys.Verify(raw, sig)) throw new UpdateException("The update's signature is not valid.");
            signed = true;
        }
        var m = UpdateManifest.Parse(raw, version, _running);

        DeleteWork();
        string work = Path.Combine(_places.Work, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        NeedSpace(work, m.Size + m.Expanded);
        string zip = Path.Combine(work, m.Asset), stage = Path.Combine(work, "staged");
        await Download(Releases + m.Asset, zip, m.Size);

        Emit("checking", 97);
        UpdatePackage.CheckFile(zip, m);
        UpdatePackage.Extract(zip, stage, m);
        UpdatePackage.CheckStaged(stage, version);
        _log?.Invoke("UPDATE", $"checked {version}, signed={signed}");

        if (!signed || !UpdateSwap.Writable(_places.Target))
        {
            string reason = signed ? "protected" : "unsigned";
            string saved = Save(zip);
            lock (_lock) _saved = saved;
            _log?.Invoke("UPDATE", "by hand: " + reason);
            if (olderPage) Emit("error", error: $"The checked download is in {saved}. Close Aura TV and unpack it over the Aura TV folder.");
            else Emit("manual", 100, path: saved, folder: _places.Target, reason: reason);
            return;
        }

        NeedSpace(_places.Target, m.Expanded);
        UpdateSwap.Prepare(_places.Target, stage, _running, version);
        lock (_lock) _ready = version;
        // Never close the player on someone who started a film while this was downloading
        if (_playing()) Emit("ready", 100);
        else Restart();
    }

    public void Restart()
    {
        lock (_lock)
        {
            if (_ready.Length == 0) return;
            SwapRequested = true;
        }
        Emit("installing", 100);
        _requestExit();
    }

    private async Task<byte[]> Fetch(string url, int max)
    {
        using var res = await Get(url);
        await using var net = await res.Content.ReadAsStreamAsync(_stop.Token);
        using var all = new MemoryStream();
        byte[] buf = new byte[8192];
        int n;
        while ((n = await net.ReadAsync(buf, _stop.Token)) > 0)
        {
            if (all.Length + n > max) throw new UpdateException("The update's description is damaged.");
            all.Write(buf, 0, n);
        }
        return all.ToArray();
    }

    private async Task<HttpResponseMessage> Get(string url)
    {
        if (!IsAllowedUpdateUrl(url)) throw new UpdateException("Blocked an unknown update address.");
        var res = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, _stop.Token);
        try
        {
            res.EnsureSuccessStatusCode();
            if (!IsAllowedUpdateUrl(res.RequestMessage?.RequestUri?.ToString())) throw new UpdateException("Blocked an unknown update address.");
            return res;
        }
        catch { res.Dispose(); throw; }
    }

    private async Task Download(string url, string file, long size)
    {
        using var res = await Get(url);
        await using var net = await res.Content.ReadAsStreamAsync(_stop.Token);
        await using var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        byte[] buf = new byte[65536];
        long loaded = 0, lastEmit = 0;
        int n;
        while ((n = await net.ReadAsync(buf, _stop.Token)) > 0)
        {
            if ((loaded += n) > size) throw new UpdateException("The download does not match the release.");
            await fs.WriteAsync(buf.AsMemory(0, n), _stop.Token);
            long now = Environment.TickCount64;
            if (now - lastEmit < 150) continue;
            lastEmit = now;
            Emit("downloading", (int)(loaded * 95 / size), loaded, size);
        }
    }

    internal static Func<string, long> FreeSpace = folder => new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace;

    private static void NeedSpace(string folder, long bytes)
    {
        long free;
        try { free = FreeSpace(Path.GetFullPath(folder)); }
        catch { return; }   // a network folder: the copy itself will tell
        if (free < bytes + 50L * 1024 * 1024) throw new UpdateException("There is not enough free disk space.");
    }

    private string Save(string zip)
    {
        Directory.CreateDirectory(_places.Downloads);
        string name = Path.GetFileNameWithoutExtension(zip), path = Path.Combine(_places.Downloads, name + ".zip");
        // never over something of the user's
        for (int i = 2; File.Exists(path) || Directory.Exists(path); i++) path = Path.Combine(_places.Downloads, $"{name} ({i}).zip");
        File.Move(zip, path);
        return path;
    }

    private void DeleteWork()
    {
        try { if (Directory.Exists(_places.Work)) Directory.Delete(_places.Work, true); } catch { }
    }

    private static string DownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out nint p) == 0)
                {
                    string path = Marshal.PtrToStringUni(p) ?? "";
                    Marshal.FreeCoTaskMem(p);
                    if (path.Length > 0) return path;
                }
            }
            catch { }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token, out nint path);

    [GeneratedRegex(@"^\d{1,5}(\.\d{1,5}){3}$")]
    private static partial Regex VersionShape();

    private void Emit(string state, int pct = 0, long loaded = 0, long total = 0, string error = "", string path = "", string folder = "", string reason = "") =>
        _emitStateJson(JsonSerializer.Serialize(new { state, pct, loaded, total, error, path, folder, reason }));

    public void Dispose()
    {
        try { _stop.Cancel(); } catch { }
        try { _http.Dispose(); } catch { }
    }
}
