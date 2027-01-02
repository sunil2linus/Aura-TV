using System.IO;
using System.Text;
using System.Text.Json;

namespace AuraTV;

/// <summary>/imdb: ratings from IMDb's own daily file (personal and non-commercial use), as in Android's Helper.java.</summary>
internal sealed partial class HelperServer
{
    private const long RatingsFreshMs = 24 * Hour, RatingsRestMs = 10 * 60_000L;
    private const int MaxRatingIds = 2000;
    internal string RatingsUrl = "https://datasets.imdbws.com/title.ratings.tsv.gz";
    internal int MinRatings = 1000;

    private sealed record RatingTable(long At, int[] Ids, byte[] Tenths)
    {
        public double Find(string id)
            => int.TryParse(id.StartsWith("tt", StringComparison.Ordinal) ? id[2..] : id, System.Globalization.NumberStyles.None, null, out int k)
                && Array.BinarySearch(Ids, k) is >= 0 and var i ? Tenths[i] / 10.0 : 0;
    }

    private readonly object _ratingsLock = new();
    private RatingTable? _ratings;
    private SharedLoad<RatingTable>? _ratingsLoad;
    private long _ratingsRest;

    private async Task Ratings(Request r)
    {
        using var doc = JsonDocument.Parse(r.Body);
        if (Strings(doc.RootElement, "ids") is not { Count: > 0 } ids) { await r.Json(400, "{\"error\":\"bad request\"}"); return; }
        RatingTable table;
        try { table = await LoadRatings(r.Gone); }
        catch (Exception e) when (e is not OperationCanceledException || !r.Gone.IsCancellationRequested)
        {
            // The page then asks Cinemeta, and this again in 10 minutes.
            await WriteResponse(r, 503, "application/json; charset=utf-8", "{\"error\":\"unavailable\"}"u8.ToArray(), (RatingsRestMs / 1000).ToString());
            return;
        }
        var ratings = new Dictionary<string, double>();
        foreach (string id in ids.Take(MaxRatingIds)) if (table.Find(id) is > 0 and var v) ratings[id] = v;
        await r.Json(200, JsonSerializer.Serialize(new { ratings, at = table.At }));
    }

    private async Task<RatingTable> LoadRatings(CancellationToken gone)
    {
        Task<RatingTable>? loading = null;
        lock (_ratingsLock)
        {
            long now = Clock();
            if (_ratings != null && now - _ratings.At is >= 0 and < RatingsFreshMs) return _ratings;
            if (now < _ratingsRest) throw new ProviderException("unavailable");
            if (_ratingsLoad == null || !_ratingsLoad.TryJoin(gone, out loading))
            {
                _ratingsLoad = new(async stop =>
                {
                    try
                    {
                        var t = KeptRatings() ?? await FetchRatings(stop);
                        lock (_ratingsLock) { _ratings = t; _ratingsLoad = null; }
                        return t;
                    }
                    catch (Exception)
                    {
                        // Left by everybody is no fault of the provider's
                        lock (_ratingsLock) if (!stop.IsCancellationRequested) { _ratingsRest = Clock() + RatingsRestMs; _ratingsLoad = null; }
                        throw;
                    }
                });
                _ratingsLoad.TryJoin(gone, out loading);
            }
        }
        return await loading!;
    }

    private string RatingsFile => Path.Combine(CacheDir, "imdb.bin");

    private RatingTable? KeptRatings()
    {
        try
        {
            using var f = new BinaryReader(new BufferedStream(File.OpenRead(RatingsFile), 65536));
            long at = f.ReadInt64();
            int n = f.ReadInt32();
            if (Clock() - at is < 0 or >= RatingsFreshMs || n is <= 0 or >= 10_000_000) return null;
            int[] ids = new int[n];
            for (int i = 0; i < n; i++) ids[i] = f.ReadInt32();
            byte[] tenths = f.ReadBytes(n);
            return tenths.Length == n ? new(at, ids, tenths) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task<RatingTable> FetchRatings(CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop, _cts.Token);
        limit.CancelAfter(180_000);
        using var got = await Ask(RatingsUrl, null, limit.Token);
        NeedOk(got);
        await using var s = await Opened(await got.Content.ReadAsStreamAsync(limit.Token), limit.Token);
        using var reader = new StreamReader(s, Encoding.UTF8, false, 1 << 16);
        var keys = new List<long>(1 << 20);
        while (await reader.ReadLineAsync(limit.Token) is { } line)
        {
            string[] f = line.Split('\t');
            if (f.Length != 3 || !f[0].StartsWith("tt", StringComparison.Ordinal) || !int.TryParse(f[0].AsSpan(2), out int id)
                || !double.TryParse(f[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
                || !int.TryParse(f[2], out int votes)) continue;
            int tenths = (int)Math.Round(v * 10);
            if (votes >= 5 && id > 0 && tenths is > 0 and <= 100) keys.Add((long)id * 256 + tenths);      // a handful of votes is not a rating
            if (keys.Count >= 10_000_000) throw new ProviderException("too big");
        }
        if (keys.Count < MinRatings) throw new ProviderException("only " + keys.Count + " ratings");
        keys.Sort();
        var t = new RatingTable(Clock(), keys.Select(k => (int)(k / 256)).ToArray(), keys.Select(k => (byte)(k % 256)).ToArray());
        try
        {
            Directory.CreateDirectory(CacheDir);
            string next = RatingsFile + ".new";
            using (var o = new BinaryWriter(new BufferedStream(File.Create(next), 65536)))
            {
                o.Write(t.At);
                o.Write(t.Ids.Length);
                foreach (int id in t.Ids) o.Write(id);
                o.Write(t.Tenths);
            }
            File.Move(next, RatingsFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }       // downloaded again tomorrow, or at the next start
        return t;
    }
}
