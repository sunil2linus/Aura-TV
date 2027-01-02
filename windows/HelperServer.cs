using System.IO;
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
/// Local HTTP helper, in two separate parts. The app's own operations listen on loopback only
/// (8765..8769) and need this process's token. The phone setup page listens on the home network, and
/// only while a setup code is on the screen. Raw TcpListener: no HTTP.SYS or URLACL dependency.
/// </summary>
internal sealed partial class HelperServer : IDisposable
{
    private static readonly int[] Ports = [8765, 8766, 8767, 8768, 8769];
    internal const long SessionTtlMs = 15L * 60L * 1000L;
    internal const int MaxWrongCodes = 10;
    private const int MaxAppBody = 5_000_000, MaxPhoneBody = 24_000, MaxHeaderBytes = 32_768;
    private const int ReadTimeoutMs = 15_000;
    private const string AppOrigin = "https://auratv.local";
    private const string TokenHeader = "X-Aura-Token";

    /// <summary>What the app may call. Anything that is not here does not exist.</summary>
    private sealed record Route(string Methods, bool NeedsToken, Func<HelperServer, Request, Task> Run, int MaxBody = MaxAppBody);
    private static readonly Dictionary<string, Route> AppRoutes = new(StringComparer.Ordinal)
    {
        // Finds the port. It answers the same to everybody and carries nothing else.
        ["/ping"] = new("GET", false, (_, r) => r.Json(200, "{\"ok\":1,\"v\":\"1.5.0\",\"platform\":\"windows\"}")),
        ["/session"] = new("POST", true, (h, r) => h.OpenSession(r)),
        ["/session/close"] = new("GET POST", true, (h, r) => h.CloseSession(r)),
        ["/pending"] = new("GET", true, (h, r) => h.Pending(r)),
        ["/fetch"] = new("GET", true, (h, r) => h.Fetch(r)),
        ["/sget"] = new("POST", true, (h, r) => h.FetchWithHeaders(r)),
        ["/subs/hash"] = new("GET", true, (h, r) => h.OpenSubtitlesHash(r)),
        ["/subs/get"] = new("GET", true, (h, r) => h.SubsGet(r)),
        ["/epg"] = new("POST", true, (h, r) => h.Epg(r)),
        ["/epg/match"] = new("POST", true, (h, r) => h.EpgMatch(r)),
        ["/imdb"] = new("POST", true, (h, r) => h.Ratings(r)),
        ["/edit/start"] = new("POST", true, (h, r) => h.EditStart(r), MaxEditBody),
        ["/edit/pending"] = new("GET", true, (h, r) => h.EditPending(r)),
        ["/edit/close"] = new("GET POST", true, (h, r) => h.EditClose(r)),
        ["/ts/start"] = new("POST", true, (h, r) => h.TimeshiftStart(r)),
        ["/ts/info"] = new("GET", true, (h, r) => h.TimeshiftInfo(r)),
        ["/ts/stop"] = new("GET POST", true, (h, r) => h.TimeshiftStop(r)),
        // The player cannot send the token. The recording's own id, 128 random bits, is the key to that recording only.
        ["/ts/stream.ts"] = new("GET", false, (h, r) => h.TimeshiftStream(r)),
        // A frame cannot send it either. The page is the same for everybody and holds only YouTube's public player.
        ["/yt"] = new("GET", false, (_, r) => WriteResponse(r, 200, "text/html; charset=utf-8", PageAsset("yt.html"))),
        ["/log"] = new("POST", true, (_, r) => r.Json(200, "{\"ok\":1}")),
        ["/shelf"] = new("POST", true, (_, r) => r.Json(200, "{\"ok\":1}")),
    };

    /// <summary>One request, read under limits. Header names that came twice are kept apart.</summary>
    private sealed class Request(Stream stream)
    {
        public readonly Stream Stream = stream;
        public readonly Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Repeated = new(StringComparer.OrdinalIgnoreCase);
        public string Method = "", Path = "", Body = "";
        public System.Collections.Specialized.NameValueCollection Query = new();
        public bool FromApp;
        /// <summary>Cancelled when the other side hangs up, or the helper closes: nothing is fetched for nobody.</summary>
        public CancellationToken Gone;
        public string? Header(string name) => !Repeated.Contains(name) && Headers.TryGetValue(name, out var v) ? v : null;
        public Task Json(int code, string json) => WriteResponse(this, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
    }

    /// <summary>One code for a phone: its page's own listeners, key and end. The setup page takes one answer.</summary>
    private sealed class Pairing
    {
        public bool Closed;
        public string Token = "";
        public byte[] Key = [];
        public long ExpiresAt;
        public int Wrong;
        public bool Submitted;
        public string? Item;
        public readonly List<TcpListener> Listeners = new();
        public readonly SemaphoreSlim Slots = new(16);
        public System.Threading.Timer? Expiry;
    }

    private readonly HttpClient _http;
    private readonly Func<List<IPAddress>> _lan;
    private readonly Func<long> _now;
    private readonly byte[] _tokenBytes;
    private readonly object _sessionLock = new();
    private readonly SemaphoreSlim _appSlots = new(64);
    private readonly CancellationTokenSource _cts = new();
    private Pairing? _pairing;
    private TcpListener? _listener;

    /// <summary>What the page may offer on this PC. An older program has no such list, so the page offers none of it.</summary>
    public const string Features = "epg,imdb,edit,ts,yt";

    public string Token { get; }
    public int BoundPort { get; private set; }
    /// <summary>Requests that reached an operation that needs the token (tests).</summary>
    internal int PrivilegedRuns;

    public HelperServer() : this(null, null) { }

    internal HelperServer(Func<List<IPAddress>>? lan, Func<long>? now)
    {
        _lan = lan ?? LanAddresses;
        _now = now ?? (() => Environment.TickCount64);
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _tokenBytes = Encoding.ASCII.GetBytes(Token);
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
        lock (_sessionLock)
        {
            if (_listener != null || _cts.IsCancellationRequested) return;
            foreach (int port in Ports)
            {
                if (Listen(IPAddress.Loopback, port) is not { } l) continue;
                _listener = l;
                BoundPort = port;
                _ = Task.Run(() => AcceptLoop(l, _appSlots, HandleApp));
                break;
            }
        }
    }

    private static TcpListener? Listen(IPAddress addr, int port)
    {
        try
        {
            var l = new TcpListener(addr, port) { ExclusiveAddressUse = true };
            l.Start(64);
            return l;
        }
        catch (SocketException) { return null; }
    }

    private async Task AcceptLoop(TcpListener listener, SemaphoreSlim slots, Func<TcpClient, Task> handle)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_cts.Token); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            catch { break; }          // closed
            if (!slots.Wait(0)) { client.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                try { using (client) await handle(client); }
                catch { }             // the other side left
                finally { slots.Release(); }
            });
        }
    }

    /* ---------- the app: loopback only ---------- */
    private async Task HandleApp(TcpClient client)
    {
        if (client.Client.RemoteEndPoint is not IPEndPoint peer || !IsLoopback(peer.Address)) return;
        await using var stream = client.GetStream();
        var r = new Request(stream) { FromApp = true };
        if (!await ReadRequest(r, MaxAppBody, path => AppRoutes.TryGetValue(path, out var known) ? known.MaxBody : MaxAppBody)) return;

        // A web page in any browser on this PC can reach loopback too: only the app's own page is answered.
        string? origin = r.Header("Origin");
        if (r.Repeated.Contains("Origin") || (origin != null && origin != AppOrigin)) { await r.Json(403, "{\"error\":\"forbidden\"}"); return; }
        if (r.Method == "OPTIONS") { await WriteResponse(r, 204, "text/plain", []); return; }

        AppRoutes.TryGetValue(r.Path, out var route);
        if (route is not { NeedsToken: false } && !TokenOk(r)) { await r.Json(403, "{\"error\":\"forbidden\"}"); return; }
        if (route == null) { await r.Json(404, "{\"error\":\"not found\"}"); return; }
        if (!route.Methods.Split(' ').Contains(r.Method)) { await r.Json(405, "{\"error\":\"method not allowed\"}"); return; }
        if (route.NeedsToken) Interlocked.Increment(ref PrivilegedRuns);
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        r.Gone = gone.Token;
        _ = HangUp(stream, gone);
        try { await route.Run(this, r); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { await r.Json(400, "{\"error\":\"bad request\"}"); }
        catch (ProviderException e) { await r.Json(502, JsonSerializer.Serialize(new { error = e.Message })); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            // Never the exception's own words: they can name the provider's address.
            string why = e is OperationCanceledException ? "timeout" : e is InvalidDataException ? "unreadable file" : "no answer";
            await r.Json(502, "{\"error\":\"" + why + "\"}");
        }
    }

    /// <summary>The app sends nothing after its request, so the next thing read is the end of the connection.</summary>
    private static async Task HangUp(Stream s, CancellationTokenSource gone)
    {
        try
        {
            byte[] one = new byte[1];
            while (await s.ReadAsync(one, gone.Token) > 0) { }
            gone.Cancel();
        }
        catch (ObjectDisposedException) { }                    // answered
        catch (OperationCanceledException) { }
        catch (IOException) { try { gone.Cancel(); } catch (ObjectDisposedException) { } }
    }

    internal static bool IsLoopback(IPAddress a) => IPAddress.IsLoopback(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a);

    private bool TokenOk(Request r)
        => r.Header(TokenHeader) is { Length: > 0 } t && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(t), _tokenBytes);

    private static async Task<bool> ReadRequest(Request r, int maxBody, Func<string, int>? perPath = null)
    {
        using var limit = new CancellationTokenSource(ReadTimeoutMs);
        try
        {
            int left = MaxHeaderBytes;
            string? line = await ReadLineAsync(r.Stream, left, limit.Token);
            string[] parts = (line ?? "").Split(' ');
            if (parts.Length < 2) return false;
            left -= line!.Length;
            r.Method = parts[0];
            string target = parts[1];
            if (!target.StartsWith('/')) { await r.Json(400, "{\"error\":\"bad request\"}"); return false; }
            int qi = target.IndexOf('?');
            r.Path = qi >= 0 ? target[..qi] : target;
            r.Query = HttpUtility.ParseQueryString(qi >= 0 ? target[(qi + 1)..] : "");
            while (true)
            {
                line = await ReadLineAsync(r.Stream, left, limit.Token);
                if (line == null) return false;
                if (line.Length == 0) break;
                left -= line.Length;
                int c = line.IndexOf(':');
                if (c > 0 && !r.Headers.TryAdd(line[..c].Trim(), line[(c + 1)..].Trim())) r.Repeated.Add(line[..c].Trim());
            }
            if (r.Headers.ContainsKey("Transfer-Encoding") || r.Repeated.Contains("Content-Length"))
            { await r.Json(400, "{\"error\":\"bad request\"}"); return false; }
            if (r.Header("Content-Length") is not { } cl) return true;
            if (!int.TryParse(cl, System.Globalization.NumberStyles.None, null, out int len))
            { await r.Json(400, "{\"error\":\"bad request\"}"); return false; }
            if (len > (perPath?.Invoke(r.Path) ?? maxBody)) { await r.Json(413, "{\"error\":\"too large\"}"); return false; }
            byte[] buf = new byte[len];
            await r.Stream.ReadExactlyAsync(buf, limit.Token);
            r.Body = Encoding.UTF8.GetString(buf);
            return true;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { return false; }
        catch (InvalidDataException) { await r.Json(431, "{\"error\":\"too large\"}"); return false; }
    }

    /* ---------- the phone: a page and one answer, while a code is open ---------- */
    private Task OpenSession(Request r)
    {
        var p = new Pairing { Token = NewSessionToken(), Key = RandomNumberGenerator.GetBytes(32) };
        List<string> urls;
        lock (_sessionLock)
        {
            EndPairing(_pairing);
            if (_cts.IsCancellationRequested) return r.Json(503, "{\"error\":\"closing\"}");
            urls = OpenOnNetwork(p, "/", HandlePhone);
            if (!p.Closed) _pairing = p;
        }
        // The key goes into the QR code's #fragment, which a browser never sends.
        return r.Json(200, JsonSerializer.Serialize(new { token = p.Token, urls, pairingKey = Convert.ToBase64String(p.Key) }));
    }

    /// <summary>A page of its own on each of this PC's network addresses, until its time is over. Call under _sessionLock.</summary>
    private List<string> OpenOnNetwork(Pairing p, string path, Func<TcpClient, Pairing, Task> handle)
    {
        var urls = new List<string>();
        foreach (var ip in _lan())
        {
            var l = Listen(ip, BoundPort) ?? Listen(ip, 0);
            if (l == null) continue;
            p.Listeners.Add(l);
            urls.Add($"http://{ip}:{((IPEndPoint)l.LocalEndpoint).Port}{path}?k={p.Token}");
            _ = Task.Run(() => AcceptLoop(l, p.Slots, c => handle(c, p)));
        }
        if (urls.Count == 0) { p.Closed = true; return urls; }       // without a network there is nothing to scan: the app says so
        p.ExpiresAt = _now() + SessionTtlMs;
        p.Expiry = new System.Threading.Timer(_ => { lock (_sessionLock) EndPairing(p); }, null, SessionTtlMs, Timeout.Infinite);
        return urls;
    }

    /// <summary>Call under _sessionLock.</summary>
    private void EndPairing(Pairing? p)
    {
        if (p == null) return;
        p.Closed = true;
        p.Expiry?.Dispose();
        foreach (var l in p.Listeners) { try { l.Stop(); } catch { } }
        p.Item = null;
        CryptographicOperations.ZeroMemory(p.Key);
        if (_pairing == p) _pairing = null;
        if (_edit == p) { _edit = null; _editData = null; _editSaved = null; }
        if (_diag == p) { _diag = null; _diagLog = []; }
    }

    private Task CloseSession(Request r)
    {
        string? k = r.Query["k"];
        // A late close never ends the code that replaced it.
        lock (_sessionLock) if (_pairing is { } p && (string.IsNullOrEmpty(k) || k == p.Token)) EndPairing(p);
        return r.Json(200, "{\"ok\":1}");
    }

    private Task Pending(Request r)
    {
        string? item = null;
        lock (_sessionLock)
        {
            if (!PairingOk(_pairing, r.Query["k"])) return r.Json(200, "{\"items\":[],\"expired\":true}");
            if (_pairing!.Submitted) { item = _pairing.Item; EndPairing(_pairing); }
        }
        return r.Json(200, "{\"items\":[" + item + "]}");
    }

    /// <summary>Call under _sessionLock.</summary>
    private bool PairingOk(Pairing? p, string? k)
    {
        if (p == null || p.Closed) return false;
        if (_now() >= p.ExpiresAt) { EndPairing(p); return false; }
        return !string.IsNullOrWhiteSpace(k) &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(k.Trim()), Encoding.UTF8.GetBytes(p.Token));
    }

    /// <summary>Call under _sessionLock.</summary>
    private void WrongCode(Pairing p) { if (++p.Wrong >= MaxWrongCodes) EndPairing(p); }

    private async Task HandlePhone(TcpClient client, Pairing p)
    {
        await using var stream = client.GetStream();
        var r = new Request(stream);
        if (!await ReadRequest(r, MaxPhoneBody)) return;
        if (r.Path is "/" or "/index.html")
        {
            if (r.Method != "GET") { await r.Json(405, "{\"ok\":0}"); return; }
            string? k = r.Query["k"];
            bool ok;
            lock (_sessionLock)
            {
                ok = PairingOk(p, k) && !p.Submitted;
                if (!ok && !string.IsNullOrEmpty(k) && !p.Submitted) WrongCode(p);
            }
            await WriteResponse(r, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(BuildPhonePageHtml(ok ? k!.Trim() : null)));
            return;
        }
        if (r.Path != "/submit") { await r.Json(404, "{\"error\":\"not found\"}"); return; }
        if (r.Method != "POST") { await r.Json(405, "{\"ok\":0}"); return; }
        bool taken = false;
        lock (_sessionLock)
        {
            if (!p.Closed && !p.Submitted)
            {
                var (k, item) = ReadSubmission(r.Body, p.Key);
                if (item != null && PairingOk(p, k)) { p.Item = item; p.Submitted = taken = true; }
                else WrongCode(p);
            }
        }
        await r.Json(taken ? 200 : 403, taken ? "{\"ok\":1}" : "{\"ok\":0}");
        // One answer per code: the page has nothing left to serve.
        if (taken) lock (_sessionLock) foreach (var l in p.Listeners) { try { l.Stop(); } catch { } }
    }

    private static readonly Dictionary<string, int> PhoneFields = new()
    {
        ["name"] = 80, ["epg"] = 2000, ["server"] = 400, ["user"] = 200, ["pass"] = 200, ["url"] = 4000, ["portal"] = 400, ["mac"] = 40,
        ["sn"] = 200, ["id1"] = 200, ["id2"] = 200, ["tmdb"] = 400, ["rdKey"] = 400, ["tbKey"] = 400, ["subdlKey"] = 400, ["ssKey"] = 400
    };

    /// <summary>The phone's form, encrypted with the key that only the QR code carried (tools/ios-pairing/seal-gcm.js).</summary>
    private static (string? Code, string? Item) ReadSubmission(string body, byte[] key)
    {
        if (Unseal(body, key) is not { } plain) return default;
        try
        {
            using var doc = JsonDocument.Parse(plain);
            string Text(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
            string type = Text("type");
            if (type is not ("m3u" or "stalker" or "jellyfin" or "plex" or "key")) type = "xtream";
            var item = new Dictionary<string, string> { ["type"] = type };
            foreach (var (name, max) in PhoneFields)
                if (Text(name) is { Length: > 0 } v) item[name] = v.Length > max ? v[..max] : v;
            return (Text("k"), JsonSerializer.Serialize(item));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return default; }
    }

    private static byte[]? Unseal(string body, byte[] key)
    {
        try
        {
            using var outer = JsonDocument.Parse(body);
            byte[] sealedBytes = Convert.FromBase64String(outer.RootElement.GetProperty("sealed").GetString() ?? "");
            if (sealedBytes.Length < 12 + 16) return null;
            byte[] plain = new byte[sealedBytes.Length - 12 - 16];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(sealedBytes.AsSpan(0, 12), sealedBytes.AsSpan(12, plain.Length), sealedBytes.AsSpan(12 + plain.Length), plain);
            return plain;
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or KeyNotFoundException or InvalidOperationException)
        { return null; }
    }

    /* ---------- the app's operations ---------- */
    private static bool WebUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    private Task Fetch(Request r) => ProxySimple(r.Query["u"], null, r);

    private Task FetchWithHeaders(Request r)
    {
        using var doc = JsonDocument.Parse(r.Body);
        var hdrs = new Dictionary<string, string>();
        if (doc.RootElement.TryGetProperty("headers", out var hp) && hp.ValueKind == JsonValueKind.Object)
            foreach (var p in hp.EnumerateObject()) hdrs[p.Name] = p.Value.GetString() ?? "";
        return ProxySimple(doc.RootElement.GetProperty("url").GetString(), hdrs, r);
    }

    private async Task ProxySimple(string? url, Dictionary<string, string>? headers, Request r)
    {
        if (!WebUrl(url)) { await r.Json(400, "{\"error\":\"bad address\"}"); return; }
        using var m = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) m.Headers.UserAgent.TryParseAdd(kv.Value);
                else m.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }
        using var upstream = await _http.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, r.Gone);
        byte[] bytes = await upstream.Content.ReadAsByteArrayAsync(r.Gone);
        string ct = upstream.Content.Headers.ContentType?.ToString() ?? "text/plain; charset=utf-8";
        string? ra = upstream.Headers.RetryAfter?.ToString();
        await WriteResponse(r, (int)upstream.StatusCode, ct, bytes, ra);
    }

    private async Task OpenSubtitlesHash(Request r)
    {
        string? url = r.Query["u"], ua = r.Query["ua"];
        if (!WebUrl(url)) { await r.Json(400, "{\"error\":\"bad address\"}"); return; }
        long t0 = Environment.TickCount64;
        using var headReq = new HttpRequestMessage(HttpMethod.Get, url);
        headReq.Headers.TryAddWithoutValidation("Range", "bytes=0-65535");
        if (!string.IsNullOrEmpty(ua)) headReq.Headers.UserAgent.TryParseAdd(ua);
        using var headRes = await _http.SendAsync(headReq, r.Gone);
        long size = headRes.Content.Headers.ContentRange?.Length ?? headRes.Content.Headers.ContentLength ?? 0;
        byte[] head = await headRes.Content.ReadAsByteArrayAsync();
        if (size < 65536 || head.Length < 65536) { await r.Json(422, "{\"error\":\"file too small\"}"); return; }

        using var tailReq = new HttpRequestMessage(HttpMethod.Get, url);
        tailReq.Headers.TryAddWithoutValidation("Range", $"bytes={size - 65536}-{size - 1}");
        if (!string.IsNullOrEmpty(ua)) tailReq.Headers.UserAgent.TryParseAdd(ua);
        using var tailRes = await _http.SendAsync(tailReq, r.Gone);
        byte[] tail = await tailRes.Content.ReadAsByteArrayAsync();
        if (tail.Length < 65536) { await r.Json(422, "{\"error\":\"tail range failed\"}"); return; }

        ulong hash = (ulong)size;
        for (int i = 0; i < 65536; i += 8) hash += BitConverter.ToUInt64(head, i);
        for (int i = 0; i < 65536; i += 8) hash += BitConverter.ToUInt64(tail, i);
        await r.Json(200, JsonSerializer.Serialize(new { hash = hash.ToString("x16"), size, ms = Environment.TickCount64 - t0 }));
    }

    private static async Task<string?> ReadLineAsync(Stream s, int max, CancellationToken ct)
    {
        var ms = new MemoryStream(128);
        byte[] b = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(b, ct) <= 0) return null;
            if (b[0] == '\n') return Encoding.ASCII.GetString(ms.ToArray());
            if (b[0] != '\r') ms.WriteByte(b[0]);
            if (ms.Length > max) throw new InvalidDataException();
        }
    }

    private static async Task WriteResponse(Request r, int code, string contentType, byte[] body, string? retryAfter = null, string? download = null)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {(code < 300 ? "OK" : "Status")}\r\n");
        if (r.FromApp && r.Header("Origin") == AppOrigin)
        {
            sb.Append($"Access-Control-Allow-Origin: {AppOrigin}\r\nVary: Origin\r\nAccess-Control-Expose-Headers: Retry-After\r\n");
            if (r.Method == "OPTIONS")
            {
                sb.Append($"Access-Control-Allow-Headers: Content-Type, {TokenHeader}\r\nAccess-Control-Allow-Methods: GET, POST\r\n");
                if (r.Headers.ContainsKey("Access-Control-Request-Private-Network")) sb.Append("Access-Control-Allow-Private-Network: true\r\n");
            }
        }
        if (!r.FromApp) sb.Append("Content-Security-Policy: frame-ancestors 'none'\r\n");
        sb.Append($"Content-Type: {contentType}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\n");
        if (!string.IsNullOrEmpty(retryAfter)) sb.Append($"Retry-After: {retryAfter}\r\n");
        if (download != null) sb.Append($"Content-Disposition: attachment; filename=\"{download}\"\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await r.Stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (body.Length > 0) await r.Stream.WriteAsync(body);
    }

    private static string NewSessionToken()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        byte[] rnd = RandomNumberGenerator.GetBytes(8);
        char[] outChars = new char[8];
        for (int i = 0; i < 8; i++) outChars[i] = chars[rnd[i] % chars.Length];
        return new string(outChars);
    }

    /// <summary>This PC's own addresses, the ones with a router first: a virtual adapter's address is no use to a phone.</summary>
    private static List<IPAddress> LanAddresses()
    {
        var routed = new List<IPAddress>();
        var others = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = ni.GetIPProperties();
                bool routes = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.") || routed.Contains(ua.Address) || others.Contains(ua.Address)) continue;
                    (routes ? routed : others).Add(ua.Address);
                }
            }
        }
        catch (NetworkInformationException) { }
        routed.AddRange(others);
        return routed;
    }

    private static readonly Lazy<string> SealScript = new(() => Encoding.UTF8.GetString(Asset("AuraTV.PhoneSeal.js")));
    private static byte[] PageAsset(string name) => Asset("AuraTV.Pages." + name);
    private static byte[] Asset(string name)
    {
        using var s = typeof(HelperServer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(name + " is missing from the program");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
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
            <script>{{{SealScript.Value}}}</script>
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
            x.onerror=function(){$('go').disabled=false;$('msg').textContent='Could not reach Aura TV.';};try{x.send(window.sealSubmission(b))}catch(e){$('go').disabled=false;$('msg').textContent='Scan the QR code again or enter the details on Aura TV.'}};
            </script></body></html>
            """;
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            _cts.Cancel();
            EndPairing(_pairing);
            EndPairing(_edit);
            EndPairing(_diag);
            try { _listener?.Stop(); } catch { }
        }
        StopRecording();
        try { _http.Dispose(); _noRedirect.Dispose(); } catch { }
    }
}
