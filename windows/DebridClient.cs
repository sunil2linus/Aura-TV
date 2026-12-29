using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AuraTV;

/// <summary>Native Real-Debrid / TorBox / AllDebrid / Premiumize resolver for Windows.</summary>
internal sealed class DebridClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly object _lock = new();
    private string _rdKey = "", _tbKey = "", _adKey = "", _pmKey = "";

    public void SetKeys(string rd, string tb, string ad, string pm)
    {
        lock (_lock)
        {
            _rdKey = (rd ?? "").Trim();
            _tbKey = (tb ?? "").Trim();
            _adKey = (ad ?? "").Trim();
            _pmKey = (pm ?? "").Trim();
        }
    }

    public string StatusJson()
    {
        lock (_lock)
        {
            return JsonSerializer.Serialize(new
            {
                rd = !string.IsNullOrEmpty(_rdKey),
                tb = !string.IsNullOrEmpty(_tbKey),
                ad = !string.IsNullOrEmpty(_adKey),
                pm = !string.IsNullOrEmpty(_pmKey)
            });
        }
    }

    public async Task<string> TestAsync(string provider, string key)
    {
        try
        {
            string p = (provider ?? "").ToLowerInvariant();
            key = (key ?? "").Trim();
            if (string.IsNullOrEmpty(key)) return JsonSerializer.Serialize(new { ok = false, error = "Empty API key" });

            if (p == "rd" || p == "realdebrid")
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.real-debrid.com/rest/1.0/user");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var res = await _http.SendAsync(req);
                string body = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode) return JsonSerializer.Serialize(new { ok = false, error = $"HTTP {(int)res.StatusCode}" });
                using var doc = JsonDocument.Parse(body);
                string user = doc.RootElement.TryGetProperty("username", out var u) ? (u.GetString() ?? "OK") : "OK";
                return JsonSerializer.Serialize(new { ok = true, user });
            }
            if (p == "tb" || p == "torbox")
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.torbox.app/v1/api/user/me");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var res = await _http.SendAsync(req);
                return JsonSerializer.Serialize(new { ok = res.IsSuccessStatusCode, user = res.IsSuccessStatusCode ? "TorBox" : "" });
            }
            if (p == "ad" || p == "alldebrid")
            {
                using var res = await _http.GetAsync($"https://api.alldebrid.com/v4/user?agent=AuraTV&apikey={Uri.EscapeDataString(key)}");
                return JsonSerializer.Serialize(new { ok = res.IsSuccessStatusCode, user = res.IsSuccessStatusCode ? "AllDebrid" : "" });
            }
            if (p == "pm" || p == "premiumize")
            {
                using var res = await _http.GetAsync($"https://www.premiumize.me/api/account/info?apikey={Uri.EscapeDataString(key)}");
                return JsonSerializer.Serialize(new { ok = res.IsSuccessStatusCode, user = res.IsSuccessStatusCode ? "Premiumize" : "" });
            }
            return JsonSerializer.Serialize(new { ok = false, error = "Unknown provider" });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    public async Task<string> ResolveAsync(string debridUrl)
    {
        try
        {
            // debrid://rd/<hash>?... or direct magnet/hash resolution via Real-Debrid
            string rd;
            lock (_lock) rd = _rdKey;
            if (string.IsNullOrEmpty(rd))
                return JsonSerializer.Serialize(new { ok = false, error = "No Debrid key configured" });

            var uri = new Uri(debridUrl);
            string hash = uri.AbsolutePath.Trim('/');
            if (string.IsNullOrEmpty(hash)) return JsonSerializer.Serialize(new { ok = false, error = "Missing hash" });
            string magnet = $"magnet:?xt=urn:btih:{hash}";

            using var addReq = new HttpRequestMessage(HttpMethod.Post, "https://api.real-debrid.com/rest/1.0/torrents/addMagnet")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("magnet", magnet)])
            };
            addReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rd);
            using var addRes = await _http.SendAsync(addReq);
            string addJson = await addRes.Content.ReadAsStringAsync();
            if (!addRes.IsSuccessStatusCode) return JsonSerializer.Serialize(new { ok = false, error = $"addMagnet HTTP {(int)addRes.StatusCode}" });
            using var addDoc = JsonDocument.Parse(addJson);
            string tid = addDoc.RootElement.GetProperty("id").GetString() ?? "";

            using var selReq = new HttpRequestMessage(HttpMethod.Post, $"https://api.real-debrid.com/rest/1.0/torrents/selectFiles/{tid}")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("files", "all")])
            };
            selReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rd);
            await _http.SendAsync(selReq);

            using var infoReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.real-debrid.com/rest/1.0/torrents/info/{tid}");
            infoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rd);
            using var infoRes = await _http.SendAsync(infoReq);
            using var infoDoc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
            if (!infoDoc.RootElement.TryGetProperty("links", out var links) || links.GetArrayLength() == 0)
                return JsonSerializer.Serialize(new { ok = false, error = "Not cached on Real-Debrid" });

            string link = links[0].GetString() ?? "";
            using var unReq = new HttpRequestMessage(HttpMethod.Post, "https://api.real-debrid.com/rest/1.0/unrestrict/link")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("link", link)])
            };
            unReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rd);
            using var unRes = await _http.SendAsync(unReq);
            using var unDoc = JsonDocument.Parse(await unRes.Content.ReadAsStringAsync());
            string dl = unDoc.RootElement.TryGetProperty("download", out var dlp) ? (dlp.GetString() ?? "") : "";
            return string.IsNullOrEmpty(dl)
                ? JsonSerializer.Serialize(new { ok = false, error = "Unrestrict failed" })
                : JsonSerializer.Serialize(new { ok = true, url = dl });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }
}
