using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace AuraTV;

/// <summary>
/// Built-in self-test harness (`AuraTV.exe --self-test`) verifying Windows Phase 2 native engines:
/// TorrentScraper title/year/series/CAM matching, DebridClient season-pack file selection, DPAPI SecureStore,
/// WindowsUpdater archive validation &amp; URL allowlist, and HelperServer loopback ping.
/// </summary>
internal static class SelfTests
{
    private static int _passed;

    private static void Assert(bool cond, string label)
    {
        if (!cond) throw new Exception("FAIL: " + label);
        _passed++;
    }

    public static int Run()
    {
        try
        {
            TestMovieBoundaries();
            TestSeriesMatching();
            TestCamAndResolution();
            TestDebridFilePicking();
            TestSecureStoreAndDebridStatus();
            TestUpdaterValidation();
            TestHelperPing();
            Console.WriteLine($"AuraTV Windows self-tests passed ({_passed} assertions)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void TestMovieBoundaries()
    {
        // Single-word titles (e.g. King, Alcohol) require exact year + exact title prefix (no English/anime leaks)
        Assert(TorrentScraper.IsAcceptableMovieHit("King.2026.2160p.WEB-DL.DDP5.1.H.265", "King", 2026), "King 2026 exact match");
        Assert(TorrentScraper.IsAcceptableMovieHit("[Hindi] King (2026) 1080p WEB-DL ESub.mkv", "King", 2026), "King Hindi tag + year");
        Assert(!TorrentScraper.IsAcceptableMovieHit("The.King.of.Kings.2025.1080p.WEB-DL", "King", 2026), "Reject unrelated King of Kings 2025");
        Assert(!TorrentScraper.IsAcceptableMovieHit("The.King.of.Kings.2026.1080p.WEB-DL", "King", 2026), "Reject different title containing King");
        Assert(!TorrentScraper.IsAcceptableMovieHit("King.1080p.WEB-DL.H264", "King", 2026), "Reject undated single-word movie");
        Assert(TorrentScraper.IsAcceptableMovieHit("Alcohol.2026.Telugu.1080p.WEB-DL.mkv", "Alcohol", 2026), "Alcohol Telugu 2026 match");
        Assert(!TorrentScraper.IsAcceptableMovieHit("Alcohol.Anime.OVA.1080p", "Alcohol", 2026), "Reject undated anime false positive for Alcohol");
        Assert(!TorrentScraper.IsAcceptableMovieHit("Alcohol.2025.1080p.BluRay", "Alcohol", 2026), "Reject off-by-1 year for single-word title");
        Assert(!TorrentScraper.IsAcceptableMovieHit("King.S01E01.2026.1080p.WEB-DL", "King", 2026), "Reject series hit as movie");
        // Multi-word titles & diacritics
        Assert(TorrentScraper.IsAcceptableMovieHit("Dune.Part.Two.2024.2160p.BluRay.Remux", "Dune: Part Two", 2024), "Multi-word title match");
        Assert(TorrentScraper.IsAcceptableMovieHit("Amelie.2001.1080p.BluRay.x264", "Amélie", 2001), "Diacritic folding match");
        Assert(!TorrentScraper.IsAcceptableMovieHit("Dune.1984.1080p.BluRay", "Dune", 2021), "Reject wrong year multi-decade");
    }

    private static void TestSeriesMatching()
    {
        Assert(TorrentScraper.IsAcceptableSeriesHit("My.Name.S01E05.1080p.NF.WEB-DL.mkv", 1, 5), "Exact S01E05 match");
        Assert(TorrentScraper.IsAcceptableSeriesHit("My.Name.S01E04-E06.1080p.WEB-DL", 1, 5), "Episode range match");
        Assert(TorrentScraper.IsAcceptableSeriesHit("My.Name.1x05.720p.WEB-DL", 1, 5), "1x05 format match");
        Assert(TorrentScraper.IsAcceptableSeriesHit("My.Name.S01.COMPLETE.2160p.WEB-DL", 1, 5), "Season 1 pack accepted");
        Assert(!TorrentScraper.IsAcceptableSeriesHit("My.Name.S01E06.1080p.WEB-DL", 1, 5), "Reject wrong episode");
        Assert(!TorrentScraper.IsAcceptableSeriesHit("My.Name.S02E05.1080p.WEB-DL", 1, 5), "Reject wrong season");
        Assert(!TorrentScraper.IsAcceptableSeriesHit("My.Name.Season.2.1080p.WEB-DL", 1, 5), "Reject wrong season pack");
    }

    private static void TestCamAndResolution()
    {
        Assert(TorrentScraper.IsCam("Movie.2026.HDCAM.1080p.1xBet.mkv"), "HDCAM + 1xBet flagged as CAM");
        Assert(TorrentScraper.IsCam("Movie.2026.HDTS.Line.mkv"), "HDTS flagged as CAM");
        Assert(!TorrentScraper.IsCam("Movie.2026.2160p.BluRay.Remux.m2ts"), ".m2ts extension is NOT CAM");
        Assert(!TorrentScraper.IsCam("Movie.2026.1080p.WEB-DL.DDP5.1.mkv"), "Clean WEB-DL is NOT CAM");
        Assert(TorrentScraper.ResolutionRank("Movie.2160p.UHD.Remux") == 3, "2160p rank 3");
        Assert(TorrentScraper.ResolutionRank("Movie.4K.HDR.WEB-DL") == 3, "4K rank 3");
        Assert(TorrentScraper.ResolutionRank("Movie.1080p.BluRay") == 2, "1080p rank 2");
        Assert(TorrentScraper.ResolutionRank("Movie.720p.HDTV") == 1, "720p rank 1");
        Assert(TorrentScraper.ResolutionRank("Movie.480p.DVDRip") == 0, "480p rank 0");
    }

    private static void TestDebridFilePicking()
    {
        var pack = new List<DebridClient.FileItem>
        {
            new(1, "Show.S02E04.1080p.mkv", 2_000_000_000),
            new(2, "Show.S02E05.1080p.SAMPLE.mkv", 50_000_000),
            new(3, "Show.S02E05.1080p.mkv", 2_500_000_000),
            new(4, "Show.S02E05.srt", 120_000),
            new(5, "Show.S01E05.2160p.mkv", 9_000_000_000)
        };
        var picked = DebridClient.PickVideoFile(pack, 2, 5);
        Assert(picked != null && picked.Id == 3, "Season pack picks exact S02E05 ignoring sample/srt/S01");
        Assert(DebridClient.PickVideoFile(pack, 2, 9, strictEpisode: true) == null, "Strict mode rejects missing episode in pack");

        var movieFiles = new List<DebridClient.FileItem>
        {
            new(10, "Movie.Sample.mkv", 40_000_000),
            new(11, "Movie.2026.2160p.mkv", 25_000_000_000),
            new(12, "Extras.mp4", 400_000_000)
        };
        var mPicked = DebridClient.PickVideoFile(movieFiles, 0, 0);
        Assert(mPicked != null && mPicked.Id == 11, "Movie picks largest non-sample video file");
    }

    private static void TestSecureStoreAndDebridStatus()
    {
        var store = new SecureStore();
        string k = "__selftest_" + Guid.NewGuid().ToString("N");
        Assert(store.Set(k, "aura-dpapi-secret-42"), "DPAPI SecureStore write");
        Assert(store.Get(k) == "aura-dpapi-secret-42", "DPAPI SecureStore read round-trip");
        Assert(store.Set(k, ""), "DPAPI SecureStore delete");
        Assert(store.Get(k) == "", "DPAPI SecureStore deleted key returns empty");

        using var debrid = new DebridClient(store);
        using var doc = JsonDocument.Parse(debrid.StatusJson());
        Assert(doc.RootElement.TryGetProperty("rd", out _), "debridStatus has rd");
        Assert(doc.RootElement.TryGetProperty("tb", out _), "debridStatus has tb");
        Assert(doc.RootElement.TryGetProperty("scrapers", out _), "debridStatus has scrapers");
    }

    private static void TestUpdaterValidation()
    {
        Assert(WindowsUpdater.IsAllowedUpdateUrl("https://github.com/sunil2linus/Aura-TV/releases/download/aura-tv-windows-latest/aura-tv-windows-x64.zip"), "Allow official GitHub release URL");
        Assert(!WindowsUpdater.IsAllowedUpdateUrl("http://github.com/sunil2linus/Aura-TV/releases/download/x/y.zip"), "Reject plain HTTP update URL");
        Assert(!WindowsUpdater.IsAllowedUpdateUrl("https://evil.example.com/aura-tv-windows-x64.zip"), "Reject untrusted update host");

        string tmpDir = Path.Combine(Path.GetTempPath(), "aura-updater-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Valid zip
            string goodZip = Path.Combine(tmpDir, "good.zip");
            using (var z = ZipFile.Open(goodZip, ZipArchiveMode.Create))
            {
                z.CreateEntry("AuraTV.exe");
                z.CreateEntry("app/index.html");
            }
            Assert(WindowsUpdater.ValidateArchive(goodZip, out _), "Accept valid Aura TV Windows archive");

            // Invalid zip missing AuraTV.exe
            string badZip = Path.Combine(tmpDir, "bad.zip");
            using (var z = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                z.CreateEntry("app/index.html");
            }
            Assert(!WindowsUpdater.ValidateArchive(badZip, out _), "Reject archive missing AuraTV.exe");

            // Zip Slip traversal archive
            string slipZip = Path.Combine(tmpDir, "slip.zip");
            using (var z = ZipFile.Open(slipZip, ZipArchiveMode.Create))
            {
                z.CreateEntry("AuraTV.exe");
                z.CreateEntry("app/index.html");
                z.CreateEntry("../evil.dll");
            }
            Assert(!WindowsUpdater.ValidateArchive(slipZip, out _), "Reject Zip Slip traversal archive");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestHelperPing()
    {
        using var helper = new HelperServer();
        helper.Start();
        Assert(helper.BoundPort >= 8765 && helper.BoundPort <= 8769, "HelperServer bound port 8765..8769");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        string baseUrl = $"http://127.0.0.1:{helper.BoundPort}";
        string body = http.GetStringAsync($"{baseUrl}/ping").GetAwaiter().GetResult();
        Assert(body.Contains("\"ok\":1") && body.Contains("\"platform\":\"windows\""), "HelperServer /ping returns ok=1 windows");

        // QR Phone Setup round-trip: POST /session -> GET /?k= -> POST /submit -> GET /pending
        var sessRes = http.PostAsync($"{baseUrl}/session", new StringContent("{}")).GetAwaiter().GetResult();
        Assert(sessRes.IsSuccessStatusCode, "HelperServer POST /session succeeds");
        using var sessDoc = JsonDocument.Parse(sessRes.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        string tok = sessDoc.RootElement.GetProperty("token").GetString() ?? "";
        Assert(tok.Length == 8, "QR session token generated");
        string pageHtml = http.GetStringAsync($"{baseUrl}/?k={tok}").GetAwaiter().GetResult();
        Assert(pageHtml.Contains("border:1.5px solid") && pageHtml.Contains("id=server"), "QR phone page serves bordered text inputs");
        var subPayload = JsonSerializer.Serialize(new { k = tok, type = "xtream", server = "http://iptv.test:8080", user = "u1", pass = "p1" });
        var subRes = http.PostAsync($"{baseUrl}/submit", new StringContent(subPayload)).GetAwaiter().GetResult();
        Assert(subRes.IsSuccessStatusCode, "QR phone page POST /submit succeeds");
        string pendBody = http.GetStringAsync($"{baseUrl}/pending?k={tok}").GetAwaiter().GetResult();
        Assert(pendBody.Contains("http://iptv.test:8080") && pendBody.Contains("\"user\":\"u1\""), "QR pending returns submitted IPTV details");
    }
}
