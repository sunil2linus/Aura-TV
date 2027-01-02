using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>
/// The playlist editor and the diagnostic log on a phone. Each has its own code, listeners and end, like the setup page.
/// What the phone sends back is encrypted with the key in the QR code. The list it reads holds names, never an account.
/// </summary>
internal sealed partial class HelperServer
{
    private const int MaxEditBody = 24_000_000, MaxEditSave = 12_000_000, MaxDiagBytes = 2_000_000;
    private Pairing? _edit, _diag;
    private byte[]? _editData;
    private string? _editSaved;
    private readonly HashSet<string> _editSeen = new();
    private byte[] _diagLog = [];
    private string _diagName = "";

    private Task EditStart(Request r)
    {
        using (var doc = JsonDocument.Parse(r.Body))
            if (!doc.RootElement.TryGetProperty("kinds", out var k) || k.ValueKind != JsonValueKind.Object) return r.Json(400, "{\"error\":\"bad request\"}");
        var p = new Pairing { Token = NewSessionToken(), Key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) };
        List<string> urls;
        lock (_sessionLock)
        {
            EndPairing(_edit);
            if (_cts.IsCancellationRequested) return r.Json(503, "{\"error\":\"closing\"}");
            urls = OpenOnNetwork(p, "/edit", HandleEditor);
            if (!p.Closed) { _edit = p; _editData = Encoding.UTF8.GetBytes(r.Body); _editSaved = null; _editSeen.Clear(); }
        }
        return r.Json(200, JsonSerializer.Serialize(new { token = p.Token, urls, pairingKey = Convert.ToBase64String(p.Key) }));
    }

    private Task EditPending(Request r)
    {
        string? saved;
        lock (_sessionLock)
        {
            if (!PairingOk(_edit, r.Query["k"])) return r.Json(200, "{\"data\":null,\"expired\":true}");
            saved = _editSaved;
            _editSaved = null;
            _edit!.ExpiresAt = _now() + SessionTtlMs;          // the editor stays open while the app shows its code
            _edit.Expiry?.Change(SessionTtlMs, Timeout.Infinite);
        }
        return r.Json(200, "{\"data\":" + (saved ?? "null") + "}");
    }

    private Task EditClose(Request r)
    {
        string? k = r.Query["k"];
        lock (_sessionLock) if (_edit is { } p && (string.IsNullOrEmpty(k) || k == p.Token)) EndPairing(p);
        return r.Json(200, "{\"ok\":1}");
    }

    private async Task HandleEditor(TcpClient client, Pairing p)
    {
        await using var stream = client.GetStream();
        var r = new Request(stream);
        if (!await ReadRequest(r, MaxPhoneBody, path => path == "/edit/save" ? MaxEditSave : MaxPhoneBody)) return;
        if (r.Path is not ("/edit" or "/edit/data" or "/edit/save")) { await r.Json(404, "{\"error\":\"not found\"}"); return; }
        if (r.Method != (r.Path == "/edit/save" ? "POST" : "GET")) { await r.Json(405, "{\"ok\":0}"); return; }
        bool ok = false;
        byte[]? data = null;
        lock (_sessionLock)
        {
            if (r.Path == "/edit/save")
            {
                // Whole or not at all: the app reads one answer, and the last one sent is the one that counts.
                if (!p.Closed && ReadEdit(r.Body, p.Key) is { } e && PairingOk(p, e.Code) && _editSeen.Add(e.Nonce)) { _editSaved = e.Data; ok = true; }
            }
            else if (ok = PairingOk(p, r.Query["k"])) data = _editData;
            if (!ok && !p.Closed && (r.Path != "/edit" || !string.IsNullOrEmpty(r.Query["k"]))) WrongCode(p);
        }
        if (r.Path == "/edit") await WriteResponse(r, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(EditorPage(r.Header("Accept-Language"), ok ? p.Token : null)));
        else if (r.Path == "/edit/data") await (ok ? WriteResponse(r, 200, "application/json; charset=utf-8", data ?? "{}"u8.ToArray()) : r.Json(403, "{\"error\":\"expired\"}"));
        else await r.Json(ok ? 200 : 403, ok ? "{\"ok\":1}" : "{\"ok\":0}");
    }

    private static (string Code, string Data, string Nonce)? ReadEdit(string body, byte[] key)
    {
        if (Unseal(body, key) is not { } plain) return null;
        try
        {
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object || !root.TryGetProperty("k", out var k) || k.ValueKind != JsonValueKind.String) return null;
            // Only the parts the app knows, each of its own kind
            var kept = new Dictionary<string, JsonElement>();
            foreach (var (name, kind) in new[] { ("kinds", JsonValueKind.Object), ("groups", JsonValueKind.Array), ("favs", JsonValueKind.Array), ("names", JsonValueKind.Object), ("hidden", JsonValueKind.Array) })
                if (d.TryGetProperty(name, out var v))
                {
                    if (v.ValueKind != kind) return null;
                    kept[name] = v;
                }
            using var outer = JsonDocument.Parse(body);
            return (k.GetString()!, JsonSerializer.Serialize(kept), outer.RootElement.GetProperty("sealed").GetString()![..16]);
        }
        catch (JsonException) { return null; }
    }

    private static string EditorPage(string? languages, string? token)
    {
        string first = (languages ?? "").ToLowerInvariant(), lang = new[] { "fr", "pl", "it", "es" }.FirstOrDefault(l => first.StartsWith(l, StringComparison.Ordinal)) ?? "en";
        using var texts = JsonDocument.Parse(PageAsset("edit-text.json"));
        var mine = texts.RootElement.GetProperty(lang);
        string Word(string key) => WebUtility.HtmlEncode(mine.GetProperty(key).GetString() ?? "");
        string page = Encoding.UTF8.GetString(PageAsset("edit.html"));
        int body = page.IndexOf("<body>", StringComparison.Ordinal) + 6;
        if (token == null)
            return page[..body] + "<div class=done><div class=big>&#8987;</div><h2>" + Word("expired") + "</h2><p>" + Word("expiredHow") + "</p></div></body></html>";
        return page.Replace("<script src=seal></script>", "<script>" + SealScript.Value + "</script>")
            .Replace("\"__APLTV_TOKEN__\"", JsonSerializer.Serialize(token)).Replace("\"__APLTV_TEXT__\"", mine.GetRawText().Replace("<", "\\u003c"));
    }

    /* ---------- the diagnostic log ---------- */
    /// <summary>A page on the home network with this log, already redacted, for 15 minutes. Without a network, no address.</summary>
    public (string Token, List<string> Urls) ShareLog(string name, string text)
    {
        byte[] log = Encoding.UTF8.GetBytes(text);
        if (log.Length > MaxDiagBytes) log = log[^MaxDiagBytes..];
        var p = new Pairing { Token = NewSessionToken() };
        lock (_sessionLock)
        {
            EndPairing(_diag);
            if (_cts.IsCancellationRequested) return ("", []);
            var urls = OpenOnNetwork(p, "/diag", HandleDiag);
            if (p.Closed) return ("", urls);
            (_diag, _diagLog, _diagName) = (p, log, Regex.Replace(name, "[^A-Za-z0-9._-]", ""));
            return (p.Token, urls);
        }
    }

    private async Task HandleDiag(TcpClient client, Pairing p)
    {
        await using var stream = client.GetStream();
        var r = new Request(stream);
        if (!await ReadRequest(r, MaxPhoneBody)) return;
        if (r.Path is not ("/diag" or "/diag/log")) { await r.Json(404, "{\"error\":\"not found\"}"); return; }
        if (r.Method != "GET") { await r.Json(405, "{\"ok\":0}"); return; }
        bool ok;
        byte[] log;
        string name;
        lock (_sessionLock)
        {
            ok = PairingOk(p, r.Query["k"]);
            if (!ok && !p.Closed) WrongCode(p);
            (log, name) = (_diagLog, _diagName);
        }
        if (!ok)
        {
            await WriteResponse(r, 403, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><body style='background:#0d1017;color:#e6edf3;font-family:sans-serif;padding:24px'><h2>Link expired</h2><p>Open Settings &rsaquo; About &rsaquo; Playback Diagnostic Log on Aura TV for a new link.</p>"));
            return;
        }
        if (r.Path == "/diag/log")
        {
            await WriteResponse(r, 200, "text/plain; charset=utf-8", log, download: r.Query["dl"] == "1" ? name : null);
            return;
        }
        string raw = "/diag/log?k=" + p.Token;
        await WriteResponse(r, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(
            "<!doctype html><html><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Aura TV Diagnostic Log</title>" +
            "<style>body{margin:0;padding:20px;background:#0d1017;color:#e6edf3;font-family:Segoe UI,Roboto,sans-serif}h1{font-size:20px}a{display:inline-block;margin:0 8px 14px 0;padding:10px 16px;border-radius:8px;background:#3b82f6;color:#fff;font-weight:600;text-decoration:none}" +
            "pre{background:#161b22;border-radius:10px;padding:14px;font-size:12px;line-height:1.45;white-space:pre-wrap;word-break:break-word}</style></head><body><h1>Aura TV Playback Diagnostic Log</h1>" +
            $"<p>{name}, {log.Length / 1024.0:F1} KB. Addresses and keys are removed.</p><a href='{raw}&dl=1'>Download .txt</a><a href='{raw}'>Raw text</a><pre>{WebUtility.HtmlEncode(Encoding.UTF8.GetString(log))}</pre></body></html>"));
    }

    /// <summary>A log without addresses, accounts or keys: of an address, its kind and server's first letters are enough.</summary>
    internal static string Redact(string s)
    {
        s = Regex.Replace(s, @"(?i)\b(bearer|basic)\s+[A-Za-z0-9._\-~+/]+=*", "$1 ***");
        s = Regex.Replace(s, @"(?i)\b([a-z][a-z0-9+.-]{1,12})://[^\s""'<>\\]+", "$1://***");
        s = Regex.Replace(s, @"(?i)\b(user(?:name)?|pass(?:word)?|api_?key|auth_?key|key|token|access_token|refresh_token|mac|sn|k)([""']?\s*[=:]\s*[""']?)([^&\s""',}]+)", "$1$2***");
        return Regex.Replace(s, @"(?i)\b(?:[0-9a-f]{2}:){5}[0-9a-f]{2}\b", "**:**:**");
    }
}
