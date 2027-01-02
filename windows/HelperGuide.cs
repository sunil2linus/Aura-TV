using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>XMLTV, read as it arrives. The same rules as Android's Helper.java (readXmltv, loadXmltv, matchXmltv).</summary>
internal static class Xmltv
{
    internal sealed record Programme(long Start, long Stop, string Title, string Description);
    internal delegate void Block(bool programme, string attributes, string inner);

    private static readonly Regex Title = new("<title[^>]*>(.*?)</title>", RegexOptions.Singleline),
        Description = new("<desc[^>]*>(.*?)</desc>", RegexOptions.Singleline),
        DisplayName = new("<display-name[^>]*>(.*?)</display-name>", RegexOptions.Singleline),
        CData = new(@"<!\[CDATA\[(.*?)\]\]>", RegexOptions.Singleline),
        Entity = new("&(amp|lt|gt|quot|apos|#(\\d{1,7})|#x([0-9a-fA-F]{1,6}));"),
        Country = new(@"^\s*[a-z]{2,3}\s*[-|:]\s+"),
        Accents = new("[\u0300-\u036f]"),
        // ECMAScript: the page's own \b and \d (js/epg.js has the same function, and both must agree)
        Quality = new(@"\b(uhd|fhd|hd|sd|4k|hevc|h265|raw|backup|\d{3,4}p)\b", RegexOptions.ECMAScript),
        Rest = new("[^a-z0-9]+");

    internal static string? Attribute(string name, string s)
    {
        int a = s.IndexOf(name + "=\"", StringComparison.Ordinal);
        if (a < 0) return null;
        a += name.Length + 2;
        int b = s.IndexOf('"', a);
        return b < 0 ? null : s[a..b];
    }

    internal static string Text(string? s)
    {
        if (s == null) return "";
        if (s.Contains("<![CDATA[", StringComparison.Ordinal)) s = CData.Replace(s, "$1");
        if (!s.Contains('&')) return s.Trim();
        return Entity.Replace(s, m =>
        {
            if (m.Groups[2].Success) return Character(int.Parse(m.Groups[2].Value));
            if (m.Groups[3].Success) return Character(Convert.ToInt32(m.Groups[3].Value, 16));
            return m.Groups[1].Value switch { "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", _ => "'" };
        }).Trim();
    }
    private static string Character(int c) => Rune.IsValid(c) ? new Rune(c).ToString() : "";

    private static string First(Regex r, string s) => Text(r.Match(s) is { Success: true } m ? m.Groups[1].Value : null);
    internal static string FirstName(string inner) => First(DisplayName, inner);
    internal static IEnumerable<string> Names(string inner) => DisplayName.Matches(inner).Select(m => Text(m.Groups[1].Value));

    /// <summary>"20261112183000 +0100" in milliseconds, 0 when it is not a time. Without an offset it is UTC.</summary>
    internal static long Time(string? s)
    {
        if (s == null) return 0;
        int i = 0;
        while (i < s.Length && s[i] <= ' ') i++;
        bool Digits(int at, int n)
        {
            if (at + n > s.Length) return false;
            for (int k = at; k < at + n; k++) if (s[k] is < '0' or > '9') return false;
            return true;
        }
        int Number(int at, int n) { int v = 0; for (int k = at; k < at + n; k++) v = v * 10 + (s[k] - '0'); return v; }
        if (!Digits(i, 12)) return 0;
        int year = Number(i, 4), month = Number(i + 4, 2), p = i + 12, sec = 0;
        if (year < 1 || month < 1) return 0;
        if (Digits(p, 2)) { sec = Number(p, 2); p += 2; }
        // A 13th month or a 32nd day rolls over, as on the other devices
        long t = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(month - 1).AddDays(Number(i + 6, 2) - 1).ToUnixTimeMilliseconds()
            + ((Number(i + 8, 2) * 60L + Number(i + 10, 2)) * 60L + sec) * 1000L;
        while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
        if (p < s.Length && s[p] is '+' or '-' && Digits(p + 1, 4))
            t -= (s[p] == '-' ? -1 : 1) * (Number(p + 1, 2) * 60L + Number(p + 3, 2)) * 60000L;
        return t;
    }

    /// <summary>A name reduced to letters and digits, without accents, country or quality ("France 2 HD" is "france2").</summary>
    internal static string Compact(string? s)
    {
        s = Accents.Replace((s ?? "").ToLowerInvariant().Normalize(NormalizationForm.FormD), "");
        return Rest.Replace(Quality.Replace(Country.Replace(s, "", 1), " ").Replace("+", "plus"), "");
    }

    /// <summary>Every whole channel and programme goes to each. Returns where the last one ended.</summary>
    internal static int Scan(string s, Block each)
    {
        int last = 0, i = 0;
        while (true)
        {
            int lt = s.IndexOf('<', i);
            if (lt < 0) break;
            bool programme = string.CompareOrdinal(s, lt + 1, "programme", 0, 9) == 0;
            if (!programme && string.CompareOrdinal(s, lt + 1, "channel", 0, 7) != 0) { i = lt + 1; continue; }
            int after = lt + 1 + (programme ? 9 : 7);
            if (after >= s.Length) break;                                      // the name is cut: the rest is still to come
            if (char.IsLetterOrDigit(s[after]) || s[after] == '_') { i = lt + 1; continue; }
            int gt = s.IndexOf('>', after);
            if (gt < 0) break;
            string close = programme ? "</programme>" : "</channel>";
            int end = s.IndexOf(close, gt + 1, StringComparison.Ordinal);
            if (end < 0) { i = lt + 1; continue; }                             // not closed yet: the blocks after it still count
            each(programme, s[after..gt], s[(gt + 1)..end]);
            i = last = end + close.Length;
        }
        return last;
    }

    /// <summary>The programme when any of it is between the two times.</summary>
    internal static Programme? Read(string attributes, string inner, long from, long to, bool describe)
    {
        long start = Time(Attribute("start", attributes)), stop = Time(Attribute("stop", attributes));
        if (start == 0 || stop < from || start > to) return null;
        string d = describe ? First(Description, inner) : "";
        return new(start, stop, First(Title, inner), d.Length > 320 ? d[..(char.IsHighSurrogate(d[319]) ? 319 : 320)] : d);
    }
}

internal sealed partial class HelperServer
{
    private const long Hour = 3600_000L, GuideFreshMs = 3 * Hour;
    private const long MaxGuideChars = 4_000_000_000L;
    private const int MaxGuides = 4, MaxProgrammes = 1_500_000, MaxDescribed = 700_000;

    private sealed class Guide
    {
        public long At, Used;
        public int Count;
        public readonly Dictionary<string, List<Xmltv.Programme>> Channels = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Names = new(StringComparer.Ordinal);
    }

    private readonly object _guideLock = new();
    private readonly Dictionary<string, Guide> _guides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SharedLoad<Guide>> _guideLoads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _guideAgents = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private async Task Epg(Request r)
    {
        using var doc = JsonDocument.Parse(r.Body);
        var b = doc.RootElement;
        if (GuideUrl(b) is not { } url) { await r.Json(400, "{\"error\":\"bad request\"}"); return; }
        var guide = await LoadGuide(url, r.Gone);
        long now = Clock(), from = Number(b, "from", now - 3 * Hour), to = Number(b, "to", now + 24 * Hour);
        IEnumerable<string> ids = Strings(b, "ids") ?? (IEnumerable<string>)guide.Channels.Keys;
        var chans = new Dictionary<string, object[][]>();
        foreach (string id in ids)
            if (guide.Channels.TryGetValue(id, out var list))
                chans[id] = Listed(list.Where(p => p.Stop > from && p.Start < to));
        bool names = b.TryGetProperty("names", out var n) && n.ValueKind == JsonValueKind.True;
        await r.Json(200, JsonSerializer.Serialize(new { chans, names = names ? guide.Names : new(), total = guide.Count }, Plain));
    }

    private async Task EpgMatch(Request r)
    {
        using var doc = JsonDocument.Parse(r.Body);
        var b = doc.RootElement;
        if (GuideUrl(b) is not { } url || Strings(b, "names") is not { } asked) { await r.Json(400, "{\"error\":\"bad request\"}"); return; }
        long now = Clock(), from = Number(b, "from", now - 4 * Hour), to = Number(b, "to", now + 26 * Hour);
        var want = asked.ToHashSet(StringComparer.Ordinal);
        var keysOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var found = new Dictionary<string, List<Xmltv.Programme>>();
        int count = 0;
        await ReadGuide(url, 180_000, (programme, attributes, inner) =>
        {
            if (!programme)
            {
                string id = Xmltv.Text(Xmltv.Attribute("id", attributes));
                if (id.Length == 0) return;
                // A channel asked for by its guide id, then by each of its names. The first channel with a name has it.
                foreach (string key in Xmltv.Names(inner).Select(Xmltv.Compact).Prepend("#id:" + id.ToLowerInvariant()))
                {
                    if (key.Length == 0 || !want.Remove(key)) continue;
                    if (!keysOf.TryGetValue(id, out var mine)) keysOf[id] = mine = new();
                    mine.Add(key);
                }
                return;
            }
            if (count >= MaxProgrammes || !keysOf.TryGetValue(Xmltv.Text(Xmltv.Attribute("channel", attributes)), out var keys)) return;
            if (Xmltv.Read(attributes, inner, from, to, count < MaxDescribed) is not { } p) return;
            foreach (string key in keys)
            {
                if (!found.TryGetValue(key, out var list)) found[key] = list = new();
                list.Add(p);
            }
            count++;
        }, r.Gone);
        await r.Json(200, JsonSerializer.Serialize(new { chans = found.ToDictionary(f => f.Key, f => Listed(f.Value.OrderBy(p => p.Start))) }, Plain));
    }

    private static object[][] Listed(IEnumerable<Xmltv.Programme> list)
        => list.Select(p => new object[] { p.Start, p.Stop, p.Title, p.Description }).ToArray();

    private string? GuideUrl(JsonElement b)
    {
        string? url = b.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (!WebUrl(url)) return null;
        // The player's name that this server lets in, when the page has learned one
        if (b.TryGetProperty("ua", out var ua) && ua.ValueKind == JsonValueKind.String && ua.GetString() is { Length: > 0 and < 200 } agent) _guideAgents[url!] = agent;
        return url;
    }
    private static long Number(JsonElement b, string name, long otherwise)
        => b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : otherwise;
    private static List<string>? Strings(JsonElement b, string name)
        => b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : null;

    private async Task<Guide> LoadGuide(string url, CancellationToken gone)
    {
        Task<Guide>? loading;
        lock (_guideLock)
        {
            long now = Clock();
            if (_guides.TryGetValue(url, out var kept) && now - kept.At is >= 0 and < GuideFreshMs) { kept.Used = now; return kept; }
            _guides.Remove(url);
            if (!_guideLoads.TryGetValue(url, out var load) || !load.TryJoin(gone, out loading))
            {
                SharedLoad<Guide>? mine = null;
                _guideLoads[url] = mine = new(async stop =>
                {
                    try
                    {
                        var g = await FetchGuide(url, stop);
                        lock (_guideLock)
                        {
                            while (_guides.Count >= MaxGuides) _guides.Remove(_guides.MinBy(x => x.Value.Used).Key);
                            _guides[url] = g;
                        }
                        return g;
                    }
                    finally { lock (_guideLock) if (_guideLoads.TryGetValue(url, out var l) && l == mine) _guideLoads.Remove(url); }
                });
                mine.TryJoin(gone, out loading);
            }
        }
        return await loading;
    }

    private async Task<Guide> FetchGuide(string url, CancellationToken stop)
    {
        var g = new Guide();
        long now = Clock(), from = now - 6 * Hour, to = now + 72 * Hour;
        await ReadGuide(url, 240_000, (programme, attributes, inner) =>
        {
            if (!programme)
            {
                if (Xmltv.Attribute("id", attributes) is { } id) g.Names[Xmltv.Text(id)] = Xmltv.FirstName(inner);
                return;
            }
            string channel = Xmltv.Text(Xmltv.Attribute("channel", attributes));
            if (channel.Length == 0 || g.Count >= MaxProgrammes || Xmltv.Read(attributes, inner, from, to, g.Count < MaxDescribed) is not { } p) return;
            if (!g.Channels.TryGetValue(channel, out var list)) g.Channels[channel] = list = new();
            list.Add(p);
            g.Count++;
        }, stop);
        foreach (string id in g.Channels.Keys.ToList()) g.Channels[id] = g.Channels[id].OrderBy(p => p.Start).ToList();
        g.At = g.Used = Clock();
        return g;
    }

    private async Task ReadGuide(string url, int timeoutMs, Xmltv.Block each, CancellationToken gone)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(gone, _cts.Token);
        limit.CancelAfter(timeoutMs);
        _guideAgents.TryGetValue(url, out string? agent);
        var got = await Ask(url, agent, limit.Token);
        if ((int)got.StatusCode is 401 or 403 && agent == null)
        {
            got.Dispose();
            got = await Ask(url, VlcAgent, limit.Token);
            if (got.IsSuccessStatusCode) _guideAgents[url] = VlcAgent;
        }
        using (got)
        {
            NeedOk(got);
            await using var s = await Opened(await got.Content.ReadAsStreamAsync(limit.Token), limit.Token);
            using var reader = new StreamReader(s, Encoding.UTF8);
            var text = new StringBuilder();
            char[] buf = new char[131072];
            long total = 0;
            for (int n; (n = await reader.ReadAsync(buf, limit.Token)) > 0;)
            {
                if ((total += n) > MaxGuideChars) throw new ProviderException("too big");
                text.Append(buf, 0, n);
                if (text.Length < 262144) continue;
                text.Remove(0, Xmltv.Scan(text.ToString(), each));
                if (text.Length > 4_000_000) text.Remove(0, text.Length - 200_000);        // a broken file never grows without end
            }
            Xmltv.Scan(text.ToString(), each);
        }
    }
}
