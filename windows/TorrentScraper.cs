using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>
/// Parallel on-device public torrent scraper for Windows, mirroring Android's Scraper.java 1:1.
/// Queries Knaben, TPB, EZTV, and dynamic Torrentio-style Stremio indexes (Torrentio, Comet, TorrentsDB, Torz,
/// custom MediaFusion), applies strict movie/series title &amp; year boundary checks, deduplicates by infoHash,
/// buckets across 6 size tiers, verifies TorBox instant cache, and emits Stremio-compatible stream JSON.
/// </summary>
internal sealed class TorrentScraper : IDisposable
{
    private const int DeadlineMs = 2600;
    private const int FastExitMinMs = 600;
    private const long CacheTtlMs = 10L * 60L * 1000L;
    // Keep Home probes cheap. Give a user-initiated lookup one full HTTP timeout
    // when no index has supplied candidates by the normal deadline.
    private const int ForegroundDeadlineMs = 4500;
    private const int CacheMax = 64;
    private const int MaxHitsBg = 15;
    private const long Gb = 1024L * 1024L * 1024L;
    private static readonly long[] TierMin = [60L * Gb, 30L * Gb, 15L * Gb, 7L * Gb, 3L * Gb, 0L];
    private const int TierCheck = 15;
    private const int TierKeepTb = 5;
    private const int TierKeepRd = 3;
    private const long MinMovieBytes = 50L * 1024L * 1024L;
    private const string ZeroHash = "0000000000000000000000000000000000000000";
    private const string MfSecret = "{mf}";

    private static readonly Regex ImdbPattern = new("^tt\\d+$", RegexOptions.Compiled);
    private static readonly Regex Hex40Pattern = new("^[0-9a-f]{40}$", RegexOptions.Compiled);
    private static readonly Regex Res2160 = new(@"(?i)(?<![A-Za-z0-9])(?:2160p|4k|uhd)(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex Res1080 = new(@"(?i)(?<![A-Za-z0-9])1080p(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex Res720 = new(@"(?i)(?<![A-Za-z0-9])720p(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex CamPattern = new(
        @"(?i)(?:^|[^a-z])((?:hd|hq|new|clean|pro)?[-_.]?cam(?:[-_.]?(?:rip|hd|v\d))?|(?:hd|hq)?[-_.]?(?:ts|tc)(?:[-_.]?rip)?|hdts\w*|hdtc\w*|hqts\w*|hqtc\w*|telesync|tele(?:sync|cine|scr(?:een)?)|pre[-_.]?(?:dvd|hd)(?:rip)?|pdvd|hq[-_.]?(?:hdrip|dvdscr|s[-_.]?print|print|line)|s[-_.]?print|hall[-_.]?print|theat(?:er|re)[-_. ]?print|(?:dvd|hd|web|bd)?scr(?:eener)?|workprint|1x[-_.]?bet|melbet|linebet|mic[-_.]?dub(?:bed)?)(?:$|[^a-z])",
        RegexOptions.Compiled);
    private static readonly Regex TsExtPattern = new(@"(?i)\.(m2)?ts(?=\s|$)", RegexOptions.Compiled);
    private static readonly Regex SePattern = new(
        @"(?i)(?<![A-Za-z0-9])(?:S(\d{1,2})E(\d{1,3})(?:-?E(\d{1,3}))?|(\d{1,2})x(\d{1,3}))(?![A-Za-z0-9])",
        RegexOptions.Compiled);
    private static readonly Regex SeasonOnlyPattern = new(
        @"(?i)(?<![A-Za-z0-9])(?:S(\d{1,2})(?!E?\d)|Season[ ._-]*(\d{1,2}))(?![A-Za-z0-9])",
        RegexOptions.Compiled);
    private static readonly Regex YearPattern = new(@"(?:^|[^0-9])(19\d{2}|20\d{2})(?=$|[^0-9])", RegexOptions.Compiled);
    private static readonly Regex ReleaseCutPattern = new(
        @"(?i)(?:^|[\s._(\[\-]+)(?:19\d{2}|20\d{2}|2160p|1080p|720p|480p|576p|4k|uhd|web[-_. ]?(?:dl|rip)|blu[-_. ]?ray|bdrip|brrip|hdrip|dvdrip|hdts|hdcam|camrip|telesync|remux|x264|x265|h\.?264|h\.?265|hevc|av1)(?:$|[\s._)\]\-])",
        RegexOptions.Compiled);
    private static readonly Regex LeadingBracketTag = new(@"^\s*(?:\[[^\]]+\]|\([^)]+\))\s*", RegexOptions.Compiled);
    private static readonly Regex IdxSeeds = new(@"(?:\uD83D\uDC64|\uD83D\uDC65)\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex IdxSize = new(@"(?:\uD83D\uDCBE|\uD83D\uDCE6)\s*([0-9]+(?:[.,][0-9]+)?)\s*([KMGT])i?B", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IdxSource = new(@"(?:\u2699\uFE0F?|\uD83D\uDD17)\s*([^\n]+)", RegexOptions.Compiled);
    private static readonly Regex IdxRes = new(@"(?i)(?<![A-Za-z0-9])(2160p|4k|uhd|1080p|720p)(?![A-Za-z0-9])", RegexOptions.Compiled);

    private static readonly HashSet<string> ShortTitleExtras = new(StringComparer.OrdinalIgnoreCase)
    {
        "hindi", "telugu", "tamil", "malayalam", "kannada", "indian", "indonesian", "korean", "japanese",
        "spanish", "french", "german", "italian", "dual", "multi", "audio", "dubbed", "dub", "org",
        "original", "uncut", "unrated", "extended", "directors", "director", "cut", "repack", "proper",
        "remastered", "hd", "hq", "full", "movie", "esub", "esubs", "msubs", "hc", "v2"
    };

    private sealed record IndexEntry(string Name, string Url, bool Bg);
    private sealed record Hit(string Hash, string Title, long SizeBytes, int Seeders, string Source);
    private sealed record CacheEntry(ScrapeResult Result, long AtMs, long TtlMs);

    internal sealed record ScrapeResult(List<Dictionary<string, object>> Streams, bool Incomplete, long RetryAt, string HoldHost)
    {
        public string StreamsJson() => JsonSerializer.Serialize(Streams);
        public string StatusJson() => JsonSerializer.Serialize(new
        {
            streams = Streams,
            incomplete = Incomplete,
            retryAt = RetryAt,
            holdHost = HoldHost ?? ""
        });
    }

    private sealed class ScrapeProgress
    {
        private readonly object _lock = new();
        private bool _incomplete;
        private bool _hostErr;
        private bool _hard;
        private int _succeeded;
        private long _retryAt;
        private string _holdHost = "";
        public long DeadlineAtMs { get; set; } = long.MaxValue;

        public void Ok() { lock (_lock) _succeeded++; }
        public void Fail(long until, string host = "")
        {
            lock (_lock)
            {
                _incomplete = true;
                if (until <= 0) _hostErr = true;
                if (until > 0 && (_retryAt == 0 || until < _retryAt))
                {
                    _retryAt = until;
                    if (!string.IsNullOrEmpty(host)) _holdHost = host;
                }
            }
        }
        public void HardFail() { lock (_lock) { _incomplete = true; _hard = true; } }

        public ScrapeResult ToResult(List<Dictionary<string, object>> streams)
        {
            lock (_lock)
            {
                bool effIncomplete = _hard || (_incomplete && (_succeeded == 0 || streams.Count == 0));
                bool onlyHolds = effIncomplete && !_hard && !_hostErr && _retryAt > 0;
                return new ScrapeResult(streams, effIncomplete, onlyHolds ? _retryAt : 0L, onlyHolds ? _holdHost : "");
            }
        }
    }

    private static readonly List<IndexEntry> DefaultIndexes =
    [
        new("Torrentio", "https://torrentio.strem.fun", true),
        new("TorrentsDB", "https://torrentsdb.com", false)
    ];

    private readonly DebridClient _debrid;
    private readonly Action<string, string>? _log;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(4, 4);

    private readonly object _cacheLock = new();
    private readonly LinkedList<string> _cacheOrder = new();
    private readonly Dictionary<string, CacheEntry> _cache = new();
    private long _credGeneration;

    private readonly object _holdLock = new();
    private readonly Dictionary<string, long> _hostHolds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _hostFailCycles = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _holdsPath;
    private readonly string _indexesPath;
    private readonly string _mfSecretsPath;

    private List<IndexEntry> _indexes = new(DefaultIndexes);
    private readonly Dictionary<string, string> _mfSecrets = new(StringComparer.OrdinalIgnoreCase);
    private long _mfFailedAtMs;

    public TorrentScraper(DebridClient debrid, Action<string, string>? log = null)
    {
        _debrid = debrid;
        _log = log;
        _debrid.CredentialsChanged += OnCredentialsChanged;

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV");
        Directory.CreateDirectory(dataDir);
        _holdsPath = Path.Combine(dataDir, "scraper_holds.json");
        _indexesPath = Path.Combine(dataDir, "scraper_indexes.json");
        _mfSecretsPath = Path.Combine(dataDir, "scraper_mf.json");

        LoadState();
    }

    private void LoadState()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            if (File.Exists(_holdsPath))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(_holdsPath));
                if (d != null)
                {
                    lock (_holdLock)
                        foreach (var kv in d) if (kv.Value > now) _hostHolds[kv.Key] = kv.Value;
                }
            }
        }
        catch { }
        try
        {
            if (File.Exists(_indexesPath))
            {
                var parsed = ParseIndexes(File.ReadAllText(_indexesPath));
                if (parsed != null) _indexes = parsed;
            }
        }
        catch { }
        try
        {
            if (File.Exists(_mfSecretsPath))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_mfSecretsPath));
                if (d != null)
                    foreach (var kv in d) _mfSecrets[kv.Key] = kv.Value;
            }
        }
        catch { }
    }

    private void OnCredentialsChanged()
    {
        lock (_cacheLock)
        {
            _credGeneration++;
            _cache.Clear();
            _cacheOrder.Clear();
        }
    }

    public void SetIndexes(string? json)
    {
        var parsed = ParseIndexes(json ?? "");
        if (parsed == null) return;
        lock (_cacheLock)
        {
            _indexes = parsed;
            _cache.Clear();
            _cacheOrder.Clear();
        }
        try { File.WriteAllText(_indexesPath, json ?? "[]"); } catch { }
    }

    private static List<IndexEntry>? ParseIndexes(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var list = new List<IndexEntry>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (list.Count >= 6 || el.ValueKind != JsonValueKind.Object) continue;
                string name = el.TryGetProperty("name", out var np) ? (np.GetString() ?? "").Trim() : "";
                string url = el.TryGetProperty("url", out var up) ? (up.GetString() ?? "").Trim() : "";
                url = Regex.Replace(url, @"/manifest\.json$", "", RegexOptions.IgnoreCase).TrimEnd('/');
                if (string.IsNullOrEmpty(name) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                bool bg = !el.TryGetProperty("bg", out var bp) || bp.ValueKind != JsonValueKind.False;
                list.Add(new IndexEntry(name, url, bg));
            }
            return list;
        }
        catch { return null; }
    }

    public async Task<ScrapeResult> ScrapeAsync(string type, string imdb, string title, int year, int season, int episode, bool background)
    {
        var progress = new ScrapeProgress();
        try
        {
            if (!_debrid.ScrapersEnabled || !_debrid.HasAny)
                return progress.ToResult(new List<Dictionary<string, object>>());

            string cleanImdb = (imdb ?? "").Trim();
            string cleanTitle = Regex.Replace((title ?? "").Trim(), @"\s+", " ");
            bool isSeries = "series".Equals(type, StringComparison.OrdinalIgnoreCase)
                         || "tv".Equals(type, StringComparison.OrdinalIgnoreCase)
                         || (season > 0 && episode > 0);
            bool validImdb = ImdbPattern.IsMatch(cleanImdb);
            bool hasTb = _debrid.HasTb;
            bool hasRd = _debrid.HasRd;

            long gen;
            lock (_cacheLock) gen = _credGeneration;
            string cacheKey = $"{gen}|{(isSeries ? "s" : "m")}|{cleanImdb}|{cleanTitle.ToLowerInvariant()}|{year}|{season}|{episode}|{(hasTb ? 1 : 0)}{(hasRd ? 1 : 0)}";
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(cacheKey, out var ce) && nowMs - ce.AtMs < ce.TtlMs)
                    return ce.Result;
            }

            if (background && !hasRd)
            {
                long tbRetry = _debrid.TbRetryAtMs();
                if (tbRetry > 0) return new ScrapeResult(new List<Dictionary<string, object>>(), true, tbRetry, "api.torbox.app");
            }

            string primaryQuery = "";
            string seasonPackQuery = "";
            if (isSeries)
            {
                if (!string.IsNullOrEmpty(cleanTitle))
                {
                    if (season > 0 && episode > 0)
                    {
                        primaryQuery = $"{cleanTitle} S{Pad2(season)}E{Pad2(episode)}";
                        seasonPackQuery = $"{cleanTitle} S{Pad2(season)}";
                    }
                    else if (season > 0) primaryQuery = $"{cleanTitle} S{Pad2(season)}";
                    else primaryQuery = cleanTitle;
                }
            }
            else if (!string.IsNullOrEmpty(cleanTitle))
            {
                primaryQuery = year > 0 ? $"{cleanTitle} {year}" : cleanTitle;
            }

            List<IndexEntry> curIndexes;
            lock (_cacheLock) curIndexes = new List<IndexEntry>(_indexes);

            var factories = new List<Func<CancellationToken, Task<List<Hit>>>>();
            if (!string.IsNullOrEmpty(primaryQuery))
            {
                factories.Add(ct => ScrapeKnabenAsync(primaryQuery, seasonPackQuery, cleanTitle, year, isSeries, season, episode, progress, ct));
                if (!background)
                    factories.Add(ct => ScrapeTpbAsync(primaryQuery, seasonPackQuery, cleanTitle, year, isSeries, season, episode, progress, ct));
            }
            if (isSeries && validImdb)
                factories.Add(ct => ScrapeEztvAsync(cleanImdb, season, episode, progress, ct));
            if (validImdb && (!isSeries || (season > 0 && episode > 0)))
            {
                foreach (var idx in curIndexes)
                {
                    if (background && !idx.Bg) continue;
                    var captured = idx;
                    factories.Add(ct => ScrapeIndexAsync(captured.Name, captured.Url, cleanImdb, isSeries, season, episode, progress, ct));
                }
            }

            if (factories.Count == 0)
                return progress.ToResult(new List<Dictionary<string, object>>());

            var deduped = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
            var tbChecked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tbCachedSoFar = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool earlyHit = false;
            bool tbFailed = false;
            bool acquired = await _gate.WaitAsync(DeadlineMs);
            if (!acquired)
            {
                progress.HardFail();
                return progress.ToResult(new List<Dictionary<string, object>>());
            }

            long startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var cts = new CancellationTokenSource();
            try
            {
                progress.DeadlineAtMs = startedAt + DeadlineMs;
                var pending = factories.Select(f => f(cts.Token)).ToList();
                int totalTasks = pending.Count;
                int completed = 0;

                while (pending.Count > 0)
                {
                    long elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startedAt;
                    long remaining = DeadlineMs - elapsed;
                    if (!background && remaining <= 0 && deduped.Count == 0)
                        remaining = ForegroundDeadlineMs - elapsed;
                    if (remaining <= 0) break;

                    bool enough = !background && hasRd && !hasTb && EnoughForEarlyExit(deduped);
                    if (elapsed >= FastExitMinMs && enough) break;

                    long waitMs = enough ? Math.Min(remaining, Math.Max(50L, FastExitMinMs - elapsed)) : remaining;
                    var delayTask = Task.Delay((int)Math.Clamp(waitMs, 1, DeadlineMs));
                    var finished = await Task.WhenAny(pending.Append<Task>(delayTask));
                    if (finished == delayTask)
                    {
                        if (enough) break;
                        continue;
                    }

                    var hitTask = (Task<List<Hit>>)finished;
                    pending.Remove(hitTask);
                    completed++;
                    try
                    {
                        var part = await hitTask;
                        if (part != null) MergeHits(deduped, part, isSeries);
                    }
                    catch { progress.Fail(0); }

                    if (background && !tbFailed)
                    {
                        try
                        {
                            if (await HasQualifyingHitAsync(deduped, isSeries, hasTb, hasRd, tbChecked, tbCachedSoFar, cts.Token))
                            {
                                earlyHit = true;
                                break;
                            }
                        }
                        catch (DebridClient.PartialCacheException pce)
                        {
                            foreach (string h in pce.Hits) tbCachedSoFar.Add(h);
                            tbFailed = true;
                            progress.HardFail();
                            if (!hasRd) break;
                        }
                        catch
                        {
                            tbFailed = true;
                            progress.HardFail();
                            if (!hasRd) break;
                        }
                    }
                }

                if (completed < totalTasks && !earlyHit)
                {
                    if (background) progress.Fail(0);
                    else progress.HardFail();
                    _log?.Invoke("SCRAPE", $"partial imdb={cleanImdb} completed={completed}/{totalTasks} uhd={CountUhd(deduped.Values)} ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startedAt}");
                }
            }
            finally
            {
                try { cts.Cancel(); } catch { }
                _gate.Release();
            }

            if (deduped.Count == 0 && !earlyHit)
                return progress.ToResult(new List<Dictionary<string, object>>());

            bool preferKnownTb = background && earlyHit && hasTb && tbCachedSoFar.Count > 0;
            var sorted = deduped.Values.ToList();
            sorted.Sort((a, b) =>
            {
                int camCmp = IsCam(a.Title).CompareTo(IsCam(b.Title));
                if (camCmp != 0) return camCmp;
                if (preferKnownTb)
                {
                    int tbCmp = tbCachedSoFar.Contains(b.Hash).CompareTo(tbCachedSoFar.Contains(a.Hash));
                    if (tbCmp != 0) return tbCmp;
                }
                int resCmp = ResolutionRank(b.Title).CompareTo(ResolutionRank(a.Title));
                if (resCmp != 0) return resCmp;
                int seedCmp = b.Seeders.CompareTo(a.Seeders);
                if (seedCmp != 0) return seedCmp;
                return b.SizeBytes.CompareTo(a.SizeBytes);
            });

            var tiers = Enumerable.Range(0, TierMin.Length).Select(_ => new List<Hit>()).ToList();
            foreach (var h in sorted)
            {
                var t = tiers[TierOf(h.SizeBytes)];
                if (t.Count < TierCheck) t.Add(h);
            }
            sorted = tiers.SelectMany(t => t).ToList();

            var tbCached = new HashSet<string>(tbCachedSoFar, StringComparer.OrdinalIgnoreCase);
            if (hasTb && !tbFailed && !(background && earlyHit))
            {
                var hashes = sorted.Where(h => !tbChecked.Contains(h.Hash)).Select(h => h.Hash).ToList();
                if (hashes.Count > 0)
                {
                    try
                    {
                        var res = await _debrid.CheckTorBoxCachedAsync(hashes, background, CancellationToken.None);
                        foreach (string h in res) tbCached.Add(h);
                    }
                    catch (DebridClient.PartialCacheException pce)
                    {
                        foreach (string h in pce.Hits) tbCached.Add(h);
                        tbFailed = true;
                        if (!earlyHit) progress.HardFail();
                    }
                    catch
                    {
                        tbFailed = true;
                        if (!earlyHit) progress.HardFail();
                    }
                }
            }

            var streams = new List<Dictionary<string, object>>();
            if (hasTb && tbCached.Count > 0)
            {
                int[] kept = new int[TierMin.Length];
                foreach (var h in sorted)
                {
                    int t = TierOf(h.SizeBytes);
                    if (kept[t] >= TierKeepTb || !tbCached.Contains(h.Hash)) continue;
                    streams.Add(BuildStream(h, "[TB \u26A1] ", "tb", season, episode));
                    kept[t]++;
                }
            }
            if (hasRd)
            {
                int[] kept = new int[TierMin.Length];
                foreach (var h in sorted)
                {
                    int t = TierOf(h.SizeBytes);
                    if (kept[t] >= TierKeepRd) continue;
                    streams.Add(BuildStream(h, "[RD] ", "rd", season, episode));
                    kept[t]++;
                }
            }

            long durMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startedAt;
            if (earlyHit)
            {
                _log?.Invoke("SCRAPE", $"done imdb={cleanImdb} bg=true early=true hits={deduped.Count} out={streams.Count} ms={durMs}");
                return new ScrapeResult(streams, false, 0L, "");
            }
            if (background && tbFailed && !hasRd)
            {
                long retry = _debrid.TbRetryAtMs();
                if (retry > 0) return new ScrapeResult(streams, true, retry, "api.torbox.app");
            }
            var finalRes = progress.ToResult(streams);
            _log?.Invoke("SCRAPE", $"done imdb={cleanImdb} bg={background} hits={deduped.Count} out={streams.Count} incomplete={finalRes.Incomplete} ms={durMs}");
            // JS coalesces lookups and briefly caches a genuine miss. A second negative
            // cache here would defeat a manual Versions retry after provider recovery.
            if (!background && streams.Count > 0)
                PutCache(cacheKey, finalRes, finalRes.Incomplete ? 60_000L : CacheTtlMs);
            return finalRes;
        }
        catch
        {
            progress.HardFail();
            return progress.ToResult(new List<Dictionary<string, object>>());
        }
    }

    private void PutCache(string key, ScrapeResult res, long ttlMs)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_cacheLock)
        {
            if (_cache.ContainsKey(key)) _cacheOrder.Remove(key);
            _cache[key] = new CacheEntry(res, now, ttlMs);
            _cacheOrder.AddLast(key);
            while (_cache.Count > CacheMax && _cacheOrder.First != null)
            {
                string old = _cacheOrder.First.Value;
                _cacheOrder.RemoveFirst();
                _cache.Remove(old);
            }
        }
    }

    private async Task<bool> HasQualifyingHitAsync(
        Dictionary<string, Hit> deduped, bool isSeries, bool hasTb, bool hasRd,
        HashSet<string> tbChecked, HashSet<string> tbCachedSoFar, CancellationToken ct)
    {
        var fresh = new List<string>();
        bool any = false;
        foreach (var h in deduped.Values)
        {
            if (!Qualifies(h, isSeries)) continue;
            any = true;
            if (tbCachedSoFar.Contains(h.Hash)) return true;
            if (!tbChecked.Contains(h.Hash) && fresh.Count < MaxHitsBg) fresh.Add(h.Hash);
        }
        if (!any) return false;
        if (hasRd) return true;
        if (!hasTb || fresh.Count == 0) return false;
        var res = await _debrid.CheckTorBoxCachedAsync(fresh, true, ct);
        foreach (string h in fresh) tbChecked.Add(h);
        foreach (string h in res) tbCachedSoFar.Add(h);
        return res.Count > 0;
    }

    /* ---------- Scrapers ---------- */

    private async Task<List<Hit>> ScrapeKnabenAsync(
        string query, string seasonPackQuery, string cleanTitle, int year, bool isSeries, int season, int episode,
        ScrapeProgress progress, CancellationToken ct)
    {
        var hits = new List<Hit>();
        await QueryKnabenOnceAsync(query, cleanTitle, year, isSeries, season, episode, hits, progress, ct);
        if (!string.IsNullOrEmpty(seasonPackQuery) && !ct.IsCancellationRequested && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < progress.DeadlineAtMs - 2000L)
            await QueryKnabenOnceAsync(seasonPackQuery, cleanTitle, year, true, season, episode, hits, progress, ct);
        return hits;
    }

    private async Task QueryKnabenOnceAsync(
        string query, string cleanTitle, int year, bool isSeries, int season, int episode,
        List<Hit> outHits, ScrapeProgress progress, CancellationToken ct)
    {
        try
        {
            string reqJson = JsonSerializer.Serialize(new
            {
                search_type = "100%",
                search_field = "title",
                query,
                order_by = "seeders",
                order_direction = "desc",
                from = 0,
                size = 40,
                hide_unsafe = true,
                hide_xxx = true
            });
            string? body = await HttpPostJsonAsync("https://api.knaben.org/v1", reqJson, progress, ct);
            if (string.IsNullOrEmpty(body)) return;
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("hits", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var obj in arr.EnumerateArray())
            {
                string hash = OptStr(obj, "hash");
                string name = OptStr(obj, "title");
                if (isSeries ? !IsAcceptableSeriesHit(name, season, episode) : !IsAcceptableMovieHit(name, cleanTitle, year))
                    continue;
                long size = OptLong(obj, "bytes");
                int seeders = OptInt(obj, "seeders");
                string tracker = OptStr(obj, "tracker");
                outHits.Add(new Hit(hash, name, size, seeders, string.IsNullOrEmpty(tracker) ? "Knaben" : tracker));
            }
        }
        catch (OperationCanceledException) { if (!ct.IsCancellationRequested) progress.Fail(0); }
        catch { progress.Fail(0); }
    }

    private async Task<List<Hit>> ScrapeTpbAsync(
        string query, string seasonPackQuery, string cleanTitle, int year, bool isSeries, int season, int episode,
        ScrapeProgress progress, CancellationToken ct)
    {
        var hits = new List<Hit>();
        await QueryTpbOnceAsync(query, cleanTitle, year, isSeries, season, episode, hits, progress, ct);
        if (!string.IsNullOrEmpty(seasonPackQuery) && !ct.IsCancellationRequested && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < progress.DeadlineAtMs - 2000L)
            await QueryTpbOnceAsync(seasonPackQuery, cleanTitle, year, true, season, episode, hits, progress, ct);
        return hits;
    }

    private async Task QueryTpbOnceAsync(
        string query, string cleanTitle, int year, bool isSeries, int season, int episode,
        List<Hit> outHits, ScrapeProgress progress, CancellationToken ct)
    {
        try
        {
            string url = $"https://apibay.org/q.php?q={Uri.EscapeDataString(query)}&cat=200";
            string? body = await HttpGetAsync(url, progress, ct);
            if (string.IsNullOrEmpty(body)) return;
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var obj in doc.RootElement.EnumerateArray())
            {
                string hash = OptStr(obj, "info_hash");
                if (hash == ZeroHash) continue;
                string name = OptStr(obj, "name");
                if (isSeries ? !IsAcceptableSeriesHit(name, season, episode) : !IsAcceptableMovieHit(name, cleanTitle, year))
                    continue;
                outHits.Add(new Hit(hash, name, OptLong(obj, "size"), OptInt(obj, "seeders"), "TPB"));
            }
        }
        catch (OperationCanceledException) { if (!ct.IsCancellationRequested) progress.Fail(0); }
        catch { progress.Fail(0); }
    }

    private async Task<List<Hit>> ScrapeEztvAsync(string imdb, int season, int episode, ScrapeProgress progress, CancellationToken ct)
    {
        var hits = new List<Hit>();
        try
        {
            string num = imdb.Substring(2).TrimStart('0');
            if (string.IsNullOrEmpty(num)) num = "0";
            string? body = await HttpGetAsync($"https://eztvx.to/api/get-torrents?imdb_id={Uri.EscapeDataString(num)}&limit=60", progress, ct);
            if (string.IsNullOrEmpty(body)) return hits;
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("torrents", out var arr) || arr.ValueKind != JsonValueKind.Array) return hits;
            foreach (var obj in arr.EnumerateArray())
            {
                string hash = OptStr(obj, "hash");
                string name = OptStr(obj, "filename");
                if (string.IsNullOrEmpty(name)) name = OptStr(obj, "title");
                int s = OptInt(obj, "season");
                int e = OptInt(obj, "episode");
                if (season > 0)
                {
                    if (s > 0 && s != season) continue;
                    if (episode > 0)
                    {
                        if (e > 0 && e != episode) continue;
                        if ((s <= 0 || e <= 0) && !IsAcceptableSeriesHit(name, season, episode)) continue;
                    }
                    else if (s <= 0 && !IsAcceptableSeriesHit(name, season, 0)) continue;
                }
                hits.Add(new Hit(hash, name, OptLong(obj, "size_bytes"), OptInt(obj, "seeds"), "EZTV"));
            }
        }
        catch (OperationCanceledException) { if (!ct.IsCancellationRequested) progress.Fail(0); }
        catch { progress.Fail(0); }
        return hits;
    }

    private async Task<List<Hit>> ScrapeIndexAsync(
        string name, string baseUrl, string imdb, bool isSeries, int season, int episode,
        ScrapeProgress progress, CancellationToken ct)
    {
        var hits = new List<Hit>();
        try
        {
            if (baseUrl.Contains(MfSecret, StringComparison.Ordinal))
            {
                string secret = await GetMediaFusionSecretAsync(baseUrl, ct);
                if (string.IsNullOrEmpty(secret)) return hits;
                baseUrl = baseUrl.Replace(MfSecret, secret, StringComparison.Ordinal);
            }
            string id = isSeries ? $"{imdb}:{season}:{episode}" : imdb;
            string url = $"{baseUrl}/stream/{(isSeries ? "series" : "movie")}/{id}.json";
            string? body = await HttpGetAsync(url, progress, ct);
            if (string.IsNullOrEmpty(body)) return hits;
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("streams", out var arr) || arr.ValueKind != JsonValueKind.Array) return hits;
            foreach (var st in arr.EnumerateArray())
            {
                string hash = OptStr(st, "infoHash").ToLowerInvariant();
                if (!Hex40Pattern.IsMatch(hash)) continue;
                string text = OptStr(st, "title");
                if (string.IsNullOrEmpty(text)) text = OptStr(st, "description");
                string label = OptStr(st, "name");
                string[] lines = text.Split('\n');
                string file = "";
                if (st.TryGetProperty("behaviorHints", out var bh) && bh.ValueKind == JsonValueKind.Object)
                    file = OptStr(bh, "filename");
                string torrent = IndexTorrentName(lines);
                if (string.IsNullOrEmpty(torrent)) torrent = file;
                if (string.IsNullOrEmpty(torrent)) continue;
                if (ResolutionRank(torrent) == 0)
                {
                    var rm = IdxRes.Match(file + " " + label);
                    if (rm.Success) torrent = torrent + " " + rm.Groups[1].Value;
                }
                var sm = IdxSeeds.Match(text);
                int seeders = sm.Success && int.TryParse(sm.Groups[1].Value, out int sv) ? sv : 0;
                long size = ParseIndexSize(text);
                var srcm = IdxSource.Match(text);
                string tracker = srcm.Success ? srcm.Groups[1].Value.Trim() : "";
                hits.Add(new Hit(hash, torrent, size, seeders, string.IsNullOrEmpty(tracker) ? name : $"{name}/{tracker}"));
            }
        }
        catch (OperationCanceledException) { if (!ct.IsCancellationRequested) progress.Fail(0); }
        catch { progress.Fail(0); }
        return hits;
    }

    private async Task<string> GetMediaFusionSecretAsync(string baseUrl, CancellationToken ct)
    {
        string origin = baseUrl[..baseUrl.IndexOf(MfSecret, StringComparison.Ordinal)].TrimEnd('/');
        string key = "mf|" + origin;
        lock (_holdLock)
        {
            if (_mfSecrets.TryGetValue(key, out string? saved) && !string.IsNullOrEmpty(saved)) return saved;
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _mfFailedAtMs < 30L * 60L * 1000L) return "";
        }
        try
        {
            string? body = await HttpPostJsonAsync(origin + "/encrypt-user-data", "{}", new ScrapeProgress(), ct);
            if (!string.IsNullOrEmpty(body))
            {
                using var doc = JsonDocument.Parse(body);
                string secret = OptStr(doc.RootElement, "encrypted_str");
                if (!string.IsNullOrEmpty(secret))
                {
                    lock (_holdLock)
                    {
                        _mfSecrets[key] = secret;
                        try { File.WriteAllText(_mfSecretsPath, JsonSerializer.Serialize(_mfSecrets)); } catch { }
                    }
                    return secret;
                }
            }
        }
        catch { }
        lock (_holdLock) _mfFailedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return "";
    }

    /* ---------- Title, Year, Season/Episode & Quality Matching (1:1 parity with Scraper.java) ---------- */

    internal static bool IsAcceptableMovieHit(string? name, string? expectedTitle, int expectedYear)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (SePattern.IsMatch(name) || SeasonOnlyPattern.IsMatch(name)) return false;

        name = StripDiacritics(name);
        string exp = StripDiacritics(expectedTitle ?? "");
        var exactTokens = Regex.Replace(exp.ToLowerInvariant(), "[^a-z0-9]+", " ")
            .Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        bool isSingleWord = exactTokens.Count == 1;

        string stripped = LeadingBracketTag.Replace(name, "", 1);
        stripped = Regex.Replace(stripped, @"(?i)\.(mkv|mp4|avi|m4v|mov|webm|ts)$", "");
        int offset = exactTokens.Count > 0 && Regex.IsMatch(exactTokens[0], @"^\d{4}$") && stripped.StartsWith(exactTokens[0], StringComparison.Ordinal) ? 4 : 0;
        string metadata = stripped[offset..];

        if (expectedYear > 0)
        {
            bool sawYear = false, matchedYear = false, exactYear = false;
            foreach (Match ym in YearPattern.Matches(metadata))
            {
                int y = int.Parse(ym.Groups[1].Value, CultureInfo.InvariantCulture);
                if (y >= 1920 && y <= 2035)
                {
                    sawYear = true;
                    if (y == expectedYear) { exactYear = true; matchedYear = true; break; }
                    if (Math.Abs(y - expectedYear) <= 1) matchedYear = true;
                }
            }
            if (isSingleWord)
            {
                if (!sawYear || !exactYear) return false;
            }
            else if (sawYear && !matchedYear)
            {
                return false;
            }
        }

        if (exactTokens.Count == 0) return true;
        if (exactTokens.Count <= 2)
        {
            var cut = ReleaseCutPattern.Match(metadata);
            string prefix = cut.Success ? stripped[..(offset + cut.Index)] : stripped;
            var pRaw = Regex.Replace(prefix.ToLowerInvariant(), "[^a-z0-9]+", " ")
                .Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var expSet = new HashSet<string>(exactTokens, StringComparer.Ordinal);
            var relTokens = new List<string>();
            foreach (string tok in pRaw)
            {
                if (!expSet.Contains(tok) && ShortTitleExtras.Contains(tok)) continue;
                relTokens.Add(tok);
            }
            return relTokens.SequenceEqual(exactTokens);
        }

        string normName = " " + Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", " ").Trim() + " ";
        var tokens = exactTokens.Where(t => t.Length >= 3).ToList();
        if (tokens.Count == 0) tokens = exactTokens;
        int matched = tokens.Count(t => normName.Contains(" " + t + " ", StringComparison.Ordinal));
        int needed = tokens.Count <= 2 ? tokens.Count : (int)Math.Ceiling(tokens.Count * 0.75);
        return matched >= needed;
    }

    internal static bool IsAcceptableSeriesHit(string? title, int season, int episode)
    {
        if (season <= 0 || string.IsNullOrEmpty(title)) return true;
        var matches = SePattern.Matches(title);
        if (matches.Count > 0)
        {
            foreach (Match m in matches)
            {
                int s, eStart, eEnd;
                if (m.Groups[1].Success)
                {
                    s = SafeInt(m.Groups[1].Value);
                    eStart = SafeInt(m.Groups[2].Value);
                    eEnd = m.Groups[3].Success ? SafeInt(m.Groups[3].Value) : eStart;
                }
                else
                {
                    s = SafeInt(m.Groups[4].Value);
                    eStart = SafeInt(m.Groups[5].Value);
                    eEnd = eStart;
                }
                if (s == season && (episode <= 0 || (episode >= eStart && episode <= Math.Max(eStart, eEnd))))
                    return true;
            }
            return false;
        }
        var smMatches = SeasonOnlyPattern.Matches(title);
        if (smMatches.Count > 0)
        {
            foreach (Match sm in smMatches)
            {
                string g = sm.Groups[1].Success ? sm.Groups[1].Value : sm.Groups[2].Value;
                if (SafeInt(g) == season) return true;
            }
            return false;
        }
        return true;
    }

    internal static bool IsCam(string? title)
        => !string.IsNullOrEmpty(title) && CamPattern.IsMatch(TsExtPattern.Replace(title, " "));

    internal static int ResolutionRank(string? title)
    {
        if (string.IsNullOrEmpty(title)) return 0;
        if (Res2160.IsMatch(title)) return 3;
        if (Res1080.IsMatch(title)) return 2;
        if (Res720.IsMatch(title)) return 1;
        return 0;
    }

    private static bool Qualifies(Hit h, bool isSeries)
        => !IsCam(h.Title) && ResolutionRank(h.Title) >= (isSeries ? 1 : 2);

    private static int CountUhd(IEnumerable<Hit> hits)
        => hits.Count(h => ResolutionRank(h.Title) >= 3 && !IsCam(h.Title));

    private static bool EnoughForEarlyExit(Dictionary<string, Hit> hits)
        => hits.Count >= 2 && CountUhd(hits.Values) > 0;

    private static int TierOf(long sizeBytes)
    {
        for (int t = 0; t < TierMin.Length; t++)
            if (sizeBytes >= TierMin[t]) return t;
        return TierMin.Length - 1;
    }

    private static void MergeHits(Dictionary<string, Hit> deduped, List<Hit> incoming, bool isSeries)
    {
        foreach (var h in incoming)
        {
            string normHash = (h.Hash ?? "").Trim().ToLowerInvariant();
            if (normHash.Length != 40 || normHash == ZeroHash || !Hex40Pattern.IsMatch(normHash)) continue;
            string normTitle = (h.Title ?? "").Trim();
            if (string.IsNullOrEmpty(normTitle)) continue;
            if (!isSeries && h.SizeBytes > 0 && h.SizeBytes < MinMovieBytes) continue;

            long size = Math.Max(0L, h.SizeBytes);
            int seeders = Math.Max(0, h.Seeders);
            string source = string.IsNullOrWhiteSpace(h.Source) ? "Torrent" : h.Source.Trim();

            if (!deduped.TryGetValue(normHash, out var existing))
            {
                deduped[normHash] = new Hit(normHash, normTitle, size, seeders, source);
            }
            else
            {
                long bestSize = Math.Max(existing.SizeBytes, size);
                int bestSeeders = Math.Max(existing.Seeders, seeders);
                int qDiff = ResolutionRank(normTitle) - ResolutionRank(existing.Title);
                bool preferNew = qDiff > 0 || (qDiff == 0 && (seeders > existing.Seeders || (seeders == existing.Seeders && size > existing.SizeBytes)));
                deduped[normHash] = new Hit(normHash, preferNew ? normTitle : existing.Title, bestSize, bestSeeders, preferNew ? source : existing.Source);
            }
        }
    }

    private static Dictionary<string, object> BuildStream(Hit hit, string prefix, string provider, int season, int episode)
    {
        var sb = new StringBuilder(hit.Title).Append("\n\uD83D\uDCBE ").Append(FormatSize(hit.SizeBytes));
        if (hit.Seeders > 0) sb.Append(" \u00B7 \uD83D\uDC64 ").Append(hit.Seeders);
        return new Dictionary<string, object>
        {
            ["name"] = prefix + hit.Source,
            ["title"] = sb.ToString(),
            ["url"] = $"debrid://{provider}/{hit.Hash}?s={season}&e={episode}",
            ["behaviorHints"] = new Dictionary<string, object> { ["filename"] = hit.Title }
        };
    }

    private static string IndexTorrentName(string[] lines)
    {
        foreach (string raw in lines)
        {
            string line = (raw ?? "").Trim();
            if (line.StartsWith("\uD83D\uDCC2", StringComparison.Ordinal) || line.StartsWith("\uD83D\uDCC1", StringComparison.Ordinal))
            {
                string name = line[2..].Trim();
                int arrow = name.IndexOf("\u2508\u27A4", StringComparison.Ordinal);
                if (arrow >= 0) name = name[(arrow + 2)..].Trim();
                if (!string.IsNullOrEmpty(name)) return name;
            }
        }
        string first = lines.Length > 0 ? (lines[0] ?? "").Trim() : "";
        if (string.IsNullOrEmpty(first) || char.IsHighSurrogate(first[0]) || first[0] == '\u2699') return "";
        return first;
    }

    private static long ParseIndexSize(string text)
    {
        var m = IdxSize.Match(text);
        if (!m.Success) return 0L;
        if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return 0L;
        double mul = char.ToUpperInvariant(m.Groups[2].Value[0]) switch
        {
            'T' => 1099511627776.0,
            'G' => 1073741824.0,
            'M' => 1048576.0,
            _ => 1024.0
        };
        return (long)(v * mul);
    }

    /* ---------- HTTP & host cooldowns ---------- */

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host.ToLowerInvariant(); }
        catch { return ""; }
    }

    private long HostHeldUntil(string url)
    {
        string h = HostOf(url);
        if (string.IsNullOrEmpty(h)) return 0L;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_holdLock)
        {
            if (!_hostHolds.TryGetValue(h, out long until)) return 0L;
            if (until <= now) { _hostHolds.Remove(h); return 0L; }
            return until;
        }
    }

    private void NoteHostOk(string url)
    {
        string h = HostOf(url);
        if (string.IsNullOrEmpty(h)) return;
        lock (_holdLock) _hostFailCycles.Remove(h);
    }

    private long NoteHostCooldown(string url, int code, string? retryAfter)
    {
        string h = HostOf(url);
        if (string.IsNullOrEmpty(h)) return 0L;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long until = DebridClient.ParseRetryAfterMs(retryAfter, now);
        long target;
        lock (_holdLock)
        {
            int cyc = (_hostFailCycles.TryGetValue(h, out int p) ? p : 0) + 1;
            _hostFailCycles[h] = cyc;
            long backoff = cyc <= 1 ? 180_000L : cyc == 2 ? 900_000L : 3_600_000L;
            long minMs = until > now ? 30_000L : (code == 503 ? 60_000L : backoff);
            target = until > now ? Math.Max(until, now + minMs) : now + minMs;
            if (_hostHolds.TryGetValue(h, out long prev) && prev > target) target = prev;
            _hostHolds[h] = target;
            try { File.WriteAllText(_holdsPath, JsonSerializer.Serialize(_hostHolds)); } catch { }
        }
        return target;
    }

    private async Task<string?> HttpGetAsync(string url, ScrapeProgress progress, CancellationToken ct)
    {
        long held = HostHeldUntil(url);
        if (held > 0) { progress.Fail(held, HostOf(url)); return null; }
        using var res = await _http.GetAsync(url, ct);
        return await AcceptResponseAsync(url, res, progress, ct);
    }

    private async Task<string?> HttpPostJsonAsync(string url, string jsonBody, ScrapeProgress progress, CancellationToken ct)
    {
        long held = HostHeldUntil(url);
        if (held > 0) { progress.Fail(held, HostOf(url)); return null; }
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        using var res = await _http.PostAsync(url, content, ct);
        return await AcceptResponseAsync(url, res, progress, ct);
    }

    private async Task<string?> AcceptResponseAsync(string url, HttpResponseMessage res, ScrapeProgress progress, CancellationToken ct)
    {
        int code = (int)res.StatusCode;
        if (code == 429 || code == 503)
        {
            string? ra = res.Headers.TryGetValues("Retry-After", out var vals) ? vals.FirstOrDefault() : null;
            long until = NoteHostCooldown(url, code, ra);
            progress.Fail(until, HostOf(url));
            return null;
        }
        if (code == 401 || code == 403 || code == 408 || code >= 500)
        {
            progress.Fail(0);
            return null;
        }
        if (code >= 200 && code < 300)
        {
            NoteHostOk(url);
            progress.Ok();
            return await res.Content.ReadAsStringAsync(ct);
        }
        return null;
    }

    /* ---------- Utilities ---------- */

    private static string StripDiacritics(string s)
    {
        string norm = s.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(norm.Length);
        foreach (char c in norm)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString();
    }

    private static string Pad2(int n) => (n >= 0 && n < 10) ? "0" + n : n.ToString(CultureInfo.InvariantCulture);
    private static int SafeInt(string s) => int.TryParse(s.Trim(), out int v) ? v : 0;

    private static string OptStr(JsonElement el, string key)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    private static int OptInt(JsonElement el, string key)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int p)) return p;
        return 0;
    }

    private static long OptLong(JsonElement el, string key)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return 0L;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long p)) return p;
        return 0L;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1) { val /= 1024.0; idx++; }
        if (idx == 0) return $"{bytes} B";
        return idx <= 2
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} {1}", val, units[idx])
            : string.Format(CultureInfo.InvariantCulture, "{0:0.00} {1}", val, units[idx]);
    }

    public void Dispose()
    {
        _debrid.CredentialsChanged -= OnCredentialsChanged;
        try { _http.Dispose(); } catch { }
        try { _gate.Dispose(); } catch { }
    }
}
