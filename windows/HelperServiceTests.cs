using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace AuraTV;

/// <summary>The helper's guide, ratings, subtitles, editor, log page and recordings, with a made-up provider on this PC.</summary>
internal static class HelperServiceTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("127.0.0.2");

    private sealed record Answer(int Status, byte[] Bytes, string Head) { public string Body => Encoding.UTF8.GetString(Bytes); }

    private static Answer Raw(IPAddress ip, int port, string method, string path, string headers = "", string body = "")
    {
        using var c = new TcpClient();
        c.Connect(ip, port);
        c.ReceiveTimeout = 15000;
        using var s = c.GetStream();
        s.Write(Encoding.UTF8.GetBytes($"{method} {path} HTTP/1.1\r\nHost: x\r\n{headers}" + (body.Length > 0 ? $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" : "") + "\r\n" + body));
        using var ms = new MemoryStream();
        try { s.CopyTo(ms); } catch (IOException) { }
        byte[] all = ms.ToArray();
        int cut = all.AsSpan().IndexOf("\r\n\r\n"u8);
        string head = Encoding.ASCII.GetString(all, 0, Math.Max(cut, 0));
        return cut < 0 ? new(0, [], "") : new(int.Parse(head.Split(' ')[1]), all[(cut + 4)..], head);
    }

    private static byte[] Gzip(byte[] b) { using var ms = new MemoryStream(); using (var g = new GZipStream(ms, CompressionLevel.Fastest)) g.Write(b); return ms.ToArray(); }
    private static byte[] Zip(params (string Name, byte[] Bytes)[] files)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, bytes) in files) { using var s = z.CreateEntry(name).Open(); s.Write(bytes); }
        return ms.ToArray();
    }
    private static string Resource(string name)
    {
        using var s = typeof(HelperServiceTests).Assembly.GetManifestResourceStream("AuraTV.Contract." + name)!;
        return new StreamReader(s, Encoding.UTF8).ReadToEnd();
    }
    private static bool Until(Func<bool> ok, int ms = 8000)
    {
        for (long end = Environment.TickCount64 + ms; Environment.TickCount64 < end; Thread.Sleep(15)) if (ok()) return true;
        return ok();
    }

    public static void Run(Action<bool, string> assert)
    {
        string temp = Path.Combine(Path.GetTempPath(), "aura-helper-" + Guid.NewGuid().ToString("N"));
        using var provider = new Provider();
        using var elsewhere = new Provider();
        long clock = 1_000_000;
        var helper = new HelperServer(() => [Lan], () => clock) { CacheDir = temp, MinRatings = 3, ReconnectMs = 30 };
        try
        {
            helper.Start();
            string auth = $"X-Aura-Token: {helper.Token}\r\n";
            Answer App(string method, string path, string body = "") => Raw(IPAddress.Loopback, helper.BoundPort, method, path, auth, body);
            Answer Post(string path, object body) => App("POST", path, JsonSerializer.Serialize(body));

            // Every new operation against every wrong authority
            (string Method, string Path)[] operations = [("POST", "/epg"), ("POST", "/epg/match"), ("POST", "/imdb"), ("POST", "/edit/start"), ("GET", "/edit/pending"),
                ("GET", "/edit/close"), ("POST", "/ts/start"), ("GET", "/ts/info"), ("GET", "/ts/stop")];
            string body = JsonSerializer.Serialize(new { url = provider.Url + "guide", ids = new[] { "tt1" }, names = new[] { "x" }, kinds = new { } });
            foreach (var (method, path) in operations)
                foreach (string headers in new[] { "", "X-Aura-Token: \r\n", $"X-Aura-Token: {new string('0', 32)}\r\n", auth + auth, auth + "Origin: https://evil.example\r\n", auth + "Origin: null\r\n" })
                    assert(Raw(IPAddress.Loopback, helper.BoundPort, method, path, headers, method == "POST" ? body : "").Status == 403, $"{method} {path} refuses a wrong authority");
            assert(helper.PrivilegedRuns == 0 && provider.Hits == 0, "No new operation ran after a refusal");
            foreach (string path in new[] { "/epg", "/epg/match", "/imdb", "/edit/start", "/ts/start" })
            {
                assert(App("POST", path, "not json").Status == 400 && App("POST", path, "{}").Status == 400, path + " refuses a malformed request");
                assert(App("GET", path).Status == 405, path + " needs POST");
            }
            assert(Post("/epg", new { url = "file:///c:/guide.xml" }).Status == 400 && Post("/ts/start", new { url = "file:///c:/x" }).Status == 400, "Only web addresses");
            assert(Raw(IPAddress.Loopback, helper.BoundPort, "GET", "/yt?v=abcdef").Body.Contains("iframe_api"), "The summary player's page is there for a frame");

            Guides(assert, helper, provider, Post);
            Ratings(assert, helper, provider, Post, temp);
            Subtitles(assert, helper, provider, elsewhere, App);
            Editor(assert, helper, App, () => clock, v => clock = v);
            Log(assert, helper);
            Recordings(assert, helper, provider, App, Post, temp);
            Cancellation(assert, helper, provider, auth);
        }
        finally
        {
            helper.Dispose();
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void Guides(Action<bool, string> assert, HelperServer helper, Provider provider, Func<string, object, Answer> post)
    {
        // The same files and answers as service.js and Android (tools/test-helper-contract.js)
        byte[] guide = Encoding.UTF8.GetBytes(Resource("guide.xml"));
        using var asked = JsonDocument.Parse(Resource("requests.json"));
        using var expected = JsonDocument.Parse(Resource("expected.json"));
        long now = asked.RootElement.GetProperty("now").GetInt64();
        helper.Clock = () => now;
        provider.Serve("guide", guide);
        provider.Serve("guide.gz", Gzip(guide));
        var times = asked.RootElement.GetProperty("times").EnumerateArray().Select(t => Xmltv.Time(t.GetString()));
        assert(times.SequenceEqual(expected.RootElement.GetProperty("times").EnumerateArray().Select(t => t.GetInt64())), "Guide times match the other devices");
        var names = asked.RootElement.GetProperty("names").EnumerateArray().Select(t => Xmltv.Compact(t.GetString()));
        assert(names.SequenceEqual(expected.RootElement.GetProperty("names").EnumerateArray().Select(t => t.GetString())), "Channel names match the other devices");
        foreach (var p in asked.RootElement.GetProperty("posts").EnumerateArray())
            foreach (string file in new[] { "guide", "guide.gz" })
            {
                var body = p[2].EnumerateObject().ToDictionary(x => x.Name, x => (object)x.Value);
                body["url"] = provider.Url + file;
                var got = post(p[1].GetString()!, body);
                using var answer = JsonDocument.Parse(got.Body);
                assert(got.Status == 200 && Same(answer.RootElement, expected.RootElement.GetProperty(p[0].GetString()!)), $"Guide, {p[0].GetString()}, {file}");
            }
        // Kept for three hours, then read again. A failure is said and not kept.
        provider.Hits = 0;
        object ask = new { url = provider.Url + "guide" };
        post("/epg", ask);
        assert(provider.Hits == 0, "A guide is not downloaded twice");
        helper.Clock = () => now + 3 * 3600_000;
        provider.Serve("guide", guide, 503);
        var refused = post("/epg", ask);
        assert(refused.Status == 502 && refused.Body == "{\"error\":\"HTTP 503\"}" && provider.Hits == 1, "An old guide is read again and the provider's refusal is said");
        provider.Serve("guide", guide);
        assert(post("/epg", ask).Status == 200, "It works again afterwards");
        // A server that only lets players in
        provider.On("players", (q, s) => Provider.Send(s, q.Header("User-Agent").StartsWith("VLC/") ? 200 : 403, guide));
        assert(post("/epg/match", new { url = provider.Url + "players", names = new[] { "france2" } }).Status == 200, "A refused guide is asked for again as a player");
        // Asked five times at once: one download
        provider.On("slow-guide", async (_, s) => { await Task.Delay(300); await Provider.Send(s, 200, guide); });
        provider.Hits = 0;
        int ok = 0;
        Parallel.For(0, 5, _ => { if (post("/epg", new { url = provider.Url + "slow-guide" }).Status == 200) Interlocked.Increment(ref ok); });
        assert(ok == 5 && provider.Hits == 1, "One download serves everybody who waits");
        provider.Serve("broken", Encoding.UTF8.GetBytes("<tv>" + new string('<', 50_000) + "<programme start=\"2026"));
        assert(post("/epg", new { url = provider.Url + "broken" }).Body.Contains("\"total\":0"), "A broken guide is an empty one");
        provider.Serve("cut.gz", Gzip(guide)[..200]);
        assert(post("/epg", new { url = provider.Url + "cut.gz" }).Status is 200 or 502, "A cut download ends");
    }

    private static bool Same(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        if (a.ValueKind == JsonValueKind.Object)
            return a.EnumerateObject().Count() == b.EnumerateObject().Count() && a.EnumerateObject().All(p => b.TryGetProperty(p.Name, out var v) && Same(p.Value, v));
        if (a.ValueKind == JsonValueKind.Array) return a.GetArrayLength() == b.GetArrayLength() && a.EnumerateArray().Zip(b.EnumerateArray()).All(x => Same(x.First, x.Second));
        return a.ToString() == b.ToString();
    }

    private static void Ratings(Action<bool, string> assert, HelperServer helper, Provider provider, Func<string, object, Answer> post, string temp)
    {
        long now = 1_900_000_000_000;
        helper.Clock = () => now;
        helper.RatingsUrl = provider.Url + "ratings.tsv.gz";
        object ask = new { ids = new[] { "tt0000003", "tt0000001", "tt0000009", "tt0000404", "nonsense" } };
        provider.Serve("ratings.tsv.gz", [], 500);
        provider.Hits = 0;
        var down = post("/imdb", ask);
        assert(down.Status == 503 && down.Body == "{\"error\":\"unavailable\"}" && down.Head.Contains("Retry-After: 600"), "Ratings that cannot be read are said to be unavailable");
        provider.Serve("ratings.tsv.gz", Gzip(Encoding.ASCII.GetBytes("tconst\taverageRating\tnumVotes\ntt0000009\t9.9\t4\ntt0000003\t7.5\t12\ntt0000001\t10.0\t5\ntt0000002\t1.0\t99\nbad line\n")));
        assert(post("/imdb", ask).Status == 503 && provider.Hits == 1, "Not asked again at once");
        now += 11 * 60_000;
        assert(post("/imdb", ask).Body == "{\"ratings\":{\"tt0000003\":7.5,\"tt0000001\":10},\"at\":" + now + "}", "Ratings by id, without those of a handful of votes");
        provider.Hits = 0;
        post("/imdb", ask);
        using (var again = new HelperServer(() => [], null) { CacheDir = temp, MinRatings = 3, RatingsUrl = helper.RatingsUrl, Clock = helper.Clock })
        {
            again.Start();
            var kept = Raw(IPAddress.Loopback, again.BoundPort, "POST", "/imdb", $"X-Aura-Token: {again.Token}\r\n", JsonSerializer.Serialize(ask));
            assert(kept.Body.Contains("7.5") && provider.Hits == 0, "The day's file is kept between starts");
        }
        now += 25 * 3600_000;
        assert(post("/imdb", ask).Body.Contains(now.ToString()) && provider.Hits == 1, "A new day, a new file");
    }

    private static void Subtitles(Action<bool, string> assert, HelperServer helper, Provider provider, Provider elsewhere, Func<string, string, string, Answer> app)
    {
        Answer Sub(string file, string extra = "") => app("GET", "/subs/get?u=" + Uri.EscapeDataString(provider.Url + file) + extra, "");
        const string srt = "1\n00:00:01,000 --> 00:00:02,000\nDéjà vu, čeština\n";
        const string ass = "[V4+ Styles]\r\nStyle: Top,Arial,40,&H00FFFFFF,-1,0,8\r\n\r\n[Events]\r\nDialogue: 0,0:00:01.50,0:00:02.75,Top,,0,0,0,,{\\an8\\i1}Ça va{\\i0}\\Nici\r\n";
        provider.Serve("utf8", Encoding.UTF8.GetBytes(srt));
        provider.Serve("bom", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(srt)]);
        provider.Serve("utf16le", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(srt)]);
        provider.Serve("utf16be", [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(srt)]);
        provider.Serve("gz", Gzip(Encoding.UTF8.GetBytes(srt)));
        foreach (string f in new[] { "utf8", "bom", "utf16le", "utf16be", "gz" }) assert(Sub(f).Body == srt, "Subtitle text is read from " + f);
        provider.Serve("western", [.. "Caf"u8, 0xE9, .. " "u8, 0x80, .. " "u8, 0x9C]);
        assert(Sub("western").Body == "Café € œ", "Anything that is not UTF-8 is Windows-1252");
        provider.Serve("ass", Encoding.UTF8.GetBytes(ass));
        assert(Sub("ass").Body == ass, "ASS styles and times arrive unchanged");
        provider.Serve("season", Zip(("Show.S01E01.srt", "one"u8.ToArray()), ("Show.1x02.srt", "a much longer wrong one"u8.ToArray()), ("sub/show.s01.e02.ass", "two styled"u8.ToArray()),
            ("Show.S01E20.srt", "twenty"u8.ToArray()), ("readme.txt", "read me"u8.ToArray()), ("__MACOSX/Show.S01E02.srt", "junk"u8.ToArray())));
        assert(Sub("season", "&ep=S01E01").Body == "one" && Sub("season", "&ep=S01E02").Body == "two styled" && Sub("season", "&ep=S01E20").Body == "twenty", "A season's archive gives the episode");
        assert(Sub("season").Body == "a much longer wrong one" && Sub("season", "&ep=S09E09").Body == "a much longer wrong one", "Without one, its longest .srt");
        provider.Serve("none", Zip(("readme.txt", "x"u8.ToArray())));
        assert(Sub("none").Status == 502 && Sub("none").Body.Contains("no subtitle in the zip"), "An archive without subtitles is said");
        provider.Serve("bad", [0x50, 0x4B, 3, 4, 9, 9, 9, 9]);
        provider.Serve("rar", "Rar!\u001a\u0007\u0000 and so on"u8.ToArray());
        assert(Sub("bad").Body.Contains("unreadable file") && Sub("rar").Body.Contains("unreadable file"), "Archives that cannot be opened are said");
        provider.Serve("bomb.zip", Zip(("a.srt", new byte[9_000_000]), ("b.srt", "small"u8.ToArray())));
        provider.Serve("bomb.gz", Gzip(new byte[9_000_000]));
        assert(Sub("bomb.zip").Body == "small" && Sub("bomb.gz").Status == 502, "What grows too large is not unpacked");
        provider.Serve("denied", "secret words"u8.ToArray(), 401);
        assert(Sub("denied").Status == 502 && Sub("denied").Body == "{\"error\":\"HTTP 401\"}", "A provider's refusal is said without its words");

        // SubSource's key: to SubSource, and not along with a redirect
        provider.On("key", (q, s) => Provider.Send(s, 200, Encoding.ASCII.GetBytes("[" + q.Header("X-API-Key") + "]")));
        elsewhere.On("key", (q, s) => Provider.Send(s, 200, Encoding.ASCII.GetBytes("[" + q.Header("X-API-Key") + "]")));
        provider.On("moved", (_, s) => Provider.Send(s, 302, [], "Location: " + elsewhere.Url + "key\r\n"));
        provider.On("loop", (_, s) => Provider.Send(s, 302, [], "Location: /loop\r\n"));
        assert(Sub("key", "&key=synthetic").Body == "[]", "Another server does not get the key");
        helper.SubSource = new Uri(provider.Url);
        assert(Sub("key", "&key=synthetic").Body == "[synthetic]" && Sub("key").Body == "[]", "SubSource gets the key it was given");
        assert(Sub("moved", "&key=synthetic").Body == "[]", "A redirect does not carry the key to another server");
        assert(Sub("loop").Status == 502, "An endless redirect ends");
    }

    private static void Editor(Action<bool, string> assert, HelperServer helper, Func<string, string, string, Answer> app, Func<long> clock, Action<long> setClock)
    {
        string list = JsonSerializer.Serialize(new { v = 1, kinds = new { live = new[] { new { key = "a", name = "News <b>" } } }, favs = new[] { "c1" } });
        (string Token, Uri Url, string Key) Open()
        {
            using var d = JsonDocument.Parse(app("POST", "/edit/start", list).Body);
            var r = d.RootElement;
            return (r.GetProperty("token").GetString()!, new Uri(r.GetProperty("urls")[0].GetString()!), r.GetProperty("pairingKey").GetString()!);
        }
        Answer Phone(Uri u, string method, string path, string body = "", string headers = "") => Raw(Lan, u.Port, method, path, headers, body);
        string Save(string token, object data, string key) => HelperTests.Seal(key, new { k = token, data });
        bool Closed(Uri u) { try { using var c = new TcpClient(); c.Connect(Lan, u.Port); return false; } catch (SocketException) { return true; } }

        var e = Open();
        var page = Phone(e.Url, "GET", e.Url.PathAndQuery, "", "Accept-Language: fr-FR\r\n");
        assert(page.Body.Contains($"var K=\"{e.Token}\"") && page.Body.Contains("sealSubmission(b)") && !page.Body.Contains("__APLTV_") && page.Body.Contains("Envoyer"), "The editor's page is in the phone's language and encrypts what it sends");
        assert(!page.Body.Contains(e.Key) && !page.Body.Contains(helper.Token), "It shows neither the key nor the app's token");
        assert(Phone(e.Url, "GET", "/edit/data?k=" + e.Token).Body == list, "The phone reads the list");
        assert(Phone(e.Url, "GET", "/edit").Body.Contains("done") && Phone(e.Url, "GET", "/edit/data?k=WRONG").Status == 403, "Without the code there is no list");
        assert(Phone(e.Url, "GET", "/fetch?u=x", "", $"X-Aura-Token: {helper.Token}\r\n").Status == 404 && Phone(e.Url, "POST", "/submit", "{}").Status == 404, "The editor's listener has nothing else");
        assert(app("GET", "/edit/pending?k=" + e.Token, "").Body == "{\"data\":null}", "Nothing was sent yet");
        object change = new { favs = new[] { "c2" }, groups = Array.Empty<object>(), other = "dropped" };
        assert(Phone(e.Url, "POST", "/edit/save", JsonSerializer.Serialize(new { k = e.Token, data = change })).Status == 403, "A readable change is refused");
        assert(Phone(e.Url, "POST", "/edit/save", Save(e.Token, new { favs = "not a list" }, e.Key)).Status == 403, "A malformed change is refused");
        string sent = Save(e.Token, change, e.Key);
        assert(Phone(e.Url, "POST", "/edit/save", sent).Status == 200, "A change is taken");
        assert(Phone(e.Url, "POST", "/edit/save", sent).Status == 403, "The same one is not taken twice");
        assert(app("GET", "/edit/pending?k=" + e.Token, "").Body == "{\"data\":{\"groups\":[],\"favs\":[\"c2\"]}}", "The app receives the parts it knows");
        assert(app("GET", "/edit/pending?k=" + e.Token, "").Body == "{\"data\":null}", "Once");
        // Two phones at once: each answer whole, the last one counts
        Parallel.For(0, 8, i => Phone(e.Url, "POST", "/edit/save", Save(e.Token, new { favs = Enumerable.Repeat("p" + i, 3000) }, e.Key)));
        using (var d = JsonDocument.Parse(app("GET", "/edit/pending?k=" + e.Token, "").Body))
        {
            var favs = d.RootElement.GetProperty("data").GetProperty("favs").EnumerateArray().Select(x => x.GetString()).ToList();
            assert(favs.Count == 3000 && favs.Distinct().Count() == 1, "Changes sent at once are not mixed");
        }
        // A setup code beside it, a later editor, its end
        using (var s = JsonDocument.Parse(app("POST", "/session", "{}").Body))
        {
            app("GET", "/session/close?k=" + s.RootElement.GetProperty("token").GetString(), "");
            assert(!Closed(e.Url), "Closing the setup code leaves the editor");
        }
        var later = Open();
        assert(Phone(later.Url, "GET", "/edit/data?k=" + e.Token).Status == 403 && Phone(later.Url, "POST", "/edit/save", Save(e.Token, change, e.Key)).Status == 403, "A new editor ends the one before it");
        setClock(clock() + HelperServer.SessionTtlMs - 1);
        app("GET", "/edit/pending?k=" + later.Token, "");
        setClock(clock() + HelperServer.SessionTtlMs - 1);
        assert(Phone(later.Url, "GET", "/edit/data?k=" + later.Token).Status == 200, "It stays while the app shows it");
        setClock(clock() + HelperServer.SessionTtlMs);
        assert(app("GET", "/edit/pending?k=" + later.Token, "").Body.Contains("expired") && Closed(later.Url), "Then it ends");
        var closed = Open();
        app("GET", "/edit/close", "");
        assert(Closed(closed.Url) && app("GET", "/edit/pending?k=" + closed.Token, "").Body.Contains("expired"), "Leaving the page closes it");
        var guessed = Open();
        for (int i = 0; i < HelperServer.MaxWrongCodes; i++) try { Phone(guessed.Url, "GET", "/edit?k=GUESS" + i); } catch (SocketException) { }
        assert(Closed(guessed.Url), "Guessing closes it");
    }

    private static void Log(Action<bool, string> assert, HelperServer helper)
    {
        string said = HelperServer.Redact("open http://tv.test:8080/live/user1/pass1/5.ts?token=abc Authorization: Bearer eyJhb.c password=hunter2 {\"apiKey\":\"k-123\"} mac 00:1A:79:12:34:56 at 12:00:01 fps=23.976");
        foreach (string secret in new[] { "user1", "pass1", "tv.test", "abc", "eyJhb", "hunter2", "k-123", "00:1A" }) assert(!said.Contains(secret), "The log does not say " + secret);
        assert(said.Contains("fps=23.976") && said.Contains("12:00:01"), "The rest of it stays");
        var (token, urls) = helper.ShareLog("Aura\"log\r\n.txt", "<script>line</script>\n" + new string('x', 2_100_000) + "\nend");
        var u = new Uri(urls[0]);
        var page = Raw(Lan, u.Port, "GET", u.PathAndQuery);
        assert(page.Status == 200 && !page.Body.Contains("<script>") && page.Body.Contains("end</pre>") && page.Bytes.Length < 2_200_000, "The log's page is escaped and bounded");
        var file = Raw(Lan, u.Port, "GET", $"/diag/log?k={token}&dl=1");
        assert(file.Head.Contains("filename=\"Auralog.txt\"") && file.Body.EndsWith("end"), "It downloads under a plain name");
        assert(Raw(Lan, u.Port, "GET", "/diag/log?k=NO").Status == 403 && Raw(Lan, u.Port, "GET", "/diag").Status == 403 && Raw(Lan, u.Port, "GET", "/edit").Status == 404, "And only with its code");
        helper.ShareLog("x", "y");
        bool closed = false;
        try { Raw(Lan, u.Port, "GET", u.PathAndQuery); } catch (SocketException) { closed = true; }
        assert(closed || Raw(Lan, u.Port, "GET", u.PathAndQuery).Status == 403, "A new log replaces it");
    }

    private static byte[] Packets(int count, byte mark)
    {
        byte[] b = new byte[count * 188];
        for (int i = 0; i < count; i++) { b[i * 188] = 0x47; b[i * 188 + 1] = mark; }
        return b;
    }

    private static void Recordings(Action<bool, string> assert, HelperServer helper, Provider provider, Func<string, string, string, Answer> app, Func<string, object, Answer> post, string temp)
    {
        long now = 1_950_000_000_000;
        helper.Clock = () => Interlocked.Read(ref now);
        string dir = Path.Combine(temp, "timeshift");
        // Left by a crash, held by another Aura TV, and somebody's own file
        foreach (string d in new[] { "rec-crashed", "rec-other", "rec-mixed", "holiday" }) Directory.CreateDirectory(Path.Combine(dir, d));
        foreach (string f in new[] { "rec-crashed/piece-1.ts", "rec-crashed/lock", "rec-other/piece-1.ts", "rec-mixed/piece-1.ts", "rec-mixed/mine.ts", "holiday/piece-1.ts" }) File.WriteAllText(Path.Combine(dir, f), "x");
        using (new FileStream(Path.Combine(dir, "rec-other", "lock"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using var go = new SemaphoreSlim(0);
            byte mark = 1;
            provider.On("channel", async (_, s) =>
            {
                await s.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nConnection: close\r\n\r\n"u8.ToArray());
                await s.WriteAsync("junk"u8.ToArray());                             // the first packet is cut
                await s.WriteAsync(Packets(10, 0));
                while (await go.WaitAsync(20_000)) { if (mark == 255) return; await s.WriteAsync(Packets(10, mark)); }
            });
            var started = post("/ts/start", new { url = provider.Url + "channel" });
            assert(started.Status == 200, "A channel is kept: " + started.Body);
            using var info = JsonDocument.Parse(started.Body);
            string id = info.RootElement.GetProperty("id").GetString()!;
            long from = info.RootElement.GetProperty("from").GetInt64();
            assert(id.Length == 32 && info.RootElement.GetProperty("live").GetBoolean() && from == now && !started.Body.Contains(provider.Url), "Its answer has the id and not the address");
            assert(!Directory.Exists(Path.Combine(dir, "rec-crashed")) && File.Exists(Path.Combine(dir, "rec-other", "piece-1.ts")), "What a crash left is removed, another Aura TV's is not");
            assert(File.Exists(Path.Combine(dir, "rec-mixed", "mine.ts")) && File.Exists(Path.Combine(dir, "holiday", "piece-1.ts")), "Files that are not the helper's stay");

            long Total() { using var d = JsonDocument.Parse(app("GET", "/ts/info?id=" + id, "").Body); return d.RootElement.GetProperty("bytes").GetInt64(); }
            string Kept() { using var d = JsonDocument.Parse(app("GET", "/ts/info?id=" + id, "").Body); return d.RootElement.GetProperty("bytes") + " " + d.RootElement.GetProperty("segs"); }
            void More(byte m) { string before = Kept(); mark = m; go.Release(); if (!Until(() => Kept() != before)) throw new Exception("FAIL: nothing more was kept"); }
            for (byte i = 1; i <= 3; i++) { Interlocked.Add(ref now, 4000); More(i); }

            // The player: only with the id, from that moment, then what comes
            assert(Raw(IPAddress.Loopback, helper.BoundPort, "GET", "/ts/stream.ts?t=0").Status == 404 && Raw(IPAddress.Loopback, helper.BoundPort, "GET", "/ts/stream.ts?id=" + new string('0', 32)).Status == 404, "A recording needs its id");
            using (var player = new TcpClient())
            {
                player.Connect(IPAddress.Loopback, helper.BoundPort);
                player.ReceiveTimeout = 8000;
                var s = player.GetStream();
                s.Write(Encoding.ASCII.GetBytes($"GET /ts/stream.ts?id={id}&t={from + 9000} HTTP/1.1\r\nHost: x\r\n\r\n"));
                int cut = 0;
                while (cut < 4) cut = s.ReadByte() is '\r' or '\n' ? cut + 1 : 0;
                byte[] got = new byte[20 * 188];
                s.ReadExactly(got);
                assert(got[0] == 0x47 && got[1] == 2 && got[10 * 188 + 1] == 3, "It starts at the piece of that moment");
                mark = 4; go.Release();
                byte[] next = new byte[10 * 188];
                s.ReadExactly(next);
                assert(next[1] == 4, "And follows the channel");
            }
            // The limit: the oldest goes
            string Files() => string.Join(",", Directory.GetDirectories(dir, "rec-*").Where(d => !d.EndsWith("other") && !d.EndsWith("mixed")).SelectMany(Directory.GetFiles).Select(Path.GetFileName).Order());
            Interlocked.Add(ref now, 60 * 60_000 - 8000);
            More(5);
            using (var d = JsonDocument.Parse(app("GET", "/ts/info?id=" + id, "").Body))
                assert(d.RootElement.GetProperty("from").GetInt64() == from + 4000 && Files() == "lock,piece-1.ts,piece-2.ts,piece-3.ts,piece-4.ts", "An hour is kept, and no more");

            // The channel stops and comes back, then another channel replaces it
            provider.Hits = 0;
            mark = 255; go.Release();
            assert(Until(() => provider.Hits >= 1), "A channel that stops is asked for again");
            provider.On("other", async (_, s) => { await s.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"u8.ToArray()); await s.WriteAsync(Packets(600, 9)); await Task.Delay(20_000); });
            string second = post("/ts/start", new { url = provider.Url + "other" }).Body;
            assert(second.Contains("\"live\":true") && app("GET", "/ts/info?id=" + id, "").Status == 404, "Another channel replaces it");
            assert(Directory.GetDirectories(dir, "rec-*").Length == 3, "One recording at a time");
            app("GET", "/ts/stop", "");
            assert(Directory.GetDirectories(dir, "rec-*").Length == 2 && app("GET", "/ts/info", "").Status == 404, "Stopping removes it");

            // Refusals and limits
            provider.Serve("gone", [], 403);
            provider.Serve("page", Encoding.ASCII.GetBytes(new string('p', 150_000)));
            assert(post("/ts/start", new { url = provider.Url + "gone" }).Body == "{\"error\":\"HTTP 403\"}", "A refused channel is said");
            assert(post("/ts/start", new { url = provider.Url + "page" }).Body == "{\"error\":\"not MPEG-TS\"}", "So is one that is no channel");
            var space = helper.FreeSpace;
            helper.FreeSpace = _ => 1000;
            assert(post("/ts/start", new { url = provider.Url + "other" }).Body == "{\"error\":\"disk unavailable\"}" && Directory.GetDirectories(dir, "rec-*").Length == 2, "A full disk is not filled further");
            helper.FreeSpace = space;
            helper.MaxRecordingBytes = 188 * 300;
            provider.On("fast", async (_, s) =>
            {
                await s.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n"u8.ToArray());
                for (int i = 0; i < 40; i++) { await s.WriteAsync(Packets(50, (byte)i)); Interlocked.Add(ref now, 4000); await Task.Delay(5); }
                await Task.Delay(20_000);
            });
            using (var d = JsonDocument.Parse(post("/ts/start", new { url = provider.Url + "fast" }).Body)) id = d.RootElement.GetProperty("id").GetString()!;
            assert(Until(() => { using var d = JsonDocument.Parse(app("GET", "/ts/info?id=" + id, "").Body); return d.RootElement.GetProperty("to").GetInt64() - d.RootElement.GetProperty("from").GetInt64() > 0 && Total() is > 0 and <= 188 * 300; }), "Its size has a limit");
            app("GET", "/ts/stop", "");
            assert(Directory.GetDirectories(dir, "rec-*").Length == 2, "Nothing is left");
        }
    }

    private static void Cancellation(Action<bool, string> assert, HelperServer helper, Provider provider, string auth)
    {
        foreach (string path in new[] { "/epg", "/epg/match", "/ts/start", "/fetch" })
        {
            bool left = false;
            provider.On("hang", async (_, s) => { try { while (await s.ReadAsync(new byte[1]) > 0) { } } catch (IOException) { } left = true; });
            string url = provider.Url + "hang", body = JsonSerializer.Serialize(new { url, names = new[] { "x" } });
            provider.Hits = 0;
            using (var c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, helper.BoundPort);
                c.GetStream().Write(Encoding.UTF8.GetBytes(path == "/fetch" ? $"GET /fetch?u={Uri.EscapeDataString(url)} HTTP/1.1\r\n{auth}\r\n"
                    : $"POST {path} HTTP/1.1\r\n{auth}Content-Length: {body.Length}\r\n\r\n{body}"));
                assert(Until(() => provider.Hits == 1), path + " asks the provider");
            }
            assert(Until(() => left), path + " lets the provider go when nobody waits any more");
        }
    }

    /// <summary>A provider whose answers a test sets.</summary>
    private sealed class Provider : IDisposable
    {
        internal sealed class Query(Dictionary<string, string> headers) { public string Header(string name) => headers.GetValueOrDefault(name, ""); }
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<Query, Stream, Task>> _answers = new();
        public int Hits;
        public string Url { get; }

        public Provider()
        {
            _l.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_l.LocalEndpoint).Port}/";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var c = await _l.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (c)
                        {
                            try
                            {
                                var s = c.GetStream();
                                var head = new StringBuilder();
                                byte[] one = new byte[1];
                                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await s.ReadAsync(one) <= 0) return; head.Append((char)one[0]); }
                                string[] lines = head.ToString().Split("\r\n");
                                var headers = lines.Skip(1).Where(x => x.Contains(": ")).ToDictionary(x => x[..x.IndexOf(':')], x => x[(x.IndexOf(':') + 2)..], StringComparer.OrdinalIgnoreCase);
                                Interlocked.Increment(ref Hits);
                                await _answers[lines[0].Split(' ')[1].TrimStart('/')](new(headers), s);
                            }
                            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
                        }
                    });
                }
            });
        }
        public void On(string path, Func<Query, Stream, Task> answer) => _answers[path] = answer;
        public void Serve(string path, byte[] body, int status = 200) => On(path, (_, s) => Send(s, status, body));
        public static async Task Send(Stream s, int status, byte[] body, string headers = "")
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\n{headers}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await s.WriteAsync(body);
        }
        public void Dispose() => _l.Stop();
    }
}
