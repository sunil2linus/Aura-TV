using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace AuraTV;

/// <summary>
/// HTTP helper on port 8765..8769 mirroring Android's Helper.java (loopback proxy + LAN QR phone setup).
/// Uses raw TcpListener (no Windows HTTP.SYS / URLACL dependency).
/// </summary>
internal sealed class HelperServer : IDisposable
{
    private static readonly int[] Ports = [8765, 8766, 8767, 8768, 8769];
    private const long SessionTtlMs = 15L * 60L * 1000L;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _relayHeaders = new();
    private readonly object _sessionLock = new();
    private string? _sessionToken;
    private long _sessionAtMs;
    private int _wrongCodes;
    private readonly List<string> _pendingItems = new();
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
            if (TryBind(IPAddress.Any, port) || TryBind(IPAddress.Loopback, port))
                break;
        }
        if (_listener == null) return;
        _cts = new CancellationTokenSource();
        Task.Run(() => AcceptLoop(_cts.Token));
    }

    private bool TryBind(IPAddress addr, int port)
    {
        try
        {
            var l = new TcpListener(addr, port);
            l.ExclusiveAddressUse = true;
            l.Start(64);
            _listener = l;
            BoundPort = port;
            return true;
        }
        catch { return false; }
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

                // Public QR phone setup page & submit endpoint (authenticated via one-time session code k)
                if (path == "/" || path == "/index.html")
                {
                    string? k = q["k"];
                    bool ok = SessionOk(k);
                    if (!string.IsNullOrEmpty(k) && !ok) NoteWrongCode();
                    byte[] html = Encoding.UTF8.GetBytes(BuildPhonePageHtml(ok ? k : null));
                    await WriteResponse(stream, 200, "text/html; charset=utf-8", html);
                    return;
                }

                if (path == "/submit" && method == "POST")
                {
                    await HandlePhoneSubmit(body, stream);
                    return;
                }

                if (!path.StartsWith("/px/f/", StringComparison.Ordinal)
                    && headers.TryGetValue("X-Aura-Token", out string? tok)
                    && !string.IsNullOrEmpty(tok) && tok != Token)
                {
                    await WriteJson(stream, 403, "{\"error\":\"forbidden\"}");
                    return;
                }

                if (path == "/session" && method == "POST")
                {
                    string newTok = NewSessionToken();
                    var urls = LanAddresses().Select(ip => $"http://{ip}:{BoundPort}/?k={newTok}").ToList();
                    if (urls.Count == 0) urls.Add($"http://127.0.0.1:{BoundPort}/?k={newTok}");
                    lock (_sessionLock)
                    {
                        _sessionToken = newTok;
                        _sessionAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        _wrongCodes = 0;
                        _pendingItems.Clear();
                    }
                    await WriteJson(stream, 200, JsonSerializer.Serialize(new { token = newTok, urls }));
                    return;
                }

                if (path == "/session/close")
                {
                    string? k = q["k"];
                    lock (_sessionLock)
                    {
                        if (string.IsNullOrEmpty(k) || k == _sessionToken)
                        {
                            _sessionToken = null;
                            _pendingItems.Clear();
                        }
                    }
                    await WriteJson(stream, 200, "{\"ok\":1}");
                    return;
                }

                if (path == "/pending")
                {
                    if (!SessionOk(q["k"]))
                    {
                        await WriteJson(stream, 200, "{\"items\":[],\"expired\":true}");
                        return;
                    }
                    string itemsArr;
                    lock (_sessionLock)
                    {
                        itemsArr = "[" + string.Join(",", _pendingItems) + "]";
                        _pendingItems.Clear();
                    }
                    await WriteJson(stream, 200, "{\"items\":" + itemsArr + "}");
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

    private bool SessionOk(string? k)
    {
        if (string.IsNullOrWhiteSpace(k)) return false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sessionLock)
        {
            if (_sessionToken == null || now - _sessionAtMs >= SessionTtlMs) return false;
            return string.Equals(k.Trim(), _sessionToken, StringComparison.Ordinal);
        }
    }

    private void NoteWrongCode()
    {
        lock (_sessionLock)
        {
            if (++_wrongCodes >= 20) { _sessionToken = null; _pendingItems.Clear(); }
        }
    }

    private static string NewSessionToken()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        byte[] rnd = RandomNumberGenerator.GetBytes(8);
        char[] outChars = new char[8];
        for (int i = 0; i < 8; i++) outChars[i] = chars[rnd[i] % chars.Length];
        return new string(outChars);
    }

    private static List<string> LanAddresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (!ip.StartsWith("127.") && !ip.StartsWith("169.254.") && !list.Contains(ip))
                        list.Add(ip);
                }
            }
        }
        catch { }
        return list;
    }

    private async Task HandlePhoneSubmit(string body, NetworkStream stream)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string k = root.TryGetProperty("k", out var kp) ? (kp.GetString() ?? "") : "";
            if (!SessionOk(k)) { NoteWrongCode(); await WriteJson(stream, 403, "{\"ok\":0}"); return; }

            var item = new Dictionary<string, object>();
            string[] fields = ["type", "name", "epg", "server", "user", "pass", "url", "portal", "mac", "sn", "id1", "id2", "tmdb", "rdKey", "tbKey", "subdlKey", "ssKey"];
            foreach (string f in fields)
            {
                if (root.TryGetProperty(f, out var vp) && vp.ValueKind == JsonValueKind.String)
                {
                    string v = (vp.GetString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(v)) item[f] = v;
                }
            }
            string jsonItem = JsonSerializer.Serialize(item);
            lock (_sessionLock) _pendingItems.Add(jsonItem);
            await WriteJson(stream, 200, "{\"ok\":1}");
        }
        catch
        {
            await WriteJson(stream, 400, "{\"ok\":0}");
        }
    }

    private static string BuildPhonePageHtml(string? token)
    {
        const string css =
            "*{box-sizing:border-box;margin:0;padding:0}body{font:17px -apple-system,BlinkMacSystemFont,'SF Pro Text',Roboto,sans-serif;background:#000;color:#fff;" +
            "min-height:100vh;background:radial-gradient(120% 70% at 20% 0%,#1d2639 0%,#0b0d13 55%,#000 100%);padding:28px 20px 60px}" +
            "h1{font-size:34px;font-weight:700;letter-spacing:-.5px;margin:18px 0 6px}h1 span{color:rgba(255,255,255,.6);font-weight:400}" +
            "p.sub{color:rgba(255,255,255,.62);margin-bottom:26px;line-height:1.4}" +
            ".seg{display:flex;background:rgba(118,118,128,.24);border-radius:12px;padding:3px;margin-bottom:22px}.seg button{flex:1;border:0;background:none;color:#fff;font:600 15px inherit;padding:10px 2px;border-radius:9px}" +
            ".seg button.on{background:rgba(255,255,255,.9);color:#000}.card{background:rgba(255,255,255,.08);border-radius:16px;overflow:hidden;margin-bottom:14px;box-shadow:inset 0 1px 0 rgba(255,255,255,.12)}" +
            "label{display:block;padding:12px 16px 6px;font-size:13px;font-weight:600;color:rgba(255,255,255,.72);text-transform:uppercase;letter-spacing:.6px}" +
            "input{display:block;width:calc(100% - 28px);margin:0 14px 14px;border:1.5px solid rgba(255,255,255,.32);border-radius:11px;background:rgba(0,0,0,.48);color:#fff;font:17px inherit;padding:12px 14px;outline:none;caret-color:#38a0ff;-webkit-appearance:none;appearance:none}" +
            "input:focus{border-color:#38a0ff;background:rgba(0,0,0,.72);box-shadow:0 0 0 3px rgba(10,132,255,.3)}input::placeholder{color:rgba(255,255,255,.42)}" +
            ".row{border-top:1px solid rgba(255,255,255,.08)}.hint{font-size:14px;color:rgba(255,255,255,.5);margin:2px 4px 22px;line-height:1.4}" +
            "button.go{width:100%;border:0;border-radius:14px;background:#fff;color:#000;font:600 18px inherit;padding:16px;margin-top:8px}button.go:disabled{opacity:.5}" +
            ".msg{margin-top:16px;text-align:center;color:#ff6961}.done{text-align:center;padding-top:60px}.done .big{font-size:80px}.done h2{font-size:28px;margin:16px 0 8px}" +
            ".done p{color:rgba(255,255,255,.65)}.hide{display:none}.pw{display:flex;align-items:center;gap:8px;padding:0 14px 14px}.pw input{flex:1;width:auto;margin:0}" +
            ".pw button{flex:none;border:1.5px solid rgba(255,255,255,.22);border-radius:10px;background:rgba(255,255,255,.08);color:#38a0ff;font:600 14px inherit;padding:11px 14px}";

        if (string.IsNullOrEmpty(token))
            return $"<!doctype html><html><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Aura TV</title><style>{css}</style></head><body><div class=done><div class=big>&#8987;</div><h2>This code has expired</h2><p>On Aura TV, open Settings &rsaquo; From Your Phone, then scan the new code.</p></div></body></html>";

        string tokJson = JsonSerializer.Serialize(token);
        return $$$"""
            <!doctype html><html><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Aura TV</title><style>{{{css}}}</style></head><body>
            <div id=form><h1>Aura <span>TV</span></h1><p class=sub id=subtxt>Send your playlist to Aura TV over your local Wi-Fi.</p>
            <div id=iptvWrap>
            <div class=seg><button id=bx class=on type=button>Xtream</button><button id=bm type=button>M3U</button><button id=bs type=button>Stalker</button><button id=bj type=button>Jellyfin</button><button id=bp type=button>Plex</button></div>
            <div id=fx><div class=card><label>Server</label><input id=server inputmode=url autocapitalize=off autocorrect=off placeholder='http://example.com:8080'>
            <div class=row><label>Username</label><input id=user autocapitalize=off autocorrect=off placeholder='Username'></div>
            <div class=row><label>Password</label><div class=pw><input id=pass type=password autocapitalize=off autocorrect=off placeholder='Password'><button type=button onclick="var p=document.getElementById('pass');p.type=p.type=='password'?'text':'password';this.textContent=p.type=='password'?'Show':'Hide'">Show</button></div></div></div>
            <p class=hint>The three details your provider gave you. A get.php link pasted in Server works too.</p></div>
            <div id=fm class=hide><div class=card><label>Playlist address (M3U)</label><input id=url inputmode=url autocapitalize=off autocorrect=off placeholder='http://…/playlist.m3u'></div><p class=hint>Paste the link of your M3U playlist.</p></div>
            <div id=fs class=hide><div class=card><label>Portal address</label><input id=portal inputmode=url autocapitalize=off autocorrect=off placeholder='http://example.com:8080/c/'>
            <div class=row><label>MAC address</label><input id=mac autocapitalize=characters autocorrect=off placeholder='00:1A:79:12:34:56'></div>
            <div class=row><label>Serial number (optional)</label><input id=sn autocapitalize=characters autocorrect=off placeholder='Optional'></div>
            <div class=row><label>Device ID 1 (optional)</label><input id=id1 autocapitalize=characters autocorrect=off placeholder='Optional'></div>
            <div class=row><label>Device ID 2 (optional)</label><input id=id2 autocapitalize=characters autocorrect=off placeholder='Optional'></div></div></div>
            <div id=fj class=hide><div class=card><label>Server</label><input id=jserver inputmode=url autocapitalize=off autocorrect=off placeholder='http://192.168.1.20:8096'>
            <div class=row><label>Username</label><input id=juser autocapitalize=off autocorrect=off placeholder='Username'></div>
            <div class=row><label>Password</label><div class=pw><input id=jpass type=password autocapitalize=off autocorrect=off placeholder='Password'><button type=button onclick="var p=document.getElementById('jpass');p.type=p.type=='password'?'text':'password';this.textContent=p.type=='password'?'Show':'Hide'">Show</button></div></div></div></div>
            <div id=fp class=hide><p class=hint>Plex links with a code shown on Aura TV.</p></div>
            <div class=card id=fe><label>Name (optional)</label><input id=name placeholder='My TV'>
            <div class=row id=fepg><label>TV guide address, XMLTV (optional)</label><input id=epg inputmode=url autocapitalize=off autocorrect=off placeholder='http://…/epg.xml'></div></div>
            </div>
            <div id=keysWrap class=hide>
            <div class=card id=debridCard><label>Real-Debrid API key</label><input id=rdKey autocapitalize=off autocorrect=off spellcheck=false placeholder='Paste Real-Debrid API token'>
            <div class=row><label>TorBox API key</label><input id=tbKey autocapitalize=off autocorrect=off spellcheck=false placeholder='Paste TorBox API key'></div></div>
            <div class=card id=tmdbCard><label>TMDB key (optional)</label><input id=tmdb autocapitalize=off autocorrect=off spellcheck=false placeholder='Paste TMDB API key'></div>
            <div class='card hide' id=subsCard><label>SubDL API key</label><input id=subdlKey autocapitalize=off autocorrect=off spellcheck=false placeholder='Paste SubDL API key'>
            <div class=row><label>SubSource API key</label><input id=ssKey autocapitalize=off autocorrect=off spellcheck=false placeholder='Paste SubSource API key'></div></div>
            </div>
            <button class=go id=go type=button>Send to the screen</button><div class=msg id=msg></div></div>
            <div id=done class='done hide'><div class=big>&#10003;</div><h2>Sent!</h2><p id=donep>Look at your screen: Aura TV is applying your settings.</p></div>
            <script>
            var K={{{tokJson}}},mode='xtream',pm=((location.search.match(/[?&]mode=([a-z]+)/i)||[])[1]||'').toLowerCase();
            function $(i){return document.getElementById(i)}
            if(/^(debrid|rd|tb|tmdb|subs)$/.test(pm)){$('iptvWrap').className='hide';$('keysWrap').className='';
            if(pm=='debrid'||pm=='rd'||pm=='tb'){$('tmdbCard').className='card hide';}
            else if(pm=='tmdb'){$('debridCard').className='card hide';}
            else if(pm=='subs'){$('debridCard').className='card hide';$('tmdbCard').className='card hide';$('subsCard').className='card';}}
            var M={xtream:['bx','fx'],m3u:['bm','fm'],stalker:['bs','fs'],jellyfin:['bj','fj'],plex:['bp','fp']};
            function sw(m){mode=m;for(var k in M){$(M[k][0]).className=k==m?'on':'';$(M[k][1]).className=k==m?'':'hide'}$('fe').className=m=='plex'?'card hide':'card';$('fepg').className=m=='jellyfin'?'row hide':'row';}
            $('bx').onclick=function(){sw('xtream')};$('bm').onclick=function(){sw('m3u')};$('bs').onclick=function(){sw('stalker')};$('bj').onclick=function(){sw('jellyfin')};$('bp').onclick=function(){sw('plex')};
            $('go').onclick=function(){var b={k:K,type:mode,name:$('name').value,epg:$('epg').value};
            if(pm=='tmdb'){b.type='key';b.tmdb=$('tmdb').value.trim();}
            else if(pm=='debrid'||pm=='rd'||pm=='tb'){b.type='key';b.rdKey=$('rdKey').value.trim();b.tbKey=$('tbKey').value.trim();}
            else if(pm=='subs'){b.type='key';b.subdlKey=$('subdlKey').value.trim();b.ssKey=$('ssKey').value.trim();}
            else if(mode=='xtream'){b.server=$('server').value;b.user=$('user').value;b.pass=$('pass').value;if(!b.server||(!/get\.php/i.test(b.server)&&(!b.user||!b.pass))){$('msg').textContent='Fill in the server, username and password.';return}}
            else if(mode=='stalker'){b.portal=$('portal').value;b.mac=$('mac').value;b.sn=$('sn').value.trim();b.id1=$('id1').value.trim();b.id2=$('id2').value.trim();}
            else if(mode=='jellyfin'){b.server=$('jserver').value;b.user=$('juser').value;b.pass=$('jpass').value;b.epg='';}
            else if(mode=='m3u'){b.url=$('url').value;if(!b.url){$('msg').textContent='Paste the playlist link.';return}}
            $('go').disabled=true;$('msg').textContent='';var x=new XMLHttpRequest();x.open('POST','/submit');x.setRequestHeader('Content-Type','application/json');
            x.onload=function(){if(x.status==200){$('form').className='hide';$('done').className='done';}else{$('go').disabled=false;$('msg').textContent=x.status==403?'This code has expired.':'Could not reach Aura TV.';}};
            x.onerror=function(){$('go').disabled=false;$('msg').textContent='Could not reach Aura TV.';};x.send(JSON.stringify(b));};
            </script></body></html>
            """;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _http.Dispose(); } catch { }
    }
}
