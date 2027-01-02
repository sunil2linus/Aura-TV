using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>/subs/get: one subtitle file as text, as in Android's Helper.java. Its words, styles and times are not touched.</summary>
internal sealed partial class HelperServer
{
    private const int MaxSubDownload = 20_000_000, MaxSubText = 8_000_000, MaxZipEntries = 2000;
    /// <summary>The only place that SubSource's key is sent to.</summary>
    internal Uri SubSource = new("https://api.subsource.net/");

    private async Task SubsGet(Request r)
    {
        string? url = r.Query["u"], key = r.Query["key"];
        if (!WebUrl(url)) { await r.Json(400, "{\"error\":\"bad address\"}"); return; }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(r.Gone);
        limit.CancelAfter(25_000);
        byte[] data = await DownloadSubtitle(new Uri(url!), key, limit.Token);
        string text = ReadSubtitle(data, r.Query["ep"]);
        await WriteResponse(r, 200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
    }

    private async Task<byte[]> DownloadSubtitle(Uri at, string? key, CancellationToken stop)
    {
        for (int hop = 0; hop < 6; hop++)
        {
            using var m = new HttpRequestMessage(HttpMethod.Get, at);
            m.Headers.TryAddWithoutValidation("User-Agent", "AuraTV/1.5 (Windows)");
            // Redirects are followed here, so that the key never goes along to another server.
            if (!string.IsNullOrEmpty(key) && key.Length < 400 && at.Scheme == SubSource.Scheme && at.Authority.Equals(SubSource.Authority, StringComparison.OrdinalIgnoreCase))
                m.Headers.TryAddWithoutValidation("X-API-Key", key);
            using var got = await _noRedirect.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, stop);
            if ((int)got.StatusCode is 301 or 302 or 303 or 307 or 308 && got.Headers.Location is { } to)
            {
                at = new Uri(at, to);
                if (at.Scheme is not ("http" or "https")) throw new ProviderException("bad redirect");
                continue;
            }
            NeedOk(got);
            await using var s = await got.Content.ReadAsStreamAsync(stop);
            return await ReadUpTo(s, MaxSubDownload, stop);
        }
        throw new ProviderException("too many redirects");
    }

    internal static string ReadSubtitle(byte[] data, string? episode)
    {
        if (data.Length > 2 && data[0] == 0x1F && data[1] == 0x8B)
        {
            using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            data = Extract(gz) ?? throw new ProviderException("too big");
        }
        else if (data.AsSpan().StartsWith("PK\x03\x04"u8)) data = FromZip(data, episode);
        string text = Decode(data);
        // A RAR archive, a picture, a damaged file: text has no such character
        if (text.Contains('\0') || data.AsSpan().StartsWith("Rar!"u8)) throw new InvalidDataException();
        return text;
    }

    /// <summary>Null when it is more than a subtitle file can be.</summary>
    private static byte[]? Extract(Stream s)
    {
        using var all = new MemoryStream();
        byte[] buf = new byte[65536];
        for (int n; (n = s.Read(buf)) > 0;)
        {
            if (all.Length + n > MaxSubText) return null;
            all.Write(buf, 0, n);
        }
        return all.ToArray();
    }

    private static byte[] FromZip(byte[] data, string? episode)
    {
        var want = Regex.Match(episode ?? "", @"^s(\d{1,4})e(\d{1,5})$", RegexOptions.IgnoreCase);
        var ofEpisode = want.Success
            ? new Regex($@"s0*{int.Parse(want.Groups[1].Value)}\W?e0*{int.Parse(want.Groups[2].Value)}(?!\d)", RegexOptions.IgnoreCase) : null;
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxZipEntries) throw new InvalidDataException();
        static bool Srt(ZipArchiveEntry e) => e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase);
        // The episode's own file first, .srt before the others, then the longest
        var files = zip.Entries
            .Where(e => Regex.IsMatch(e.Name, @"\.(srt|vtt|sub|ass|ssa)$", RegexOptions.IgnoreCase) && !e.FullName.StartsWith("__MACOSX"))
            .OrderByDescending(e => ofEpisode?.IsMatch(e.FullName) == true).ThenByDescending(Srt).ThenByDescending(e => e.Length);
        foreach (var e in files)
        {
            using var s = e.Open();
            // The length written in the archive is not trusted: counted while it is read
            if (Extract(s) is { Length: > 0 } text) return text;
        }
        throw new ProviderException("no subtitle in the zip");
    }

    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly Lazy<Encoding> Western = new(() => CodePagesEncodingProvider.Instance.GetEncoding(1252)!);

    /// <summary>The mark at the start decides, then UTF-8 when every byte of it is, else Windows-1252.</summary>
    internal static string Decode(byte[] b)
    {
        if (b.AsSpan().StartsWith((byte[])[0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        try { return Utf8Strict.GetString(b); }
        catch (DecoderFallbackException) { return Western.Value.GetString(b); }
    }
}
