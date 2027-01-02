using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AuraTV;

/// <summary>
/// HelperServer over real sockets, with made-up accounts. 127.0.0.2 stands for the home network's address:
/// it is another listener, exactly as the PC's own address is. Also run without Windows by tools/qa/windows/portable.
/// </summary>
internal static class HelperTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("127.0.0.2");

    internal static string Seal(string keyBase64, object form)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = JsonSerializer.SerializeToUtf8Bytes(form);
        byte[] cipher = new byte[plain.Length], tag = new byte[16];
        using var aes = new AesGcm(Convert.FromBase64String(keyBase64), 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return JsonSerializer.Serialize(new { @sealed = Convert.ToBase64String([.. nonce, .. cipher, .. tag]) });
    }

    private sealed record Answer(int Status, string Body, string Head);
    private sealed record Code(string Token, string Url, string Key);

    /// <summary>A raw request, so that a test can send what HttpClient would not.</summary>
    private static Answer Raw(IPAddress ip, int port, string head, string body = "")
    {
        using var c = new TcpClient();
        c.Connect(ip, port);
        c.ReceiveTimeout = 5000;
        using var s = c.GetStream();
        s.Write(Encoding.UTF8.GetBytes(head + (body.Length > 0 ? $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" : "") + "\r\n" + body));
        using var ms = new MemoryStream();
        try { s.CopyTo(ms); } catch (IOException) { }
        string all = Encoding.UTF8.GetString(ms.ToArray());
        int cut = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return cut < 0 ? new(0, "", all) : new(int.Parse(all.Split(' ')[1]), all[(cut + 4)..], all[..cut]);
    }

    private static bool Connects(Uri u)
    {
        try { using var c = new TcpClient(); c.Connect(IPAddress.Parse(u.Host), u.Port); return true; }
        catch (SocketException) { return false; }
    }

    public static void Run(Action<bool, string> assert)
    {
        long clock = 1_000_000;
        using var upstream = new Upstream();
        using var helper = new HelperServer(() => [Lan], () => clock);
        helper.Start();
        int port = helper.BoundPort;
        assert(port is >= 8765 and <= 8769, "Helper listens on 8765..8769");
        string auth = $"X-Aura-Token: {helper.Token}\r\n";
        Answer App(string method, string path, string headers, string body = "")
            => Raw(IPAddress.Loopback, port, $"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{headers}", body);
        Answer Phone(Code c, string method, string path, string body = "")
        {
            var u = new Uri(c.Url);
            return Raw(IPAddress.Parse(u.Host), u.Port, $"{method} {path} HTTP/1.1\r\nHost: {u.Authority}\r\n", body);
        }
        Code Open()
        {
            using var d = JsonDocument.Parse(App("POST", "/session", auth, "{}").Body);
            return new(d.RootElement.GetProperty("token").GetString()!, d.RootElement.GetProperty("urls")[0].GetString()!,
                d.RootElement.GetProperty("pairingKey").GetString()!);
        }
        object Form(Code c) => new { k = c.Token, type = "xtream", server = "http://iptv.test:8080", user = "u1", pass = "p1", tbKey = "synthetic-tb" };

        assert(App("GET", "/ping", "").Body.Contains("\"platform\":\"windows\""), "Port discovery needs no token");

        // Every operation against every wrong authority: refused before its handler runs.
        string u = Uri.EscapeDataString(upstream.Url + "file");
        (string Method, string Path, string Body)[] operations =
        [
            ("POST", "/session", "{}"), ("GET", "/session/close", ""), ("GET", "/pending?k=x", ""), ("GET", "/fetch?u=" + u, ""),
            ("POST", "/sget", "{\"url\":\"" + upstream.Url + "file\"}"), ("GET", "/subs/hash?u=" + u, ""), ("GET", "/subs/get?u=" + u, ""),
            ("POST", "/log", "{}"), ("POST", "/shelf", "{}"), ("GET", "/some/future/editor", ""), ("GET", "/px/f/x?u=" + u, ""), ("GET", "/hls/best/x?u=" + u, "")
        ];
        string other = new('0', helper.Token.Length);
        (string Name, string Headers)[] refused =
        [
            ("no token", ""), ("an empty token", "X-Aura-Token: \r\n"), ("a wrong token", $"X-Aura-Token: {other}\r\n"),
            ("the token sent twice", auth + auth), ("a right and a wrong token", auth + $"X-Aura-Token: {other}\r\n"),
            ("a part of the token", $"X-Aura-Token: {helper.Token[..^1]}\r\n"), ("a local-looking header", "X-Forwarded-For: 127.0.0.1\r\n"),
            ("a website with the token", auth + "Origin: https://evil.example\r\n"), ("a null origin", auth + "Origin: null\r\n")
        ];
        foreach (var (method, path, body) in operations)
            foreach (var (name, headers) in refused)
                assert(App(method, path, headers, body).Status == 403, $"{method} {path.Split('?')[0]} refuses {name}");
        assert(App("GET", "/fetch?u=" + u + "&token=" + helper.Token, "").Status == 403, "The token does not count in an address");
        assert(helper.PrivilegedRuns == 0 && upstream.Hits == 0, "No operation ran after a refusal");

        var pre = App("OPTIONS", "/session", "Origin: https://auratv.local\r\nAccess-Control-Request-Private-Network: true\r\n");
        assert(pre.Status == 204 && pre.Head.Contains("Allow-Origin: https://auratv.local") && pre.Head.Contains("X-Aura-Token") && pre.Head.Contains("Private-Network: true"), "The app's own preflight passes");
        assert(App("POST", "/session", "Origin: https://auratv.local\r\n", "{}").Status == 403, "A preflight does not authorize the request after it");
        var evil = App("OPTIONS", "/session", "Origin: https://evil.example\r\nAccess-Control-Request-Private-Network: true\r\n");
        assert(evil.Status == 403 && !evil.Head.Contains("Access-Control"), "A website's preflight fails");
        assert(!App("GET", "/ping", "").Head.Contains("Access-Control"), "No blanket cross-origin answer");

        assert(App("GET", "/session", auth).Status == 405 && App("DELETE", "/fetch?u=" + u, auth).Status == 405, "Wrong methods are refused");
        assert(App("GET", "/some/future/editor", auth).Body.Contains("not found"), "Unknown operations do not exist");
        assert(App("GET", "/fetch?u=" + Uri.EscapeDataString("file:///c:/windows/win.ini"), auth).Status == 400, "Only web addresses are fetched");
        assert(App("POST", "/sget", auth, "not json").Status == 400, "A malformed body is a bad request");
        assert(App("POST", "/session", auth + "Content-Length: 5000001\r\n").Status == 413, "An oversized body is refused before it is read");
        assert(App("POST", "/session", auth + "Transfer-Encoding: chunked\r\n").Status == 400, "Chunked bodies are refused");

        // What the app does with the token
        assert(App("GET", "/fetch?u=" + u, auth + "Origin: https://auratv.local\r\n").Body == "hello", "Fetch works with the token");
        assert(App("POST", "/sget", auth, "{\"url\":\"" + upstream.Url + "echo\",\"headers\":{\"X-Mac\":\"00:1A\"}}").Body == "00:1A", "A request keeps its own headers");
        assert(App("GET", "/subs/get?u=" + Uri.EscapeDataString(upstream.Url + "sub.srt"), auth).Body.Contains("00:00:01,000"), "Subtitle retrieval works");
        var gone = App("GET", "/fetch?u=" + Uri.EscapeDataString("http://127.0.0.1:1/secret-user/secret-pass"), auth);
        assert(gone.Status == 502 && !gone.Body.Contains("secret") && !gone.Body.Contains("127.0.0.1"), "A failure does not repeat the address");

        // The phone's page
        var code = Open();
        assert(new Uri(code.Url).Host == Lan.ToString() && code.Token.Length == 8 && Convert.FromBase64String(code.Key).Length == 32, "A code opens the phone page on the network");
        assert(!code.Url.Contains(code.Key) && !code.Url.Contains(helper.Token), "The address carries neither the key nor the app's token");
        foreach (var (method, path, body) in operations)
            assert(Raw(Lan, new Uri(code.Url).Port, $"{method} {path} HTTP/1.1\r\nHost: x\r\n{auth}", body).Status == 404, $"{path.Split('?')[0]} does not exist on the network, token or not");
        var page = Phone(code, "GET", "/?k=" + code.Token);
        assert(page.Body.Contains("id=server") && page.Body.Contains("sealSubmission") && page.Body.Contains("trusted Wi-Fi"), "The page has its form, encryption and network warning");
        assert(!page.Body.Contains(code.Key) && !page.Body.Contains(helper.Token) && !page.Head.Contains("Access-Control"), "The page reveals neither the key nor the app's token");
        assert(Phone(code, "GET", "/?k=WRONGONE").Body.Contains("expired"), "A wrong code gets no form");
        string plain = JsonSerializer.Serialize(Form(code));
        assert(Phone(code, "POST", "/submit", plain).Status == 403, "A readable submission is refused");
        assert(Phone(code, "POST", "/submit", Seal(Convert.ToBase64String(new byte[32]), Form(code))).Status == 403, "A submission with another key is refused");
        assert(Phone(code, "GET", "/submit").Status == 405, "Submitting needs POST");
        assert(App("GET", "/pending?k=" + code.Token, auth).Body == "{\"items\":[]}", "Refused submissions leave nothing");
        assert(App("GET", "/pending?k=" + code.Token, "").Status == 403, "The code alone does not read a submission");

        // Two answers at once: one is taken
        int ok = 0;
        Parallel.For(0, 6, _ => { try { if (Phone(code, "POST", "/submit", Seal(code.Key, Form(code))).Status == 200) Interlocked.Increment(ref ok); } catch (SocketException) { } catch (IOException) { } });
        assert(ok == 1, "A code takes one submission, and only one");
        assert(!Connects(new Uri(code.Url)), "The page closes after the submission");
        string got = App("GET", "/pending?k=" + code.Token, auth).Body;
        assert(got.Contains("http://iptv.test:8080") && got.Contains("\"user\":\"u1\"") && got.Contains("synthetic-tb"), "The app receives what the phone sent");
        assert(App("GET", "/pending?k=" + code.Token, auth).Body.Contains("expired"), "It is handed over once");

        // Opened again and again, closed late, replaced, expired, guessed
        var first = Open();
        var second = Open();
        assert(first.Token != second.Token && first.Key != second.Key, "Each code is new");
        assert(Phone(second, "POST", "/submit", Seal(first.Key, Form(first))).Status == 403, "A replaced code no longer submits");
        App("GET", "/session/close?k=" + first.Token, auth);
        assert(Connects(new Uri(second.Url)), "A late close leaves the newer code open");
        App("GET", "/session/close?k=" + second.Token, auth);
        assert(!Connects(new Uri(second.Url)), "Cancelling closes the page");
        var old = Open();
        clock += HelperServer.SessionTtlMs;
        assert(Phone(old, "POST", "/submit", Seal(old.Key, Form(old))).Status == 403, "An expired code no longer submits");
        assert(App("GET", "/pending?k=" + old.Token, auth).Body.Contains("expired") && !Connects(new Uri(old.Url)), "Expiry closes the page");
        var guessed = Open();
        for (int i = 0; i < HelperServer.MaxWrongCodes; i++) try { Phone(guessed, "GET", "/?k=GUESS" + i); } catch (SocketException) { }
        assert(!Connects(new Uri(guessed.Url)), "Guessing closes the page");
        var big = Open();
        assert(Raw(Lan, new Uri(big.Url).Port, "POST /submit HTTP/1.1\r\nContent-Length: 900000\r\n").Status == 413, "The phone's form has a size limit");
        assert(Phone(big, "POST", "/submit", Seal(big.Key, Form(big))).Status == 200, "A new code works after all of that");

        // Without a network, and after a restart
        using (var offline = new HelperServer(() => [], null))
        {
            offline.Start();
            var a = Raw(IPAddress.Loopback, offline.BoundPort, $"POST /session HTTP/1.1\r\nX-Aura-Token: {offline.Token}\r\n", "{}");
            assert(a.Body.Contains("\"urls\":[]"), "Without a network there is no address to scan");
            assert(offline.Token != helper.Token && offline.BoundPort != port, "Each run has its own token");
            assert(Raw(IPAddress.Loopback, offline.BoundPort, $"GET /pending?k={big.Token} HTTP/1.1\r\n{auth}").Status == 403, "The token of another run is refused");
        }
        foreach (var ip in new[] { "127.0.0.1", "::1", "::ffff:127.0.0.1" }) assert(HelperServer.IsLoopback(IPAddress.Parse(ip)), ip + " is this PC");
        foreach (var ip in new[] { "192.168.1.5", "::ffff:192.168.1.5", "fe80::1" }) assert(!HelperServer.IsLoopback(IPAddress.Parse(ip)), ip + " is not");
    }

    /// <summary>A provider on this PC.</summary>
    private sealed class Upstream : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        public int Hits;
        public string Url { get; }
        public Upstream()
        {
            _l.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_l.LocalEndpoint).Port}/";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using var c = await _l.AcceptTcpClientAsync();
                    Interlocked.Increment(ref Hits);
                    using var rd = new StreamReader(c.GetStream());
                    string line = await rd.ReadLineAsync() ?? "", mac = "";
                    for (string? h; !string.IsNullOrEmpty(h = await rd.ReadLineAsync());) if (h.StartsWith("X-Mac: ")) mac = h[7..];
                    string body = line.Contains("/echo") ? mac : line.Contains(".srt") ? "1\n00:00:01,000 --> 00:00:02,000\nHi\n" : "hello";
                    await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                }
            });
        }
        public void Dispose() => _l.Stop();
    }
}
