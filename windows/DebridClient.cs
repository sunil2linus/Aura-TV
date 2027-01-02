using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace AuraTV;

/// <summary>
/// Full native Real-Debrid and TorBox client for Windows, mirroring Android's Debrid.java + ProviderTraffic.
/// Persists API keys encrypted with Windows DPAPI (SecureStore), caches TorBox/RD libraries, enforces
/// per-provider rate-limit cooldowns, checks TorBox instant cache, and resolves movie &amp; season-pack files.
/// </summary>
internal sealed class DebridClient : IDisposable
{
    private const string RdBase = "https://api.real-debrid.com/rest/1.0";
    private const string TbBase = "https://api.torbox.app/v1/api";
    private const string KeyRd = "debrid.rd_key";
    private const string KeyTb = "debrid.tb_key";
    private const string KeyScrapers = "debrid.scrapers_enabled";
    private const int PlayedMax = 300;
    private const int TbBatchSize = 50;

    private static readonly Regex HashPattern = new("^[0-9a-fA-F]{40}$", RegexOptions.Compiled);
    private static readonly Regex SeasonTagPattern = new(@"(?i)(?:^|[^a-z0-9])s0*(\d+)", RegexOptions.Compiled);
    private static readonly string[] VideoExts = [".mkv", ".mp4", ".m4v", ".avi", ".ts", ".m2ts", ".webm"];

    internal sealed record FileItem(int Id, string Name, long Size);

    internal sealed class ProviderBlockedException : IOException
    {
        public long UntilMs { get; }
        public ProviderBlockedException(string message, long untilMs) : base(message) { UntilMs = untilMs; }
    }

    internal sealed class PartialCacheException : IOException
    {
        public HashSet<string> Hits { get; }
        public PartialCacheException(string message, HashSet<string> hits) : base(message) { Hits = hits; }
    }

    private sealed class ProviderGuard
    {
        private readonly string _name;
        private readonly object _lock = new();
        private long _holdUntilMs;
        private int _failCycles;
        private string? _cachedLibrary;
        private long _cachedLibraryAt;

        public ProviderGuard(string name) => _name = name;

        public long RetryAtMs()
        {
            lock (_lock)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                return _holdUntilMs > now ? _holdUntilMs : 0L;
            }
        }

        public void EnsureNotBlocked()
        {
            long until = RetryAtMs();
            if (until > 0)
                throw new ProviderBlockedException($"{_name} rate-limited; retry later", until);
        }

        public void NoteResponse(int code, string? retryAfter, bool planBlocked)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_lock)
            {
                if (code >= 200 && code < 300 && !planBlocked)
                {
                    _failCycles = 0;
                    return;
                }
                if (code == 401 || planBlocked)
                {
                    _holdUntilMs = Math.Max(_holdUntilMs, now + 15L * 60L * 1000L);
                    return;
                }
                if (code == 429 || code == 503)
                {
                    long until = ParseRetryAfterMs(retryAfter, now);
                    _failCycles++;
                    long backoff = _failCycles <= 1 ? 60_000L : _failCycles == 2 ? 300_000L : 900_000L;
                    long target = until > now ? Math.Max(until, now + 15_000L) : now + backoff;
                    if (target > _holdUntilMs) _holdUntilMs = target;
                }
            }
        }

        public async Task<string> GetLibraryAsync(Func<Task<string>> fetch)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_lock)
            {
                if (_cachedLibrary != null && now - _cachedLibraryAt < 60_000L)
                    return _cachedLibrary;
            }
            string body = await fetch();
            lock (_lock)
            {
                _cachedLibrary = body;
                _cachedLibraryAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            return body;
        }

        public void InvalidateLibrary()
        {
            lock (_lock) { _cachedLibrary = null; _cachedLibraryAt = 0; }
        }
    }

    private readonly SecureStore _secure;
    private readonly Action<string, string>? _log;
    private readonly HttpClient _http;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, ProviderGuard> _guards = new();
    private readonly string _playedPath;
    private Dictionary<string, string> _played = new();

    private string _rdKey = "";
    private string _tbKey = "";
    private bool _scrapersEnabled = true;

    public event Action? CredentialsChanged;

    public DebridClient(SecureStore secure, Action<string, string>? log = null)
    {
        _secure = secure;
        _log = log;
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraTV/1.5 (Windows)");

        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV");
        Directory.CreateDirectory(dataDir);
        _playedPath = Path.Combine(dataDir, "tb_played.json");

        LoadPersisted();
    }

    private void LoadPersisted()
    {
        lock (_lock)
        {
            _rdKey = (_secure.Get(KeyRd) ?? "").Trim();
            _tbKey = (_secure.Get(KeyTb) ?? "").Trim();
            string sc = _secure.Get(KeyScrapers);
            _scrapersEnabled = string.IsNullOrEmpty(sc) || sc != "0";
            try
            {
                if (File.Exists(_playedPath))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_playedPath));
                    if (loaded != null) _played = loaded;
                }
            }
            catch { }
        }
    }

    private ProviderGuard GuardFor(bool tb, string key)
        => _guards.GetOrAdd((tb ? "tb:" : "rd:") + key, _ => new ProviderGuard(tb ? "TorBox" : "Real-Debrid"));

    public string RdKey { get { lock (_lock) return _rdKey; } }
    public string TbKey { get { lock (_lock) return _tbKey; } }
    public bool HasRd => !string.IsNullOrEmpty(RdKey);
    public bool HasTb => !string.IsNullOrEmpty(TbKey);
    public bool HasAny => HasRd || HasTb;
    public bool ScrapersEnabled { get { lock (_lock) return _scrapersEnabled; } }

    public long TbRetryAtMs()
    {
        string tb = TbKey;
        return string.IsNullOrEmpty(tb) ? 0L : GuardFor(true, tb).RetryAtMs();
    }

    /// <summary>null leaves that service alone, "" logs it out. False: a change was not saved, and the account stays.</summary>
    public bool SetKeys(string? rdKey, string? tbKey)
    {
        bool ok = true, changed = false, tbChanged = false;
        lock (_lock)
        {
            if (rdKey?.Trim() is { } rd && rd != _rdKey)
            {
                if (_secure.Set(KeyRd, rd))
                {
                    _guards.TryRemove("rd:" + _rdKey, out _);
                    _rdKey = rd;
                    changed = true;
                }
                else ok = false;
            }
            if (tbKey?.Trim() is { } tb && tb != _tbKey)
            {
                if (_secure.Set(KeyTb, tb))
                {
                    _guards.TryRemove("tb:" + _tbKey, out _);
                    _tbKey = tb;
                    _played.Clear();
                    SavePlayedLocked();
                    changed = tbChanged = true;
                }
                else ok = false;
            }
        }
        if (changed)
        {
            _log?.Invoke("DEBRID", $"keys updated rd={HasRd} tb={HasTb} tbReset={tbChanged}");
            CredentialsChanged?.Invoke();
        }
        return ok;
    }

    public void SetScrapersEnabled(bool on)
    {
        lock (_lock)
        {
            _scrapersEnabled = on;
            _secure.Set(KeyScrapers, on ? "1" : "0");
        }
    }

    public string StatusJson()
    {
        lock (_lock)
        {
            return JsonSerializer.Serialize(new
            {
                rd = !string.IsNullOrEmpty(_rdKey),
                tb = !string.IsNullOrEmpty(_tbKey),
                scrapers = _scrapersEnabled
            });
        }
    }

    /* ---------- key validation ---------- */

    public async Task<string> TestAsync(string? service, string? key)
    {
        string svc = (service ?? "").Trim().ToLowerInvariant();
        string trimmed = (key ?? "").Trim();
        bool ok = false;
        try
        {
            if (svc == "rd" || svc == "realdebrid") ok = await TestRdAsync(trimmed);
            else if (svc == "tb" || svc == "torbox") ok = await TestTbAsync(trimmed);
        }
        catch { ok = false; }
        return JsonSerializer.Serialize(new { ok });
    }

    private async Task<bool> TestRdAsync(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var (code, body) = await RequestAsync(HttpMethod.Get, $"{RdBase}/user", key, null, null, 8000);
        if (code != 200 || string.IsNullOrEmpty(body)) return false;
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
    }

    private async Task<bool> TestTbAsync(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var (code, body) = await RequestAsync(HttpMethod.Get, $"{TbBase}/user/me", key, null, null, 8000);
        if (code != 200 || string.IsNullOrEmpty(body)) return false;
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
    }

    /* ---------- TorBox instant cache check ---------- */

    public async Task<HashSet<string>> CheckTorBoxCachedAsync(IEnumerable<string> hashes, bool background, CancellationToken ct)
    {
        string key = TbKey;
        if (string.IsNullOrEmpty(key)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string h in hashes)
        {
            string norm = (h ?? "").Trim().ToLowerInvariant();
            if (norm.Length == 40 && seen.Add(norm)) unique.Add(norm);
        }
        if (unique.Count == 0) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var guard = GuardFor(true, key);
        guard.EnsureNotBlocked();

        var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < unique.Count; i += TbBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            if (guard.RetryAtMs() > 0)
            {
                if (hits.Count > 0) throw new PartialCacheException("TorBox rate-limited mid-check", hits);
                guard.EnsureNotBlocked();
            }
            var batch = unique.GetRange(i, Math.Min(TbBatchSize, unique.Count - i));
            var sb = new StringBuilder(TbBase).Append("/torrents/checkcached?");
            for (int j = 0; j < batch.Count; j++)
            {
                if (j > 0) sb.Append('&');
                sb.Append("hash=").Append(Uri.EscapeDataString(batch[j]));
            }
            sb.Append("&format=object&list_files=false");
            try
            {
                var (code, body) = await RequestAsync(HttpMethod.Get, sb.ToString(), key, null, null, 4000, ct);
                using var doc = ParseTbJson(code, body);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    throw new IOException("Invalid TorBox availability response");
                foreach (var prop in data.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Null && prop.Value.ValueKind != JsonValueKind.Undefined)
                        hits.Add(prop.Name.ToLowerInvariant());
                }
                if (background && hits.Count > 0) return hits;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // An HTTP timeout in a later batch must not discard verified earlier hits.
                if (hits.Count > 0) throw new PartialCacheException(ex.Message, hits);
                throw;
            }
        }
        return hits;
    }

    /* ---------- on-demand resolution ---------- */

    public async Task<string> ResolveAsync(string debridUri)
    {
        if (string.IsNullOrWhiteSpace(debridUri)) throw new IOException("Empty debrid URI");
        var uri = new Uri(debridUri.Trim());
        if (!uri.Scheme.Equals("debrid", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid debrid URI scheme");

        string service = (uri.Host ?? "").Trim().ToLowerInvariant();
        string hash = uri.AbsolutePath.TrimStart('/').Trim();
        if (!HashPattern.IsMatch(hash))
            throw new IOException("Invalid infoHash in debrid URI");
        string infoHash = hash.ToLowerInvariant();

        var q = HttpUtility.ParseQueryString(uri.Query);
        int season = ParsePositiveInt(q["s"]);
        int episode = ParsePositiveInt(q["e"]);

        if (service == "rd") return await ResolveRdAsync(infoHash, season, episode);
        if (service == "tb") return await ResolveTbAsync(infoHash, season, episode);
        throw new IOException($"Unsupported debrid service: {service}");
    }

    private async Task<string> ResolveRdAsync(string hash, int season, int episode)
    {
        string key = RdKey;
        if (string.IsNullOrEmpty(key)) throw new IOException("Real-Debrid API key not configured");
        var guard = GuardFor(false, key);

        // 1. Reuse already-downloaded RD torrent with same hash
        try
        {
            string libBody = await guard.GetLibraryAsync(async () =>
            {
                var (c, b) = await RequestAsync(HttpMethod.Get, $"{RdBase}/torrents?limit=50", key, null, null, 10000);
                if (c == 204) return "[]";
                if (c != 200 || !b.TrimStart().StartsWith('[')) throw new IOException("Real-Debrid library unavailable");
                return b;
            });
            using var libDoc = JsonDocument.Parse(libBody);
            foreach (var item in libDoc.RootElement.EnumerateArray())
            {
                string h = OptStr(item, "hash");
                if (!h.Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
                if (OptStr(item, "status") != "downloaded") continue;
                if (!item.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array || links.GetArrayLength() == 0) continue;

                string reuseLink = "";
                if (season <= 0 && episode <= 0)
                {
                    reuseLink = links[0].GetString()?.Trim() ?? "";
                }
                else
                {
                    string existId = OptStr(item, "id");
                    if (!string.IsNullOrEmpty(existId))
                    {
                        var (ic, ib) = await RequestAsync(HttpMethod.Get, $"{RdBase}/torrents/info/{Uri.EscapeDataString(existId)}", key, null, null, 10000);
                        using var infoDoc = ParseRdJson(ic, ib);
                        if (infoDoc.RootElement.TryGetProperty("files", out var rawFiles) && rawFiles.ValueKind == JsonValueKind.Array
                            && infoDoc.RootElement.TryGetProperty("links", out var infoLinks) && infoLinks.ValueKind == JsonValueKind.Array)
                        {
                            var selected = new List<FileItem>();
                            foreach (var f in rawFiles.EnumerateArray())
                            {
                                if (OptInt(f, "selected") == 1)
                                {
                                    int fid = OptInt(f, "id", -1);
                                    string fname = OptStr(f, "path");
                                    if (string.IsNullOrEmpty(fname)) fname = OptStr(f, "name");
                                    if (fid >= 0) selected.Add(new FileItem(fid, fname, OptLong(f, "bytes")));
                                }
                            }
                            var hit = PickVideoFile(selected, season, episode, strictEpisode: true);
                            if (hit != null)
                            {
                                int idx = selected.IndexOf(hit);
                                if (idx >= 0 && idx < infoLinks.GetArrayLength())
                                    reuseLink = infoLinks[idx].GetString()?.Trim() ?? "";
                                else if (infoLinks.GetArrayLength() == 1)
                                    reuseLink = infoLinks[0].GetString()?.Trim() ?? "";
                            }
                        }
                    }
                }
                if (!string.IsNullOrEmpty(reuseLink))
                {
                    var (uc, ub) = await RequestAsync(HttpMethod.Post, $"{RdBase}/unrestrict/link", key,
                        "application/x-www-form-urlencoded; charset=UTF-8",
                        Encoding.UTF8.GetBytes("link=" + Uri.EscapeDataString(reuseLink)), 10000);
                    using var uDoc = ParseRdJson(uc, ub);
                    string dl = OptStr(uDoc.RootElement, "download");
                    if (!string.IsNullOrEmpty(dl)) return dl;
                    throw new IOException("Real-Debrid returned an invalid download URL");
                }
            }
        }
        catch (ProviderBlockedException) { throw; }
        catch (Exception ex)
        {
            guard.InvalidateLibrary();
            _log?.Invoke("DEBRID", $"RD library shortcut skipped: {ex.Message}");
        }

        // 2. Add magnet, select exact video file, poll once for instant-cached link, unrestrict
        string magnet = $"magnet:?xt=urn:btih:{hash}";
        var (ac, ab) = await RequestAsync(HttpMethod.Post, $"{RdBase}/torrents/addMagnet", key,
            "application/x-www-form-urlencoded; charset=UTF-8",
            Encoding.UTF8.GetBytes("magnet=" + Uri.EscapeDataString(magnet)), 10000);
        using var addDoc = ParseRdJson(ac, ab);
        string tid = OptStr(addDoc.RootElement, "id");
        if (string.IsNullOrEmpty(tid)) throw new IOException("Real-Debrid did not return a torrent ID");

        bool keep = false;
        try
        {
            List<FileItem> files = new();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(150);
                var (ic, ib) = await RequestAsync(HttpMethod.Get, $"{RdBase}/torrents/info/{Uri.EscapeDataString(tid)}", key, null, null, 10000);
                using var infoDoc = ParseRdJson(ic, ib);
                files = ParseRdFiles(infoDoc.RootElement);
                if (files.Count > 0) break;
                if (OptStr(infoDoc.RootElement, "status") != "magnet_conversion") break;
            }

            var chosen = PickVideoFile(files, season, episode);
            if (chosen == null) throw new IOException("No playable video file found in Real-Debrid torrent");

            var (sc, sb) = await RequestAsync(HttpMethod.Post, $"{RdBase}/torrents/selectFiles/{Uri.EscapeDataString(tid)}", key,
                "application/x-www-form-urlencoded; charset=UTF-8",
                Encoding.UTF8.GetBytes($"files={chosen.Id}"), 10000);
            ParseRdJson(sc, sb).Dispose();

            string? link = null;
            string lastStatus = "";
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) await Task.Delay(200);
                var (pc, pb) = await RequestAsync(HttpMethod.Get, $"{RdBase}/torrents/info/{Uri.EscapeDataString(tid)}", key, null, null, 10000);
                using var pollDoc = ParseRdJson(pc, pb);
                lastStatus = OptStr(pollDoc.RootElement, "status");
                if (lastStatus is "magnet_error" or "error" or "virus" or "dead")
                    throw new IOException($"Real-Debrid torrent failed ({lastStatus})");
                if (pollDoc.RootElement.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array && links.GetArrayLength() > 0)
                {
                    string first = links[0].GetString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(first)) { link = first; break; }
                }
                if (lastStatus is "downloading" or "queued" or "compressing" or "uploading") break;
            }

            if (string.IsNullOrEmpty(link))
            {
                if (lastStatus is "downloading" or "queued" or "compressing" or "uploading" or "magnet_conversion" or "waiting_files_selection")
                    throw new IOException("Not cached on Real-Debrid yet");
                throw new IOException("Real-Debrid returned no playable links" + (string.IsNullOrEmpty(lastStatus) ? "" : $" ({lastStatus})"));
            }

            var (uc, ub) = await RequestAsync(HttpMethod.Post, $"{RdBase}/unrestrict/link", key,
                "application/x-www-form-urlencoded; charset=UTF-8",
                Encoding.UTF8.GetBytes("link=" + Uri.EscapeDataString(link)), 10000);
            using var uDoc = ParseRdJson(uc, ub);
            string dl = OptStr(uDoc.RootElement, "download");
            if (string.IsNullOrEmpty(dl)) throw new IOException("Real-Debrid unrestrict returned no download URL");
            keep = true;
            return dl;
        }
        finally
        {
            if (!keep)
            {
                _ = Task.Run(async () =>
                {
                    try { await RequestAsync(HttpMethod.Delete, $"{RdBase}/torrents/delete/{Uri.EscapeDataString(tid)}", key, null, null, 4000); }
                    catch { }
                });
            }
        }
    }

    private async Task<string> ResolveTbAsync(string hash, int season, int episode)
    {
        string key = TbKey;
        if (string.IsNullOrEmpty(key)) throw new IOException("TorBox API key not configured");
        var guard = GuardFor(true, key);

        // 1. Check recently-played TorBox torrent/file shortcut
        string playedKey = $"{hash}|{season}|{episode}";
        string? playedVal;
        lock (_lock) _played.TryGetValue(playedKey, out playedVal);
        if (!string.IsNullOrEmpty(playedVal))
        {
            string[] parts = playedVal.Split(':');
            if (parts.Length == 3 && long.TryParse(parts[0], out long ptid) && int.TryParse(parts[1], out int pfid))
            {
                try { return await RequestTbLinkAsync(key, ptid, pfid); }
                catch (ProviderBlockedException) { throw; }
                catch
                {
                    lock (_lock) { _played.Remove(playedKey); SavePlayedLocked(); }
                }
            }
        }

        // 2. Reuse existing TorBox torrent with matching hash
        try
        {
            string libBody = await guard.GetLibraryAsync(async () =>
            {
                var (c, b) = await RequestAsync(HttpMethod.Get, $"{TbBase}/torrents/mylist?bypass_cache=false", key, null, null, 10000);
                ParseTbJson(c, b).Dispose();
                return b;
            });
            using var libDoc = JsonDocument.Parse(libBody);
            if (libDoc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (!OptStr(item, "hash").Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
                    long existingId = OptLong(item, "id", -1);
                    var chosen = PickVideoFile(ParseTbFiles(item), season, episode);
                    if (existingId >= 0 && chosen != null)
                    {
                        string dl = await RequestTbLinkAsync(key, existingId, chosen.Id);
                        RememberPlayed(playedKey, existingId, chosen.Id);
                        return dl;
                    }
                }
            }
        }
        catch (ProviderBlockedException) { throw; }
        catch (Exception ex)
        {
            guard.InvalidateLibrary();
            _log?.Invoke("DEBRID", $"TorBox library shortcut skipped: {ex.Message}");
        }

        // 3. Add cached-only torrent to TorBox
        string boundary = "----AuraDebrid" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var mp = new StringBuilder();
        void AddField(string name, string val)
            => mp.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{val}\r\n");
        AddField("magnet", $"magnet:?xt=urn:btih:{hash}");
        AddField("allow_zip", "false");
        AddField("add_only_if_cached", "true");
        AddField("details", "true");
        mp.Append($"--{boundary}--\r\n");

        var (cc, cb) = await RequestAsync(HttpMethod.Post, $"{TbBase}/torrents/createtorrent", key,
            $"multipart/form-data; boundary={boundary}", Encoding.UTF8.GetBytes(mp.ToString()), 10000);
        using var createDoc = ParseTbJson(cc, cb);
        long torrentId = -1;
        JsonElement detailsEl = default;
        bool hasDetails = false;
        if (createDoc.RootElement.TryGetProperty("data", out var cdata) && cdata.ValueKind == JsonValueKind.Object)
        {
            torrentId = OptLong(cdata, "torrent_id", -1);
            if (torrentId < 0) torrentId = OptLong(cdata, "id", -1);
            if (cdata.TryGetProperty("details", out var det) && det.ValueKind == JsonValueKind.Object)
            {
                detailsEl = det;
                hasDetails = true;
            }
        }
        if (torrentId < 0) throw new IOException("TorBox did not return a torrent ID");

        bool keep = false;
        try
        {
            List<FileItem> files = hasDetails && OptLong(detailsEl, "id", -1) == torrentId ? ParseTbFiles(detailsEl) : new();
            string dlState = hasDetails ? OptStr(detailsEl, "download_state") : "";
            if (files.Count == 0)
            {
                var (lc, lb) = await RequestAsync(HttpMethod.Get, $"{TbBase}/torrents/mylist?id={torrentId}&bypass_cache=true", key, null, null, 10000);
                using var listDoc = ParseTbJson(lc, lb);
                if (listDoc.RootElement.TryGetProperty("data", out var ldata))
                {
                    var obj = ldata.ValueKind == JsonValueKind.Array && ldata.GetArrayLength() > 0 ? ldata[0] : ldata;
                    if (obj.ValueKind == JsonValueKind.Object)
                    {
                        files = ParseTbFiles(obj);
                        dlState = OptStr(obj, "download_state");
                    }
                }
            }
            var chosen = PickVideoFile(files, season, episode);
            if (chosen == null)
            {
                if (dlState.Equals("downloading", StringComparison.OrdinalIgnoreCase) || dlState.Equals("metaDL", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Not cached on TorBox yet");
                throw new IOException("No playable video file found in TorBox torrent");
            }
            string dl = await RequestTbLinkAsync(key, torrentId, chosen.Id);
            keep = true;
            RememberPlayed(playedKey, torrentId, chosen.Id);
            return dl;
        }
        finally
        {
            if (!keep)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { torrent_id = torrentId, operation = "delete" }));
                        await RequestAsync(HttpMethod.Post, $"{TbBase}/torrents/controltorrent", key, "application/json; charset=UTF-8", payload, 4000);
                    }
                    catch { }
                });
            }
        }
    }

    private async Task<string> RequestTbLinkAsync(string key, long torrentId, int fileId)
    {
        string url = $"{TbBase}/torrents/requestdl?token={Uri.EscapeDataString(key)}&torrent_id={torrentId}&file_id={fileId}&zip_link=false";
        var (code, body) = await RequestAsync(HttpMethod.Get, url, key, null, null, 10000);
        using var doc = ParseTbJson(code, body);
        string link = OptStr(doc.RootElement, "data");
        if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            throw new IOException("TorBox returned an invalid download URL");
        return link;
    }

    private void RememberPlayed(string key, long torrentId, int fileId)
    {
        lock (_lock)
        {
            if (_played.Count >= PlayedMax && !_played.ContainsKey(key))
            {
                string? oldestKey = null;
                long oldestTs = long.MaxValue;
                foreach (var kv in _played)
                {
                    var p = kv.Value.Split(':');
                    long ts = p.Length == 3 && long.TryParse(p[2], out long v) ? v : 0;
                    if (ts < oldestTs) { oldestTs = ts; oldestKey = kv.Key; }
                }
                if (oldestKey != null) _played.Remove(oldestKey);
            }
            _played[key] = $"{torrentId}:{fileId}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            SavePlayedLocked();
        }
    }

    private void SavePlayedLocked()
    {
        try { File.WriteAllText(_playedPath, JsonSerializer.Serialize(_played)); } catch { }
    }

    /* ---------- file selection (1:1 parity with Debrid.java) ---------- */

    internal static FileItem? PickVideoFile(List<FileItem>? files, int season, int episode, bool strictEpisode = false)
    {
        if (files == null || files.Count == 0) return null;
        var candidates = new List<FileItem>();
        foreach (var item in files)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Name)) continue;
            string lower = item.Name.Trim().ToLowerInvariant();
            if (lower.Contains("sample")) continue;
            if (IsVideoFilename(lower)) candidates.Add(item);
        }
        if (candidates.Count == 0) return null;

        if (season > 0 && episode > 0)
        {
            var sxe = new Regex($@"(?i)(?:^|[^a-z0-9])s0*{season}[ ._-]*e0*{episode}(?:[^0-9]|$)");
            var xPat = new Regex($@"(?i)(?:^|[^0-9])0*{season}x0*{episode}(?:[^0-9]|$)");
            var ePat = new Regex($@"(?i)(?:^|[^a-z0-9])e(?:p)?0*{episode}(?:[^0-9]|$)");

            FileItem? bestStrict = null;
            FileItem? bestEpOnly = null;
            foreach (var item in candidates)
            {
                if (sxe.IsMatch(item.Name) || xPat.IsMatch(item.Name))
                {
                    if (bestStrict == null || item.Size > bestStrict.Size) bestStrict = item;
                }
                else if (ePat.IsMatch(item.Name) && !HasDifferentSeason(item.Name, season))
                {
                    if (bestEpOnly == null || item.Size > bestEpOnly.Size) bestEpOnly = item;
                }
            }
            if (bestStrict != null) return bestStrict;
            if (bestEpOnly != null) return bestEpOnly;
            if (strictEpisode || candidates.Count > 1) return null;
        }

        FileItem? largest = null;
        foreach (var item in candidates)
        {
            if (largest == null || item.Size > largest.Size) largest = item;
        }
        return largest;
    }

    private static bool IsVideoFilename(string lowerName)
    {
        foreach (string ext in VideoExts)
            if (lowerName.EndsWith(ext, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool HasDifferentSeason(string name, int targetSeason)
    {
        foreach (Match m in SeasonTagPattern.Matches(name))
            if (int.TryParse(m.Groups[1].Value, out int found) && found != targetSeason) return true;
        return false;
    }

    private static List<FileItem> ParseRdFiles(JsonElement root)
    {
        var outList = new List<FileItem>();
        if (!root.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array) return outList;
        foreach (var f in arr.EnumerateArray())
        {
            int id = OptInt(f, "id", -1);
            if (id < 0) continue;
            string name = OptStr(f, "path");
            if (string.IsNullOrEmpty(name)) name = OptStr(f, "name");
            long size = OptLong(f, "bytes", OptLong(f, "size"));
            outList.Add(new FileItem(id, name, size));
        }
        return outList;
    }

    private static List<FileItem> ParseTbFiles(JsonElement root)
    {
        var outList = new List<FileItem>();
        if (!root.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array) return outList;
        foreach (var f in arr.EnumerateArray())
        {
            int id = OptInt(f, "id", -1);
            if (id < 0) continue;
            string name = OptStr(f, "name");
            if (string.IsNullOrEmpty(name)) name = OptStr(f, "short_name");
            long size = OptLong(f, "size");
            outList.Add(new FileItem(id, name, size));
        }
        return outList;
    }

    /* ---------- HTTP & JSON helpers ---------- */

    private async Task<(int code, string body)> RequestAsync(
        HttpMethod method, string url, string bearer, string? contentType, byte[]? payload, int timeoutMs, CancellationToken ct = default)
    {
        bool tb = url.StartsWith(TbBase + "/", StringComparison.OrdinalIgnoreCase);
        var guard = GuardFor(tb, bearer);
        guard.EnsureNotBlocked();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(bearer))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (payload != null)
        {
            var content = new ByteArrayContent(payload);
            if (!string.IsNullOrEmpty(contentType))
                content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            req.Content = content;
        }

        using var res = await _http.SendAsync(req, cts.Token);
        int code = (int)res.StatusCode;
        string body = await res.Content.ReadAsStringAsync(cts.Token);
        string? ra = res.Headers.TryGetValues("Retry-After", out var vals) ? vals.FirstOrDefault() : null;
        bool planBlocked = tb && code == 403 && body.Contains("api feature not available on your plan", StringComparison.OrdinalIgnoreCase);
        guard.NoteResponse(code, ra, planBlocked);
        if (code >= 200 && code < 300 && method != HttpMethod.Get && url.Contains("/torrents/", StringComparison.OrdinalIgnoreCase))
            guard.InvalidateLibrary();
        return (code, body);
    }

    private static JsonDocument ParseRdJson(int code, string body)
    {
        if (code < 200 || code >= 300)
        {
            string err = "";
            try { using var d = JsonDocument.Parse(body); err = OptStr(d.RootElement, "error"); } catch { }
            throw new IOException(string.IsNullOrEmpty(err) ? $"Real-Debrid HTTP {code}" : $"Real-Debrid error ({code}): {err}");
        }
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
    }

    private static JsonDocument ParseTbJson(int code, string body)
    {
        JsonDocument? doc = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException) { if (code >= 200 && code < 300) throw new IOException("Invalid JSON from TorBox"); }
        }
        if (code < 200 || code >= 300)
        {
            string detail = doc != null ? ExtractTbError(doc.RootElement) : "";
            doc?.Dispose();
            throw new IOException(string.IsNullOrEmpty(detail) ? $"TorBox HTTP {code}" : $"TorBox error ({code}): {detail}");
        }
        if (doc == null) throw new IOException("Empty response from TorBox");
        if (doc.RootElement.TryGetProperty("success", out var succ) && succ.ValueKind == JsonValueKind.False)
        {
            string detail = ExtractTbError(doc.RootElement);
            doc.Dispose();
            throw new IOException(string.IsNullOrEmpty(detail) ? "TorBox request failed" : detail);
        }
        return doc;
    }

    private static string ExtractTbError(JsonElement root)
    {
        string d = OptStr(root, "detail");
        return !string.IsNullOrEmpty(d) ? d : OptStr(root, "error");
    }

    private static string OptStr(JsonElement el, string key)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
    }

    private static int OptInt(JsonElement el, string key, int def = 0)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int p)) return p;
        return def;
    }

    private static long OptLong(JsonElement el, string key, long def = 0)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long p)) return p;
        return def;
    }

    private static int ParsePositiveInt(string? raw)
        => int.TryParse(raw?.Trim(), out int v) && v > 0 ? v : 0;

    internal static long ParseRetryAfterMs(string? retryAfter, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(retryAfter)) return 0L;
        string ra = retryAfter.Trim();
        if (long.TryParse(ra, out long secs)) return nowMs + secs * 1000L;
        if (DateTimeOffset.TryParse(ra, out var dto)) return dto.ToUnixTimeMilliseconds();
        return 0L;
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
