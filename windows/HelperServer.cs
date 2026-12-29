using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace AuraTV;

/// <summary>
/// Loopback HTTP helper on 127.0.0.1:8765..8769 mirroring Android's Helper.java.
/// Uses raw TcpListener (no Windows HTTP.SYS / URLACL dependency).
/// </summary>
internal sealed class HelperServer : IDisposable
{
    private static readonly int[] Ports = [8765, 8766, 8767, 8768, 8769];
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _relayHeaders = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public string Token { get; }
    public int BoundPort { get; private set; }

    public HelperServer()
    {
        byte[] rnd = RandomNumberGenerator.GetBytes(16);
        Token = Convert.ToHexString(rnd).ToLowerInvariant();
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraTV/1.5 (Windows)");
    }

    public void Start()
    {
        if (_listener != null) return;
        foreach (int port in Ports)
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start(64);
                _listener = l;
                BoundPort = port;
                break;
            }
            catch { }
        }
        if (_listener == null) return;
        _cts = new CancellationTokenSource();
        Task.Run(() => AcceptLoop(_cts.Token));
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClient(client), ct);
            }
            catch { break; }
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            client.ReceiveTimeout = 30000;
            client.SendTimeout = 30000;
            await using var stream = client.GetStream();
            try
            {
                string? reqLine = await ReadLineAsync(stream);
                if (string.IsNullOrWhiteSpace(reqLine)) return;
                string[] parts = reqLine.Split(' ');
                if (parts.Length < 2) return;
                string method = parts[0];
                string target = parts[1];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    string? line = await ReadLineAsync(stream);
                    if (string.IsNullOrEmpty(line)) break;
                    int c = line.IndexOf(':');
                    if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
                }

                string body = "";
                if (headers.TryGetValue("Content-Length", out string? clStr) && int.TryParse(clStr, out int len) && len > 0 && len <= 5_000_000)
                {
                    byte[] buf = new byte[len];
                    int got = 0;
                    while (got < len)
                    {
                        int n = await stream.ReadAsync(buf.AsMemory(got, len - got));
                        if (n <= 0) break;
                        got += n;
                    }
                    body = Encoding.UTF8.GetString(buf, 0, got);
                }

                if (method == "OPTIONS")
                {
                    await WriteResponse(stream, 204, "text/plain", Array.Empty<byte>());
                    return;
                }

                if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(target, UriKind.Absolute, out var absUri))
                    target = absUri.PathAndQuery;

                int qi = target.IndexOf('?');
                string path = qi >= 0 ? target[..qi] : target;
                var q = HttpUtility.ParseQueryString(qi >= 0 ? target[(qi + 1)..] : "");

                if (path == "/ping")
                {
                    await WriteJson(stream, 200, "{\"ok\":1,\"v\":\"1.5.0\",\"platform\":\"windows\"}");
                    return;
                }

                if (!path.StartsWith("/px/f/", StringComparison.Ordinal)
                    && headers.TryGetValue("X-Aura-Token", out string? tok)
                    && !string.IsNullOrEmpty(tok) && tok != Token)
                {
                    await WriteJson(stream, 403, "{\"error\":\"forbidden\"}");
                    return;
                }

                if (path == "/fetch")
                {
                    string? url = q["u"];
                    if (string.IsNullOrWhiteSpace(url)) { await WriteJson(stream, 400, "{\"error\":\"missing u\"}"); return; }
                    await ProxySimple(url, null, stream);
                    return;
                }

                if (path == "/sget" && method == "POST")
                {
                    using var doc = JsonDocument.Parse(body);
                    string url = doc.RootElement.GetProperty("url").GetString() ?? "";
                    var hdrs = new Dictionary<string, string>();
                    if (doc.RootElement.TryGetProperty("headers", out var hp) && hp.ValueKind == JsonValueKind.Object)
                        foreach (var p in hp.EnumerateObject()) hdrs[p.Name] = p.Value.GetString() ?? "";
                    await ProxySimple(url, hdrs, stream);
                    return;
                }

                if (path == "/px/hd" && method == "POST")
                {
                    using var doc = JsonDocument.Parse(body);
                    string id = doc.RootElement.GetProperty("id").GetString() ?? "";
                    var hdrs = new Dictionary<string, string>();
                    if (doc.RootElement.TryGetProperty("headers", out var hp) && hp.ValueKind == JsonValueKind.Object)
                        foreach (var p in hp.EnumerateObject()) hdrs[p.Name] = p.Value.GetString() ?? "";
                    _relayHeaders[id] = hdrs;
                    await WriteJson(stream, 200, "{\"ok\":1}");
                    return;
                }

                if (path.StartsWith("/px/f/", StringComparison.Ordinal))
                {
                    string? url = q["u"];
                    if (string.IsNullOrWhiteSpace(url)) { await WriteJson(stream, 400, "{\"error\":\"missing u\"}"); return; }
                    _relayHeaders.TryGetValue(q["h"] ?? "", out var hdrs);
                    headers.TryGetValue("Range", out string? range);
                    await StreamRelay(url, hdrs, range, stream);
                    return;
                }

                if (path.StartsWith("/hls/best/", StringComparison.Ordinal))
                {
                    string? url = q["u"];
                    if (string.IsNullOrWhiteSpace(url)) { await WriteJson(stream, 400, "{\"error\":\"missing u\"}"); return; }
                    await HlsBest(url, stream);
                    return;
                }

                if (path == "/subs/hash")
                {
                    string? url = q["u"];
                    if (string.IsNullOrWhiteSpace(url)) { await WriteJson(stream, 400, "{\"error\":\"missing u\"}"); return; }
                    await OpenSubtitlesHash(url, q["ua"], stream);
                    return;
                }

                if (path == "/subs/get")
                {
                    string? url = q["u"];
                    if (string.IsNullOrWhiteSpace(url)) { await WriteJson(stream, 400, "{\"error\":\"missing u\"}"); return; }
                    await SubsGet(url, q["ep"], stream);
                    return;
                }

                if (path == "/log" || path == "/shelf")
                {
                    await WriteJson(stream, 200, "{\"ok\":1}");
                    return;
                }

                await WriteJson(stream, 404, "{\"error\":\"not found\"}");
            }
            catch (Exception ex)
            {
                try { await WriteJson(stream, 502, JsonSerializer.Serialize(new { error = ex.Message })); } catch { }
            }
        }
    }

    private async Task ProxySimple(string url, Dictionary<string, string>? headers, NetworkStream outStream)
    {
        using var m = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) m.Headers.UserAgent.TryParseAdd(kv.Value);
                else m.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }
        using var upstream = await _http.SendAsync(m, HttpCompletionOption.ResponseHeadersRead);
        byte[] bytes = await upstream.Content.ReadAsByteArrayAsync();
        string ct = upstream.Content.Headers.ContentType?.ToString() ?? "text/plain; charset=utf-8";
        string? ra = upstream.Headers.RetryAfter?.ToString();
        await WriteResponse(outStream, (int)upstream.StatusCode, ct, bytes, ra);
    }

    private async Task StreamRelay(string url, Dictionary<string, string>? headers, string? range, NetworkStream outStream)
    {
        using var m = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(range)) m.Headers.TryAddWithoutValidation("Range", range);
        if (headers != null) foreach (var kv in headers) m.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        using var upstream = await _http.SendAsync(m, HttpCompletionOption.ResponseHeadersRead);
        string ct = upstream.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        long? cl = upstream.Content.Headers.ContentLength;
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {(int)upstream.StatusCode} OK\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append($"Content-Type: {ct}\r\n");
        if (cl.HasValue) sb.Append($"Content-Length: {cl.Value}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await outStream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        await using var s = await upstream.Content.ReadAsStreamAsync();
        await s.CopyToAsync(outStream);
    }

    private async Task HlsBest(string url, NetworkStream outStream)
    {
        string text = await _http.GetStringAsync(url);
        var lines = text.Split('\n');
        long bestBw = -1;
        string? bestInf = null, bestUri = null;
        var baseUri = new Uri(url);
        var audioLines = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            string l = lines[i].Trim();
            if (l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)) audioLines.Add(l);
            else if (l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) && i + 1 < lines.Length)
            {
                long bw = 0;
                var m = System.Text.RegularExpressions.Regex.Match(l, @"BANDWIDTH=(\d+)");
                if (m.Success) long.TryParse(m.Groups[1].Value, out bw);
                string next = lines[++i].Trim();
                if (!string.IsNullOrEmpty(next) && bw >= bestBw)
                {
                    bestBw = bw; bestInf = l; bestUri = new Uri(baseUri, next).ToString();
                }
            }
        }
        if (bestInf == null || bestUri == null)
        {
            await WriteResponse(outStream, 200, "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(text));
            return;
        }
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        foreach (string a in audioLines) sb.AppendLine(a);
        sb.AppendLine(bestInf);
        sb.AppendLine(bestUri);
        await WriteResponse(outStream, 200, "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private async Task OpenSubtitlesHash(string url, string? ua, NetworkStream outStream)
    {
        long t0 = Environment.TickCount64;
        using var headReq = new HttpRequestMessage(HttpMethod.Get, url);
        headReq.Headers.TryAddWithoutValidation("Range", "bytes=0-65535");
        if (!string.IsNullOrEmpty(ua)) headReq.Headers.UserAgent.TryParseAdd(ua);
        using var headRes = await _http.SendAsync(headReq);
        long size = headRes.Content.Headers.ContentRange?.Length ?? headRes.Content.Headers.ContentLength ?? 0;
        byte[] head = await headRes.Content.ReadAsByteArrayAsync();
        if (size < 65536 || head.Length < 65536) { await WriteJson(outStream, 422, "{\"error\":\"file too small\"}"); return; }

        using var tailReq = new HttpRequestMessage(HttpMethod.Get, url);
        tailReq.Headers.TryAddWithoutValidation("Range", $"bytes={size - 65536}-{size - 1}");
        if (!string.IsNullOrEmpty(ua)) tailReq.Headers.UserAgent.TryParseAdd(ua);
        using var tailRes = await _http.SendAsync(tailReq);
        byte[] tail = await tailRes.Content.ReadAsByteArrayAsync();
        if (tail.Length < 65536) { await WriteJson(outStream, 422, "{\"error\":\"tail range failed\"}"); return; }

        ulong hash = (ulong)size;
        for (int i = 0; i < 65536; i += 8) hash += BitConverter.ToUInt64(head, i);
        for (int i = 0; i < 65536; i += 8) hash += BitConverter.ToUInt64(tail, i);
        await WriteJson(outStream, 200, JsonSerializer.Serialize(new { hash = hash.ToString("x16"), size, ms = Environment.TickCount64 - t0 }));
    }

    private async Task SubsGet(string url, string? ep, NetworkStream outStream)
    {
        byte[] data = await _http.GetByteArrayAsync(url);
        if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
        {
            using var ms = new MemoryStream(data);
            using var gz = new GZipStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            await gz.CopyToAsync(outMs);
            data = outMs.ToArray();
        }
        else if (data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B)
        {
            using var ms = new MemoryStream(data);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrEmpty(ep) || e.Name.Contains(ep, StringComparison.OrdinalIgnoreCase)))
                     ?? zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                using var es = entry.Open();
                using var outMs = new MemoryStream();
                await es.CopyToAsync(outMs);
                data = outMs.ToArray();
            }
        }
        await WriteResponse(outStream, 200, "text/plain; charset=utf-8", data);
    }

    private static async Task<string?> ReadLineAsync(NetworkStream s)
    {
        var ms = new MemoryStream(128);
        byte[] b = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(b.AsMemory(0, 1));
            if (n <= 0) return ms.Length > 0 ? Encoding.ASCII.GetString(ms.ToArray()) : null;
            if (b[0] == '\n') break;
            if (b[0] != '\r') ms.WriteByte(b[0]);
            if (ms.Length > 16384) break;
        }
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static Task WriteJson(NetworkStream s, int code, string json)
        => WriteResponse(s, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));

    private static async Task WriteResponse(NetworkStream s, int code, string contentType, byte[] body, string? retryAfter = null)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} OK\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Private-Network: true\r\n");
        sb.Append("Access-Control-Allow-Headers: Content-Type, X-Aura-Token\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        if (!string.IsNullOrEmpty(retryAfter)) sb.Append($"Retry-After: {retryAfter}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (body.Length > 0) await s.WriteAsync(body);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _http.Dispose(); } catch { }
    }
}
