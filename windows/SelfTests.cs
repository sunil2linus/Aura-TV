using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace AuraTV;

/// <summary>
/// Built-in self-test harness (`AuraTV.exe --self-test`) verifying Windows Phase 2 native engines:
/// TorrentScraper title/year/series/CAM matching, DebridClient season-pack file selection, DPAPI SecureStore,
/// the updater (UpdateTests) and the helper (HelperTests).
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
            HelperTests.Run(Assert);
            HelperServiceTests.Run(Assert);
            DesktopTests.Run(Assert);
            TestWindowsAudioPipeline();
            TestWindowsVideoPipeline();
            TestHdrDropProtection();
            TestSubtitleDrawing();
            TestMpvRuntimeBehavior();
            TestMultiviewTiles();
            Console.WriteLine($"AuraTV Windows self-tests passed ({_passed} assertions)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal static int TestAtmos(string path)
    {
        try
        {
            Assert(File.Exists(path), "Supply a local TrueHD Atmos or DD+ JOC file");
            Assert(WindowsObjectAudio.State == "ready", "Install the headphone pack in Windows Audio settings first");
            using var form = new Form { ShowInTaskbar = false, ClientSize = new(320,180) };
            using var ready = new ManualResetEventSlim();
            using var player = new MpvPlayer(form.Handle, (ev, _, _) =>
                { if (ev == "prepared") ready.Set(); }, (_, _, _, _) => { });
            player.SetVolume(0);
            int id = 0;
            double sampleDuration = 0;
            var modes = new List<string> { "objects", "spatial", "objects" };
            if (WindowsAudioProbe.AutomaticMode(WindowsAudioProbe.Probe(), true, false) == "objects")
                modes.Insert(2, "auto");
            foreach (string mode in modes)
            {
                ready.Reset();
                player.OpenSession(Path.GetFullPath(path), ++id);
                player.SetAudioMode(mode);
                bool resume = id > 1 && sampleDuration > 6000;
                if (resume) player.SetProperty("AURA_START_MS", "3250");
                player.SetProperty("AURA_HEADPHONE_BASS", "3");
                player.Prepare();
                Assert(ready.Wait(8000), "Sample opened");
                player.Play();
                bool readyAudio = false;
                for (int i = 0; i < 50; ++i)
                {
                    Thread.Sleep(100);
                    using var info = JsonDocument.Parse(player.StatsJson());
                    var stats = info.RootElement;
                    if (!stats.TryGetProperty("audioObjects", out var count)) continue;
                    string output = stats.GetProperty("audioOutput").GetString() ?? "";
                    if (!output.StartsWith("WASAPI Shared") || output.Contains("pending") ||
                        player.PositionMs() < 250) continue;
                    sampleDuration = player.DurationMs();
                    if (resume) Assert(player.PositionMs() >= 3000, "Audio route reopen resumes at the requested offset");
                    if (mode != "spatial" && (count.GetInt32() == 0 || !output.Contains("stereo"))) continue;
                    if (mode != "spatial")
                    {
                        Assert(WindowsObjectAudio.OverlayIsHidden(), "Atmos renderer must not draw over the movie");
                        player.SetProperty("AURA_HEADPHONE_BASS", "6");
                        using (var adjusted = JsonDocument.Parse(player.StatsJson()))
                            Assert(adjusted.RootElement.GetProperty("audioBass").GetString() == "+6 dB at 90 Hz", "Live bass adjustment");
                        player.SetProperty("AURA_HEADPHONE_BASS", "0");
                        Assert(!player.StatsJson().Contains("dB at 90 Hz"), "Live bass bypass");
                        player.SetProperty("AURA_HEADPHONE_BASS", "3");
                        Assert(player.AdjustAudioStage("wide,80,60,sphere"), "Live OSC wide soundstage update");
                        Assert(player.StatsJson().Contains("Wide Theater"), "Stats show updated Wide Theater soundstage");
                        Assert(player.AdjustAudioStage("custom,80,20,sphere,dry,1,virtual"), "Live OSC Dry Center + DF-EQ soundstage update");
                        string dryStats = player.StatsJson();
                        Assert(dryStats.Contains("Dry Center") && dryStats.Contains("DF-EQ"), "Stats show Dry Center + DF-EQ");
                        Assert(player.AdjustAudioStage("direct,0,0,cube"), "Live OSC direct soundstage update");
                        Assert(player.StatsJson().Contains("Direct (Dry)"), "Stats show Direct soundstage");
                        foreach (bool on in new[] { false, true })
                        {
                            double at = player.PositionMs();
                            Assert(player.SetAuraAtmos(on), "Aura Atmos switches in place");
                            bool switched = false;
                            for (int w = 0; w < 30 && !switched; ++w)
                            {
                                Thread.Sleep(100);
                                using var now = JsonDocument.Parse(player.StatsJson());
                                switched = now.RootElement.GetProperty("audioObjects").GetInt32() > 0 == on &&
                                    !(now.RootElement.GetProperty("audioOutput").GetString() ?? "pending").Contains("pending");
                            }
                            Assert(switched && player.PositionMs() >= at - 500, "Aura Atmos " + (on ? "on" : "off") + " without reopening the file");
                        }
                        player.SetProperty("AURA_HEADPHONE_BASS", "3");
                    }
                    Assert(mode != "spatial" || count.GetInt32() == 0, "No stale objects after changing engine");
                    Assert(stats.GetProperty("audioBass").GetString() == (mode != "spatial" ? "+3 dB at 90 Hz" : ""), "Only actual objects use bass EQ");
                    Console.WriteLine($"{mode} · {count.GetInt32()} objects · {output}");
                    readyAudio = true;
                    break;
                }
                Assert(readyAudio, "Expected " + mode + " output on the default track");
                player.Stop();
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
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

        string dir = Path.Combine(Path.GetTempPath(), "aura-secure-" + Guid.NewGuid().ToString("N")), file = Path.Combine(dir, "secure.dat");
        try
        {
            var mine = new SecureStore(dir);
            using (var keys = new DebridClient(mine))
            {
                Assert(keys.SetKeys("rd-1", null) && keys.SetKeys(null, "tb-1") && keys.RdKey == "rd-1", "Adding one service keeps the other");
                Assert(keys.SetKeys("rd-2", null) && keys.TbKey == "tb-1", "Changing one service keeps the other");
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert(!keys.SetKeys(null, "tb-2") && keys.TbKey == "tb-1", "A key that cannot be stored changes nothing, and says so");
                Assert(keys.SetKeys("", null) && !keys.HasRd && keys.HasTb, "Logging out of one service keeps the other");
            }
            Assert(!Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("tb-1"), "No readable key on disk");
            Assert(new SecureStore(dir).Get("debrid.tb_key") == "tb-1", "The key is there after a restart");
            File.WriteAllBytes(file, [1, 2, 3]);
            var damaged = new SecureStore(dir);
            Assert(damaged.Get("debrid.tb_key") == "" && File.ReadAllBytes(file).Length == 3, "Reading never replaces a store that cannot be opened");
            Assert(damaged.Set("x", "y") && File.ReadAllBytes(file + ".unreadable").Length == 3, "It is kept aside when a new one is made");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        using var debrid = new DebridClient(store);
        using var doc = JsonDocument.Parse(debrid.StatusJson());
        Assert(doc.RootElement.TryGetProperty("rd", out _), "debridStatus has rd");
        Assert(doc.RootElement.TryGetProperty("tb", out _), "debridStatus has tb");
        Assert(doc.RootElement.TryGetProperty("scrapers", out _), "debridStatus has scrapers");
    }

    private static void TestUpdaterValidation()
    {
        using (var manifest = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "app", "version.json"))))
        {
            var required = manifest.RootElement.GetProperty("platforms").GetProperty("windows")
                .GetProperty("package").GetString();
            Assert(Version.TryParse(Bridge.PackageVersion, out var installed) &&
                installed >= Version.Parse(required!), "Windows bridge must meet the bundled updater requirement");
            Console.WriteLine($"Updater: installed={Bridge.PackageVersion} required={required}");
        }
        UpdateTests.Run(Assert);
    }

    private static void TestWindowsAudioPipeline()
    {
        Assert(MpvPlayer.NormalizeAudioMode("OBJECTS") == "objects", "Object mode is opt-in");
        ObjectEvidenceTests.Run(Assert);
        SurroundTests.Run(Assert);
        SurroundEngineTests.Run(MpvNative.Default.Value, Assert);
        SurroundEngineTests.Speech(MpvNative.Default.Value, Assert);
        // Eight underruns in ten seconds stop it; the same number over a longer time does not
        var close = new Queue<long>();
        for (int i = 1; i <= 7; i++) Assert(!MpvPlayer.CountUnderrun(close, i * 1000), "Seven underruns are tolerated");
        Assert(MpvPlayer.CountUnderrun(close, 8000), "The eighth in ten seconds stops surround");
        var apart = new Queue<long>();
        for (int i = 1; i <= 40; i++) Assert(!MpvPlayer.CountUnderrun(apart, i * 2000), "Rare underruns are tolerated");
        const string profile = "Dolby TrueHD + Dolby Atmos · LFE+15 objects · DialNorm -31 dB";
        Assert(MpvPlayer.RenderedObjectCount("truehd", "orender", profile, 2) == 15, "TrueHD binaural object count");
        Assert(MpvPlayer.RenderedObjectCount("eac3", "orender", "Dolby Digital Plus · LFE+11 objects", 2) == 11, "DD+ JOC binaural object count");
        Assert(MpvPlayer.RenderedObjectCount("truehd", "truehd", profile, 2) == 0, "Native PCM does not imply rendering");
        Assert(MpvPlayer.RenderedObjectCount("truehd", "orender", profile, 12) == 0, "A speaker layout is not headphone output");
        Assert(MpvPlayer.RenderedObjectCount("truehd", "orender", "Dolby Atmos", 2) == 0, "An Atmos label does not prove object decode");
        Assert(MpvPlayer.RenderedObjectCount("ac3", "orender", profile, 2) == 0, "Ignore non-Atmos codecs");
        Assert(MpvPlayer.RenderedObjectCount("eac3", "orender", null, 2) == 0, "Wait for a decoded profile");
        string untrusted = Path.GetTempFileName();
        try
        {
            bool rejected = false;
            try { WindowsObjectAudio.Extract(untrusted, untrusted, untrusted); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "Reject unverified object packs before extraction");

            bool brirRejected = false;
            try { WindowsObjectAudio.VerifyBrir(untrusted); }
            catch (InvalidDataException) { brirRejected = true; }
            Assert(brirRejected, "Reject unverified Studio BRIR SOFA files");
        }
        finally { File.Delete(untrusted); }

        // Audio mode normalization
        Assert(MpvPlayer.NormalizeAudioMode(null) == "auto", "Null audio mode defaults to automatic");
        Assert(MpvPlayer.NormalizeAudioMode("INVALID") == "auto", "Unknown audio mode defaults to automatic");
        Assert(MpvPlayer.NormalizeAudioMode("SPATIAL") == "spatial", "Spatial audio mode normalized");
        Assert(MpvPlayer.NormalizeAudioMode("passthrough") == "passthrough", "Passthrough audio mode normalized");
        Assert(MpvPlayer.NormalizeAudioMode("hrtf") == "hrtf", "HRTF audio mode normalized");
        Assert(MpvPlayer.NormalizeAudioMode("stereo") == "stereo", "Stereo audio mode normalized");

        // Managed OpenAL Soft HRTF config creation
        string iniPath = WindowsAudioProbe.EnsureOpenAlHrtfConfig();
        Assert(File.Exists(iniPath), "Managed alsoft-hrtf.ini created");
        string iniText = File.ReadAllText(iniPath);
        Assert(iniText.Contains("drivers = wasapi") && iniText.Contains("stereo-encoding = hrtf"), "alsoft-hrtf.ini configures WASAPI + HRTF");
        Assert(Environment.GetEnvironmentVariable("ALSOFT_CONF") == iniPath, "ALSOFT_CONF points to managed alsoft-hrtf.ini");

        // Native Windows COM endpoint + Spatial Audio probe (must never throw even in headless/sandbox sessions)
        var probe = WindowsAudioProbe.Probe();
        Assert(!string.IsNullOrWhiteSpace(probe.FriendlyName), "WindowsAudioProbe returns non-empty endpoint name");
        Console.WriteLine($"AudioProbe: endpoint=\"{probe.FriendlyName}\" spatial={probe.SpatialActive} format={probe.SpatialFormat} dynObj={probe.MaxDynamicObjects} mask=0x{probe.StaticChannelMask:X}");

        // Audio output telemetry formatting (must report actual backend & never fabricate unverified channels/HRTF)
        var spatialOn = new WindowsAudioProbe.AudioEndpointInfo("id", "RIG 900 MAX", true, 116, 0x3FFF, true);
        var spatialOff = new WindowsAudioProbe.AudioEndpointInfo("id", "AKG N700NC", false, 0, 0x3, false);
        var rig = spatialOn with { SpatialFormat = "Off" };
        var hdmi = rig with { FormFactor = 9, Bitstreams = "ac3,eac3" };
        Assert(MpvPlayer.CanCompareAtmos(rig, false) && !MpvPlayer.CanCompareAtmos(hdmi, false)
            && !MpvPlayer.CanCompareAtmos(rig, true), "Temporary Atmos comparisons stop on HDMI and Live TV");
        Assert(WindowsAudioProbe.AutomaticMode(hdmi, true, false) == "passthrough", "HDMI carriers take precedence");
        Assert(WindowsAudioProbe.AutomaticMode(hdmi with { Bitstreams = "" }, true, false) == "spatial", "No speculative HDMI bitstream");
        Assert(WindowsAudioProbe.AutomaticMode(rig, true, false) == "objects", "USB headphone receiver");
        Assert(WindowsAudioProbe.AutomaticMode(rig with { FormFactor = 1, FriendlyName = "Speakers (RIG-900 MAX HX)" }, true, false) == "objects", "RIG-900 USB dock");
        Assert(WindowsAudioProbe.AutomaticMode(spatialOff with { FormFactor = 3, SpatialFormat = "Off" }, true, false) == "objects", "Bluetooth headphones");
        Assert(WindowsAudioProbe.AutomaticMode(rig, false, false) == "spatial", "No pack");
        Assert(WindowsAudioProbe.AutomaticMode(rig, true, true) == "spatial", "No objects for Live TV");
        Assert(WindowsAudioProbe.AutomaticMode(spatialOn, true, false) == "spatial", "Avoid double spatialization");
        Assert(MpvPlayer.BassFilter(0) == "" && MpvPlayer.BassFilter(3).Contains("volume=-3dB,bass=f=90"), "Bass headroom");
        string s1 = MpvPlayer.FormatAudioOutputSummary("spatial", "wasapi", "7.1", "float", 48000);
        Assert(s1.Contains("7.1 32-bit float 48 kHz") && !s1.Contains("obj"), "Endpoint capacity never reported as movie objects");
        string s2 = MpvPlayer.FormatAudioOutputSummary("spatial", "wasapi", "7.1", "float", 48000);
        Assert(s2 == s1, "WASAPI channel output is independent of endpoint capability");
        Assert(WindowsAudioProbe.FormatName("{1459ac38-3875-49bf-bb59-0fe80f4d395d}") == "Dolby Atmos for Headphones", "Detect Atmos headphones");
        Assert(WindowsAudioProbe.FormatName("{4C81E564-C8EF-4AD9-9F2C-9EF995533790}") == "Dolby Atmos for Speakers", "Distinguish Atmos speakers");
        Assert(WindowsAudioProbe.FormatName("") == "Off" && WindowsAudioProbe.FormatName(null) == "Unknown", "Distinguish disabled and unavailable formats");
        Assert(MpvPlayer.AudioDelivery("float", true, 6, 6) == "PCM · No Atmos objects", "5.1 PCM keeps channels only");
        Assert(MpvPlayer.AudioDelivery("float", true, 8, 6).Contains("downmix"), "Flag downmix");
        Assert(MpvPlayer.AudioDelivery("spdif-truehd", true, 8, 2) == "Encoded bitstream", "Bitstream carriers are not downmixes");
        string s3 = MpvPlayer.FormatAudioOutputSummary("passthrough", "wasapi", "7.1", "spdif-truehd", 48000);
        Assert(s3.Contains("WASAPI Exclusive") && s3.Contains("Bitstream (TRUEHD)"), "TrueHD bitstream summary formatted");
        string s4 = MpvPlayer.FormatAudioOutputSummary("hrtf", "openal", "7.1", "s16", 48000);
        Assert(s4.Contains("OpenAL Soft") && s4.Contains("3D Binaural HRTF"), "OpenAL HRTF reported when current-ao is openal");
        string s5 = MpvPlayer.FormatAudioOutputSummary("hrtf", "wasapi", "stereo", "float", 48000);
        Assert(s5.Contains("HRTF fallback") && !s5.Contains("OpenAL Soft"), "HRTF fallback to WASAPI is reported honestly");
        string s6 = MpvPlayer.FormatAudioOutputSummary("spatial", "wasapi", "", "", 0);
        Assert(!s6.Contains("7.1") && s6.Contains("Format pending"), "Unavailable audio channel layout is never fabricated as 7.1");

        // Headphone Atmos Soundstage profiles, Omniphony v0.8.0 YAML, Dry Center, DF-EQ, BRIR, and loopback OSC 1.0
        var defStage = WindowsSoundstage.Parse(null);
        Assert(defStage.Preset == "cinema" && defStage.WidthPct == 50 && defStage.AmbiencePct == 40 && !defStage.Sphere &&
            !defStage.DryDialogue && !defStage.DiffuseFieldEq && !defStage.BrirRoom,
            "Default Soundstage is Cinema 50%/40% Wide Fronts");
        Assert(defStage.ReflectionsEnabled && defStage.ReverbEnabled && defStage.UnitScaleM is >= 3.0f and <= 4.0f,
            "Cinema Soundstage enables externalization in Omniphony's 3-4m room stage");

        var dry = WindowsSoundstage.Parse("direct");
        Assert(dry.Preset == "direct" && !dry.ReflectionsEnabled && !dry.ReverbEnabled && dry.UnitScaleM == 1.0f &&
            WindowsSoundstage.DisplayLabel(dry) == "Direct (Dry)", "Direct preset matches Omniphony's dry defaults");

        var studio = WindowsSoundstage.Parse("studio");
        var wide = WindowsSoundstage.Parse("wide");
        Assert(wide.Sphere && wide.RoomWidthM > defStage.RoomWidthM && defStage.RoomWidthM > studio.RoomWidthM,
            "Room width scales monotonically from Studio -> Cinema -> Wide Theater");
        Assert(wide.UnitScaleM > defStage.UnitScaleM && wide.ReverbLevel > defStage.ReverbLevel,
            "Stage scale and ambience grow monotonically across presets");

        // Distance-compensated reverb keeps effective reverb constant when widening stage at fixed Ambience
        var narrow20 = WindowsSoundstage.Parse("custom,30,20,cube");
        var wide20 = WindowsSoundstage.Parse("custom,80,20,sphere");
        float effNarrow = narrow20.ReverbLevel * Math.Clamp(narrow20.UnitScaleM / 1.5f, 1f, 4f);
        float effWide = wide20.ReverbLevel * Math.Clamp(wide20.UnitScaleM / 1.5f, 1f, 4f);
        Assert(Math.Abs(effNarrow - effWide) < 0.01f && wide20.ReverbLevel < narrow20.ReverbLevel,
            "Reverb level compensates for unit_scale_m so wide soundstage does not amplify vocal reverb");

        var dryWide = WindowsSoundstage.Parse("custom,100,0,cube");
        Assert(dryWide.Preset == "custom" && dryWide.ReflectionsEnabled && !dryWide.ReverbEnabled && dryWide.RoomWidthM == 14.0f,
            "Custom 100% width / 0% ambience allows wide reflections with bone-dry dialogue");

        var sweetSpot = WindowsSoundstage.Parse("custom,80,20,sphere,dry,1,virtual");
        Assert(sweetSpot.DryDialogue && sweetSpot.DiffuseFieldEq && !sweetSpot.BrirRoom &&
            WindowsSoundstage.FormatSpec(sweetSpot) == "custom,80,20,sphere,dry,1,virtual" &&
            WindowsSoundstage.DisplayLabel(sweetSpot).Contains("Dry Center") &&
            WindowsSoundstage.DisplayLabel(sweetSpot).Contains("DF-EQ"),
            "Extended Soundstage spec parses and formats Dry Center + Diffuse-Field EQ");

        var brirProf = WindowsSoundstage.Parse("cinema,50,40,cube,dry,0,brir");
        Assert(brirProf.BrirRoom && brirProf.DryDialogue &&
            WindowsSoundstage.DisplayLabel(brirProf, brirAvailable: true) == "Studio BRIR · BBC KU100 · Dry Center" &&
            !WindowsSoundstage.DisplayLabel(brirProf, brirAvailable: false).Contains("BRIR"),
            "Studio BRIR label only reports BRIR when the verified SOFA room is installed");

        var clamped = WindowsSoundstage.Parse("custom,999,-25,sphere");
        Assert(clamped.WidthPct == 100 && clamped.AmbiencePct == 0 && clamped.Sphere &&
            clamped.RoomWidthM <= 20f && clamped.RoomDepthM <= 20f && clamped.RoomHeightM <= 20f &&
            clamped.ReflectionsLevel is >= 0f and <= 1f && clamped.WallCutoffHz is >= 1000f and <= 20000f &&
            clamped.ReverbRt60S is >= 0.1f and <= 3f && clamped.ReverbSize is >= 0.5f and <= 2f,
            "Soundstage parameters always stay inside Omniphony v0.8.0 bounds");

        string yaml = WindowsSoundstage.BuildYaml(sweetSpot, 51234, "C:\\Rooms\\bbcrdlr_systemG.sofa");
        Assert(yaml.Contains("osc: true") && yaml.Contains("osc_bind: \"127.0.0.1\"") && yaml.Contains("osc_rx_port: 51234") &&
            yaml.Contains("output_mode: binaural") && yaml.Contains("hrir_source: saf") &&
            yaml.Contains("brir_sofa_path: \"C:/Rooms/bbcrdlr_systemG.sofa\"") &&
            yaml.Contains("current_layout:") && yaml.Contains("name: TBR") &&
            yaml.Contains("sphere_coordinates: true") && yaml.Contains("diffuse_field_eq: true") &&
            yaml.Contains("room_width_m: 12") && yaml.Contains("wall_cutoff_hz: 3960") &&
            yaml.Contains("rt60_low_ratio: 1.35") && yaml.Contains("rt60_high_ratio: 0.45") &&
            yaml.Contains("placement:") && yaml.Contains("name: C,") && yaml.Contains("spatialize: false"),
            "Generated Omniphony YAML matches v0.8.0 schema with Dry Center, DF-EQ, and 14-speaker BRIR layout");

        string brirYaml = WindowsSoundstage.BuildYaml(brirProf, 51234, "C:/Rooms/bbcrdlr_systemG.sofa");
        Assert(brirYaml.Contains("hrir_source: brir") && brirYaml.Contains("brir_sofa_path: \"C:/Rooms/bbcrdlr_systemG.sofa\""),
            "BRIR profile enables hrir_source: brir with verified SOFA path");

        byte[] oscPacket = WindowsSoundstage.EncodeOscOptions(sweetSpot);
        Assert((oscPacket.Length & 3) == 0 && oscPacket.Length > 128, "OSC options packet is 4-byte aligned");
        int addrNul = Array.IndexOf(oscPacket, (byte)0);
        Assert(Encoding.UTF8.GetString(oscPacket, 0, addrNul) == "/omniphony/control/options",
            "OSC packet targets Omniphony's atomic /omniphony/control/options endpoint");
        int tagStart = ((addrNul + 1) + 3) & ~3;
        int tagNul = Array.IndexOf(oscPacket, (byte)0, tagStart);
        string typeTags = Encoding.ASCII.GetString(oscPacket, tagStart, tagNul - tagStart);
        Assert(typeTags.StartsWith(",") && typeTags.Length == 1 + 32,
            "OSC options packet carries 16 (key, value) pairs");
        int argOff = ((tagNul + 1) + 3) & ~3;
        var parsedKeys = new Dictionary<string, double>();
        for (int ti = 1; ti < typeTags.Length; ti += 2)
        {
            Assert(typeTags[ti] == 's', "OSC option key is a string");
            int knul = Array.IndexOf(oscPacket, (byte)0, argOff);
            string k = Encoding.UTF8.GetString(oscPacket, argOff, knul - argOff);
            argOff = ((knul + 1) + 3) & ~3;
            double v = typeTags[ti + 1] == 'i'
                ? BinaryPrimitives.ReadInt32BigEndian(oscPacket.AsSpan(argOff, 4))
                : BinaryPrimitives.ReadSingleBigEndian(oscPacket.AsSpan(argOff, 4));
            argOff += 4;
            parsedKeys[k] = v;
        }
        Assert(argOff == oscPacket.Length && parsedKeys.Count == 16 &&
            Math.Abs(parsedKeys["binaural_unit_scale_m"] - sweetSpot.UnitScaleM) < 0.001 &&
            parsedKeys["binaural_sphere_coordinates"] == 1 &&
            parsedKeys["binaural_diffuse_field_eq"] == 1 &&
            Math.Abs(parsedKeys["reflections_room_width_m"] - sweetSpot.RoomWidthM) < 0.001 &&
            parsedKeys["reflections_enabled"] == 1 &&
            Math.Abs(parsedKeys["reverb_rt60_s"] - sweetSpot.ReverbRt60S) < 0.001 &&
            parsedKeys["reverb_enabled"] == 1,
            "OSC options packet decodes all 16 Omniphony v0.8.0 binaural keys and values accurately");

        // Real loopback UDP round-trip test for live Soundstage, Dry Center placement, and HRIR/BRIR OSC delivery
        using (var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            rx.Client.ReceiveTimeout = 1000;
            int port = ((IPEndPoint)rx.Client.LocalEndPoint!).Port;
            Assert(WindowsSoundstage.SendLiveOsc(port, sweetSpot, "C:/Rooms/bbcrdlr_systemG.sofa"), "Loopback OSC SendLiveOsc succeeds");
            IPEndPoint? from = null;
            byte[] got1 = rx.Receive(ref from);
            byte[] got2 = rx.Receive(ref from);
            byte[] got3 = rx.Receive(ref from);
            Assert(got1.SequenceEqual(oscPacket), "Loopback UDP receives exact /omniphony/control/options packet");
            Assert(got2.SequenceEqual(WindowsSoundstage.EncodeOscPlacementLayout(true)), "Loopback UDP receives Dry Center placement packet");
            Assert(got3.SequenceEqual(WindowsSoundstage.EncodeOscHrirSource(false, "C:/Rooms/bbcrdlr_systemG.sofa")), "Loopback UDP receives HRIR source packet");
        }
    }

    private static void TestWindowsVideoPipeline()
    {
        // SDR gamut mapping & explicit signaling vs manual projector override
        Assert(MpvPlayer.NormalizeSdrGamut(null) == "bt709", "Null gamut defaults to bt709");
        Assert(MpvPlayer.NormalizeSdrGamut("bt2020") == "bt2020", "bt2020 manual override normalized");
        Assert(MpvPlayer.NormalizeSdrGamut("bt2020_signaled") == "bt2020_signaled", "bt2020_signaled normalized");
        Assert(MpvPlayer.NormalizeSdrGamut("P3") == "p3", "p3 gamut normalized");
        Assert(MpvPlayer.MpvTargetPrimForGamut("bt2020") == "bt.2020", "bt2020 maps to target-prim=bt.2020");
        Assert(MpvPlayer.MpvTargetPrimForGamut("bt2020_signaled") == "bt.2020", "bt2020_signaled maps to target-prim=bt.2020");
        Assert(MpvPlayer.MpvTargetPrimForGamut("p3") == "display-p3", "p3 maps to target-prim=display-p3");
        Assert(MpvPlayer.MpvTargetPrimForGamut("bt709") == "bt.709", "bt709 maps to target-prim=bt.709");
        Assert(MpvPlayer.UsesSignaledColorspaceHint("p3"), "Display-P3 enables target-colorspace-hint signaling");
        Assert(MpvPlayer.UsesSignaledColorspaceHint("bt2020_signaled"), "BT.2020 signaled enables target-colorspace-hint");
        Assert(!MpvPlayer.UsesSignaledColorspaceHint("bt2020"), "BT.2020 manual projector override keeps untagged SDR");
        Assert(!MpvPlayer.UsesSignaledColorspaceHint("bt709"), "Rec.709 keeps standard SDR");

        // Confirmed DXGI swapchain log parsing
        string scFmt = "", scCsp = "";
        MpvPlayer.ParseSwapchainLogLine("vo/gpu-next/libplacebo",
            "New swap chain configuration received from hint: format: R10G10B10A2_UNORM, color space: RGB_FULL_G22_NONE_P2020.",
            ref scFmt, ref scCsp);
        Assert(scFmt == "R10G10B10A2_UNORM" && scCsp == "RGB_FULL_G22_NONE_P2020", "Swapchain hint format & colorspace parsed");
        Assert(MpvPlayer.FormatConfirmedSwapchain("", "") == "Swapchain unverified", "Unverified swapchain reported honestly");

        Assert(MpvPlayer.OutputPeak(75, true) == 0, "Neutral DV leaves peak selection to mpv");
        Assert(MpvPlayer.OutputPeak(60, true) > 100 && MpvPlayer.OutputPeak(85, true) < 100,
            "Manual DV paper white works on both sides of neutral");
        Assert(MpvPlayer.OutputPeak(75, false) == 135, "Custom curve retains projector target");
        // Paper White -> libplacebo target-peak curve (brighter SDR for 0.6-gain screens)
        Assert(MpvPlayer.TargetPeakForPaperWhite(60) == 203, "60% paper white maps to 203 nits");
        Assert(MpvPlayer.TargetPeakForPaperWhite(75) == 135, "75% paper white maps to 135 nits");
        Assert(MpvPlayer.TargetPeakForPaperWhite(90) == 80, "90% paper white maps to 80 nits");
        Assert(MpvPlayer.TargetPeakForPaperWhite(80) < MpvPlayer.TargetPeakForPaperWhite(75), "Higher paper white lowers target-peak");

        // HDR / Dolby Vision source detection (including DV Profile 5 colormatrix)
        Assert(MpvPlayer.DetectHdrKind("pq", "dolbyvision", 1.0) == "Dolby Vision", "DV colormatrix detected");
        Assert(MpvPlayer.DetectHdrKind("pq", "bt.2020-ncl", 10.0) == "HDR10", "PQ detected as HDR10");
        Assert(MpvPlayer.DetectHdrKind("pq", "bt.2020-ncl", 10.0, 7) == "Dolby Vision", "Profile 7 with PQ matrix");
        Assert(MpvPlayer.DetectHdrKind("pq", "dolbyvision", 10.0, 7, true) == "HDR10", "Profile 7 base layer");
        Assert(MpvPlayer.DetectHdrKind("pq", "dolbyvision", 10.0, 5, true) == "Dolby Vision", "No base override on Profile 5");
        Assert(MpvPlayer.DetectHdrKind("hlg", "bt.2020-ncl", 1.0) == "HLG", "HLG detected");
        Assert(MpvPlayer.DetectHdrKind("bt.1886", "bt.709", 1.0) == "", "SDR returns empty hdr kind");

        // Exact RgbToneMap HDR trim GLSL + 3-tier SDR Cinema Enhancement GLSL generation
        string glsl = WindowsSdrShader.BuildHdrTrimGlsl(2, 1, 20);
        Assert(glsl.Contains("//!HOOK OUTPUT") && glsl.Contains("float uShadows = 1.7;"), "HDR GLSL encodes shadow lift 2*0.85");
        Assert(glsl.Contains("float uMid = 0.4;"), "HDR GLSL encodes midtone trim +1*0.40");
        Assert(glsl.Contains("float uGamma = 0.9091;"), "HDR GLSL encodes gamma trim 20/22");

        Assert(WindowsSdrShader.ResolveTier("perf") == WindowsSdrShader.TierPerformance, "perf tier resolves to 1");
        Assert(WindowsSdrShader.ResolveTier("high") == WindowsSdrShader.TierHigh, "high tier resolves to 2");
        Assert(WindowsSdrShader.ResolveTier("pro") == WindowsSdrShader.TierCinemaPro, "pro tier resolves to 3");
        Assert(WindowsSdrShader.ResolveTier("auto") == WindowsSdrShader.TierCinemaPro, "auto tier resolves to Cinema Pro on desktop");
        string sdrT1 = WindowsSdrShader.BuildSdrEnhanceGlsl(50, 50, 40, 60, WindowsSdrShader.TierPerformance);
        string sdrT2 = WindowsSdrShader.BuildSdrEnhanceGlsl(50, 50, 40, 60, WindowsSdrShader.TierHigh);
        string sdrT3 = WindowsSdrShader.BuildSdrEnhanceGlsl(50, 50, 40, 60, WindowsSdrShader.TierCinemaPro);
        Assert(sdrT1.Contains("Performance (Tier 1)") && sdrT1.Contains("halfStep"), "Tier 1 SDR shader uses 2-tap diagonal CAS");
        Assert(sdrT2.Contains("High (Tier 2)") && sdrT2.Contains("smoothSkin"), "Tier 2 SDR shader uses 5-tap skin-protected CAS");
        Assert(sdrT3.Contains("Cinema Pro (Tier 3)") && sdrT3.Contains("coherence") && sdrT3.Contains("structure"), "Tier 3 SDR shader uses 9-tap isotropic CAS + structure");
        Assert(sdrT1 != sdrT2 && sdrT2 != sdrT3, "All 3 SDR enhancement quality tiers generate distinct shaders");

        // GPU probe classification & single-pass 4K HDR/DV pipeline guards
        Assert(WindowsGpuProbe.ClassifyLowPowerIntegrated("AMD Radeon(TM) Graphics", 512), "Ryzen 7945HX generic AMD Radeon(TM) Graphics classified as low-power iGPU");
        Assert(WindowsGpuProbe.ClassifyLowPowerIntegrated("AMD Radeon(TM) Graphics", 2048), "AMD Radeon(TM) Graphics with 2GB BIOS UMA still classified as low-power iGPU");
        Assert(WindowsGpuProbe.ClassifyLowPowerIntegrated("AMD Radeon 610M", 512), "Radeon 610M classified as low-power iGPU");
        Assert(WindowsGpuProbe.ClassifyLowPowerIntegrated("Intel(R) UHD Graphics 770", 128), "Intel UHD classified as low-power iGPU");
        Assert(!WindowsGpuProbe.ClassifyLowPowerIntegrated("AMD Radeon 780M Graphics", 512), "Radeon 780M keeps full GPU path");
        Assert(!WindowsGpuProbe.ClassifyLowPowerIntegrated("NVIDIA GeForce RTX 4070", 12288), "Discrete RTX keeps full GPU path");
        var hybrid = new List<WindowsGpuProbe.GpuInfo> {
            new("Integrated", 1, 2048, true), new("Discrete", 2, 4096, false)
        };
        var selected = WindowsGpuProbe.SelectHardware(hybrid, "Discrete");
        Assert(selected.SelectAdapter && selected.AdapterName == "Discrete", "Prefer DXGI high performance adapter on hybrid systems");
        Assert(WindowsGpuProbe.SelectHardware(hybrid, "missing") == hybrid[0] &&
            !WindowsGpuProbe.SelectHardware(new() { hybrid[0] }, "Integrated").SelectAdapter, "Unknown and single adapters keep system selection");
        var probedGpu = WindowsGpuProbe.ProbePreferred();
        Assert(!string.IsNullOrWhiteSpace(probedGpu.AdapterName), "DXGI primary GPU probe succeeds");
        Console.WriteLine($"GpuProbe: adapter=\"{probedGpu.AdapterName}\" vram={probedGpu.DedicatedVramMb}MB lowPower={probedGpu.IsLowPowerIntegrated}");

        Assert(!MpvPlayer.ShouldUseHdrComputePeak(true, "Dolby Vision", false), "Dolby Vision skips redundant 4K compute-peak shader on all GPUs");
        Assert(!MpvPlayer.ShouldUseHdrComputePeak(true, "HDR10", true), "HDR10 uses single-pass pipeline on low-power iGPU");
        Assert(MpvPlayer.ShouldUseHdrComputePeak(true, "HDR10", false), "HDR10 allows adaptive compute-peak on discrete/high-CU GPU");
        Assert(!MpvPlayer.ShouldUseHdrComputePeak(false, "HDR10", false), "Fixed mode disables compute-peak on all GPUs");
        Assert(!MpvPlayer.ShouldUseInterpolation("seamless", true), "Low-power iGPU disables 60fps 4K temporal interpolation in seamless mode");
        Assert(MpvPlayer.ShouldUseInterpolation("seamless", false), "Discrete/high-CU GPU enables interpolation in seamless mode");
        Assert(!MpvPlayer.ShouldUseInterpolation("off", false), "AFR off disables interpolation");
        Assert(Math.Abs(MpvPlayer.ParseVoPassesMs("{\"fresh\":[{\"avg\":4250000},{\"avg\":3550000}]}") - 7.8) < 0.01, "ParseVoPassesMs sums fresh pass nanoseconds to ms");
        Assert(WindowsSdrShader.ResolveTier("auto", true) == WindowsSdrShader.TierPerformance, "SDR Cinema Auto selects Tier 1 on low-power iGPU");
        Assert(WindowsSdrShader.ResolveTier("auto", false) == WindowsSdrShader.TierCinemaPro, "SDR Cinema Auto selects Tier 3 on discrete/high-CU GPU");

        // AFR mode normalization & Windows refresh-rate candidate table + safe no-op restore
        Assert(MpvPlayer.NormalizeAfrMode(null) == "seamless", "Windows AFR defaults to seamless");
        Assert(MpvPlayer.NormalizeAfrMode("always") == "always", "AFR always normalized");
        Assert(MpvPlayer.NormalizeAfrMode("off") == "off", "AFR off normalized");
        var c23976 = WindowsDisplayRefresh.CandidateFrequencies(23.976);
        Assert(c23976.Length >= 2 && c23976[0] == 23 && c23976[1] == 24, "23.976fps prefers 23 Hz then 24 Hz");
        var c24 = WindowsDisplayRefresh.CandidateFrequencies(24.0);
        Assert(c24.Length >= 2 && c24[0] == 24 && c24[1] == 23, "24.0fps prefers 24 Hz then 23 Hz");
        var c50 = WindowsDisplayRefresh.CandidateFrequencies(50.0);
        Assert(c50.Length >= 1 && c50[0] == 50, "50fps prefers 50 Hz");
        using var afr = new WindowsDisplayRefresh();
        Assert(!afr.IsSwitched && afr.Restore(), "Unswitched WindowsDisplayRefresh Restore returns true");
    }

    private static void TestHdrDropProtection()
    {
        Assert(MpvPlayer.ResolveAfr("auto", true) == "off", "Integrated GPU defaults to audio timing");
        Assert(MpvPlayer.ResolveAfr("auto", false) == "seamless", "Faster GPU retains display sync");
        Assert(MpvPlayer.ResolveAfr("always", true) == "always" && MpvPlayer.ResolveAfr("seamless", true) == "seamless",
            "Honor explicit frame-rate selection");
        Assert(MpvPlayer.ParseVoPassesMs("""{"fresh":[{"avg":2500000}],"redraw":[{"avg":1200000}]}""", "redraw") == 1.2,
            "Redraw timing independently measured");

        SdrTests.Run(Assert);

        var recovery = new WindowsDropGuard();
        Assert(recovery.AdvanceSdr(1, false, true, adaptive: true) &&
            recovery.Sdr == WindowsDropGuard.SdrStage.Performance, "Reduce metering before suspending SDR color");
        void Smooth(int seconds)
        {
            for (int i = 1; i <= seconds * 2; i++) recovery.SustainedDrops(i * 500, i * .5, 0);
        }
        Smooth(29);
        Assert(!recovery.TryRecover(), "Brief smooth interval does not restore settings");
        recovery.RestartSampling();
        Smooth(35);
        Assert(recovery.TryRecover() && recovery.Sdr == WindowsDropGuard.SdrStage.Original, "Recover SDR after 30 smooth seconds");
        recovery.AdvanceSdr(1, false, true);
        Smooth(35);
        Assert(!recovery.TryRecover(), "Repeated pressure does not cause an endless retry loop");
        recovery.Reset();
        recovery.Advance(false, false, canSimplify: true);
        Smooth(35);
        Assert(recovery.TryRecover() && recovery.Current == WindowsDropGuard.Stage.Original, "New playback permits HDR recovery");

        var guard = new WindowsDropGuard();
        Assert(!guard.AdvanceSdr(0, false, false), "No SDR fallback with enhancement off");
        Assert(guard.AdvanceSdr(3, true, true) && guard.Sdr == WindowsDropGuard.SdrStage.High,
            "Cinema Pro first switches to High");
        Assert(guard.AdvanceSdr(2, true, true) && guard.Sdr == WindowsDropGuard.SdrStage.Performance,
            "High then switches to Performance");
        Assert(guard.AdvanceSdr(1, true, true) && guard.Sdr == WindowsDropGuard.SdrStage.ColorOnly,
            "Keep color and skip neighborhood filters");
        Assert(guard.AdvanceSdr(1, false, true) && guard.Sdr == WindowsDropGuard.SdrStage.Paused &&
            !guard.AdvanceSdr(1, false, true), "Persistent SDR drops stop optional processing once");
        Assert(!guard.Temporary709 && guard.Current == WindowsDropGuard.Stage.Original,
            "SDR fallback never changes HDR state or gamut");
        guard.RestoreSdr();
        Assert(guard.Sdr == WindowsDropGuard.SdrStage.Original && guard.AdvanceSdr(1, true, false) &&
            guard.Sdr == WindowsDropGuard.SdrStage.Paused, "Manual adjustment retries SDR and skips empty color stage");
        guard.Reset();
        Assert(guard.Sdr == WindowsDropGuard.SdrStage.Original, "New video clears SDR fallback");
        string luma = WindowsSdrShader.BuildLuma(42, 69);
        Assert(luma.Contains("//!HOOK LUMA") && luma.Contains("42.0 * 0.01") && luma.Contains("69.0 * 0.01"),
            "Native luma shader honors detail and de-banding sliders");
        long ticks = 100;
        double position = 0;
        int drops = 0;
        bool Feed(int samples, int rate, bool lut = true, bool allow709 = true)
        {
            bool changed = false;
            for (int i = 0; i < samples; i++)
                changed |= guard.SustainedDrops(ticks += 500, position += .5, drops += rate) && guard.Advance(lut, allow709);
            return changed;
        }
        Assert(!Feed(7, 10) && !Feed(4, 1) && !Feed(4, 0), "Ignore startup and isolated spike");
        Assert(!Feed(4, 1), "One bad interval keeps original picture");
        position += 90;
        Assert(!Feed(8, 1), "Seek resets grace and consecutive intervals");
        Assert(Feed(8, 1) && guard.Current == WindowsDropGuard.Stage.WideLut, "Sustained drops activate wide LUT first");
        Assert(!Feed(20, 0), "Stable LUT stays active");
        Assert(Feed(10, 1) && guard.Current == WindowsDropGuard.Stage.Rec709, "Prolonged drops allow temporary Rec.709");
        Assert(!Feed(20, 1), "No oscillation after fallback");
        guard.Reset();
        Assert(guard.Current == WindowsDropGuard.Stage.Original, "Next playback starts with saved gamut");
        Assert(Feed(18, 1, true, false) && !Feed(20, 1, true, false) &&
            guard.Current == WindowsDropGuard.Stage.WideLut, "Wide-only protection never switches gamut");
        guard.Reset();
        Assert(!Feed(20, 1, false, false), "Unsupported input stays native when gamut locked");
        guard.Reset();
        Assert(Feed(18, 1, false) && guard.Current == WindowsDropGuard.Stage.Rec709,
            "Unsupported input bypasses the PQ LUT");
        // Continue measuring even after falling back to Rec.709. DV always
        // retains native reshaping and never enters the conversion LUT stage.
        bool FeedDv(bool allow709, bool trims)
        {
            bool changed = false;
            for (int i = 0; i < 16; i++)
                changed |= guard.SustainedDrops(ticks += 500, position += .5, ++drops) && guard.Advance(false, allow709, true, trims);
            return changed;
        }
        Assert(guard.Temporary709 && FeedDv(true, true) && guard.Efficient && guard.Temporary709,
            "DV continues adapting in temporary Rec.709");
        Assert(FeedDv(true, true) && guard.Current == WindowsDropGuard.Stage.Neutral && guard.Temporary709,
            "Persisting drops pause optional trims without changing resolution or gamut");
        Assert(!FeedDv(true, true), "No oscillation in the final fallback");
        guard.ResumeTrims();
        Assert(guard.Current == WindowsDropGuard.Stage.Efficient && guard.Temporary709, "Live adjustment restores controls, keeps fallback gamut");
        Assert(!Feed(7, 0), "Warm up after manual adjustment");
        for (int i = 1; i <= 12; i++)
        {
            if (i % 4 == 0) drops++;
            bool sustained = guard.SustainedDrops(ticks += 500, position += .5, drops);
            Assert(sustained == (i == 12), "Persistent lower-rate drops need three consecutive windows");
        }
        guard.Reset();
        Assert(FeedDv(false, false) && guard.Efficient && !guard.Temporary709 && !FeedDv(false, false),
            "Native Rec.709 and locked wide gamut adapt without unnecessary stages");
        Assert(MpvPlayer.DescribeSurface("""{"w":3840,"h":2160,"mt":280,"mb":280}""",3840,1600)
            == "3840 × 2160 · 1:1", "Letterboxing keeps original pixels");
        Assert(MpvPlayer.DescribeSurface("""{"w":1920,"h":1080}""",3840,2160).EndsWith("downscaled"),
            "Render resolution follows surface, not file");
        Assert(MpvPlayer.DescribeSurface("""{"w":3840,"h":2160,"ml":-40}""",3840,2160).EndsWith("cropped"),
            "Report cropped frames separately");
        Assert(MpvPlayer.DescribeSurface("{}",3840,2160) == "", "No false native label before first frame");
        var stages = MpvPlayer.FormatGpuPasses("""{"fresh":[{"desc":"reshaping, color encoding","avg":8200000}],"redraw":[{"desc":"blend","avg":1230000}]}""");
        Assert(stages.Length == 2 && stages[0].Contains("reshaping, color encoding") && stages[1].StartsWith("redraw"),
            "Report fused render stages once, separately from redraws");
        Assert(Math.Abs(WindowsHdrLut.Nits(.50807842) - 100) < .01, "PQ reference white decodes to 100 nits");
        using var cube = new WindowsHdrLut();
        var settings = new WindowsHdrLut.Settings(135, true, 0, 0, 22);
        string file = cube.GetPath(settings);
        string[] lines = File.ReadAllLines(file);
        Assert(lines.Length == 33*33*33 + 1 && lines[0] == "LUT_3D_SIZE 33", "Full 33-cube in Adobe order");
        Assert(lines[1] == "0.000000 0.000000 0.000000" && lines[^1] == "1.000000 1.000000 1.000000",
            "LUT preserves black and white");
        Assert(cube.GetPath(settings) == file && cube.GetPath(settings with { Mid = 1 }) != file,
            "Cache identical trim and reload changes");
        var outputTrim = settings with { OutputTrim = true, Peak = 0, P3 = false };
        string[] trimLines = File.ReadAllLines(cube.GetPath(outputTrim));
        Assert(trimLines[1] == "0.000000 0.000000 0.000000" &&
            trimLines[(trimLines.Length / 2)] == "0.500000 0.500000 0.500000" &&
            trimLines[^1] == "1.000000 1.000000 1.000000", "Neutral output LUT preserves encoded SDR without tone mapping twice");
        string[] colors = File.ReadAllLines(cube.GetPath(outputTrim with { Contrast = 100, Vibrance = 100 }));
        Assert(colors.Length == trimLines.Length && colors[1] == trimLines[1] && colors[^1] == trimLines[^1] &&
            colors[1 + 8 * (1 + 33 + 33*33)] != trimLines[1 + 8 * (1 + 33 + 33*33)], "SDR color LUT retains black and white and adjusts contrast");
        using var reference = new StreamReader(typeof(WindowsHdrLut).Assembly.GetManifestResourceStream("AuraTV.SdrReference.csv")!);
        reference.ReadLine();
        int levels = 0;
        while (reference.ReadLine() is string row)
        {
            var v = row.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var color = WindowsHdrLut.SdrColor(new(v[0]), (int)v[1], 0, (int)v[2]);
            Assert(Math.Abs(Math.Pow(color.X, 2.2) - v[3]) < 1e-5 && color.X == color.Y && color.Y == color.Z, "Shared SDR curve " + row);
            levels++;
        }
        Assert(levels == 24, "Shared SDR reference complete");
        string split = WindowsSdrShader.BuildSdrEnhanceGlsl(0, 90, 0, 0, 1, 60, split: true);
        string full = WindowsSdrShader.BuildSdrEnhanceGlsl(0, 0, 0, 0, 1, 100);
        Assert(split.Contains("uv.x >= 0.5") && split.Contains("//!SAVE AURASCENE") &&
            !full.Contains("uv.x >= 0.5") && !full.Contains("//!SAVE AURASCENE") && full.Contains("float brightness = 1;"),
            "Projector split and full brightness-only shader");
        Assert(cube.GetPath(settings) != file, "Repeated LUT changes never reuse a stale mpv path");
        var tint = WindowsHdrLut.SdrColor(new(.15f,.28f,.40f), 0, 100);
        Assert(tint.X < MathF.Pow(.15f, 1/2.2f) && tint.Z > MathF.Pow(.40f, 1/2.2f), "SDR vibrance separates muted colors");
        var gray = WindowsHdrLut.SdrColor(new(.25f), 100, 100);
        Assert(gray.X == gray.Y && gray.Y == gray.Z, "SDR gray stays neutral");
        Assert(WindowsHdrLut.ApplyTrim(new(.05f), outputTrim with { Shadows = 2 }).X >
            WindowsHdrLut.ApplyTrim(new(.05f), outputTrim).X, "Output LUT honors the shadow control");
        float previous = -1;
        for (int i = 0; i <= 1023; i++)
        {
            var rgb = WindowsHdrLut.Map(new(WindowsHdrLut.Nits(i / 1023.0)), settings);
            if (!(rgb.X >= previous && rgb.X <= 1 && rgb.X == rgb.Y && rgb.X == rgb.Z))
                throw new Exception("HDR grayscale ramp must be neutral and monotonic at " + i);
            previous = rgb.X;
        }
        Assert(previous == 1, "Full PQ ramp reaches peak");
    }

    private static void TestSubtitleDrawing()
    {
        foreach (string? text in new[] { "subrip", "ass", "webvtt", "mov_text", "text", "", null })
            Assert(!MpvPlayer.IsPictureSubtitle(text), "Only the page draws text subtitles: " + text);
        foreach (string picture in new[] { "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle" })
            Assert(MpvPlayer.IsPictureSubtitle(picture), "mpv draws picture subtitles: " + picture);
    }

    [System.Runtime.InteropServices.DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, nint input, uint inputSize, out uint output, uint outputSize);

    private static uint ExecutionState()
    {
        const int systemExecutionState = 16;
        Assert(CallNtPowerInformation(systemExecutionState, 0, 0, out uint state, sizeof(uint)) == 0, "Read the display requests");
        return state;
    }

    /// <summary>Multiview's second player beside the first, opened and closed again and again: nothing of it may stay.</summary>
    private static void TestMultiviewTiles()
    {
        var gpu = WindowsGpuProbe.ProbePreferred();
        var options = WindowsTile.Options("Agent/1", gpu).ToDictionary(o => o.Item1, o => o.Item2);
        Assert(options["audio"] == "no" && options["ao"] == "null" && options["input-media-keys"] == "no", "A tile has no sound and no media keys");
        Assert(WindowsTile.Why(-15) == "decoder" && WindowsTile.Why(-13) == "stream", "A tile says what stopped it");
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "mpv-2.dll"))) return;

        string dir = Path.Combine(Path.GetTempPath(), "aura-tile-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string clip = Path.Combine(dir, "tile.y4m");
            using (var fs = File.Create(clip))
            {
                fs.Write(Encoding.ASCII.GetBytes("YUV4MPEG2 W64 H64 F24:1 Ip A1:1 C420jpeg\n"));
                byte[] frame = new byte[64 * 64 * 3 / 2];
                Array.Fill(frame, (byte)128);
                for (int i = 0; i < 24 * 60; i++) { fs.Write("FRAME\n"u8); fs.Write(frame); }
            }
            using var form = new Form { ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                Location = new System.Drawing.Point(-32000, -32000), ClientSize = new System.Drawing.Size(512, 256) };
            form.CreateControl();
            _ = form.Handle;
            void Pump(Func<bool> done, int ms, string what)
            {
                long until = Environment.TickCount64 + ms;
                while (!done() && Environment.TickCount64 < until) { Application.DoEvents(); Thread.Sleep(10); }
                Assert(done(), what);
            }
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            int threads = 0, handles = 0;
            for (int round = 0; round < 8; round++)
            {
                bool ready = false, gone = false;
                string failed = "";
                var panel = new Panel { Bounds = new System.Drawing.Rectangle(256, 0, 256, 256) };
                form.Controls.Add(panel);
                var tile = new WindowsTile(panel.Handle, clip, "Agent/1", gpu, why => failed = why, () => ready = true);
                Pump(() => ready || failed.Length > 0, 10000, "A tile plays in round " + round);
                Assert(failed.Length == 0 && WindowsTile.Open == 1, "One tile is open: " + failed);
                if (round == 0) { tile.Show(false); tile.Show(true); }
                tile.Close(() => gone = true);
                tile.Dispose();
                Pump(() => gone, 10000, "A closed tile lets go in round " + round);
                form.Controls.Remove(panel);
                panel.Dispose();
                Assert(WindowsTile.Open == 0, "No tile is left");
                self.Refresh();
                // The first rounds load drivers and fonts that stay
                if (round == 2) { threads = self.Threads.Count; handles = self.HandleCount; }
            }
            Thread.Sleep(300);
            self.Refresh();
            Console.WriteLine($"Multiview tiles: threads {threads} to {self.Threads.Count}, handles {handles} to {self.HandleCount}");
            Assert(self.Threads.Count <= threads + 8 && self.HandleCount <= handles + 120, "Opening and closing leaves no threads or handles behind");

            string why = "";
            var bad = new WindowsTile(form.Handle, Path.Combine(dir, "missing.ts"), "Agent/1", gpu, w => why = w, () => { });
            Pump(() => why.Length > 0, 10000, "A channel that is not there is told");
            Assert(why == "stream", "As the channel's fault: " + why);
            bool closed = false;
            bad.Close(() => closed = true);
            Pump(() => closed, 10000, "And let go");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static void TestMpvRuntimeBehavior()
    {
        string mpvDll = Path.Combine(AppContext.BaseDirectory, "mpv-2.dll");
        if (!File.Exists(mpvDll)) return;

        string tmpDir = Path.Combine(Path.GetTempPath(), "aura-mpv-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        string y4m = Path.Combine(tmpDir, "test.y4m");
        try
        {
            // Minimal 32x32 24fps 48-frame Y4M clip for real libmpv D3D11 + libplacebo runtime tests
            const int w = 32, h = 32;
            using (var fs = File.Create(y4m))
            {
                byte[] hdr = System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{w} H{h} F24:1 Ip A1:1 C420jpeg\n");
                fs.Write(hdr);
                byte[] frameHdr = System.Text.Encoding.ASCII.GetBytes("FRAME\n");
                byte[] yPlane = new byte[w * h];
                byte[] uvPlane = new byte[w * h / 2];
                Array.Fill(yPlane, (byte)128);
                Array.Fill(uvPlane, (byte)128);
                for (int i = 0; i < 48; i++)
                {
                    fs.Write(frameHdr);
                    fs.Write(yPlane);
                    fs.Write(uvPlane);
                }
            }

            using var form = new Form
            {
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                Location = new System.Drawing.Point(-32000, -32000),
                ClientSize = new System.Drawing.Size(256, 256),
                Opacity = 0.0
            };
            form.CreateControl();
            IntPtr hwnd = form.Handle;

            using var preparedEv = new ManualResetEventSlim(false);
            using var player = new MpvPlayer(hwnd, (ev, _, _) =>
            {
                if (ev == "prepared") preparedEv.Set();
            }, (_, _, _, _) => { }, () => false);

            Assert(player.IsAvailable, "Real libmpv runtime initializes cleanly");
            player.SetVolume(0.0);

            // 1. VOD SDR with signaled Display-P3 + Cinema Pro (Tier 3) shader -> live switch to Tier 2 & Tier 1
            preparedEv.Reset();
            player.OpenSession(y4m, 1);
            player.SetProperty("AURA_IS_LIVE", "0");
            player.SetProperty("AURA_SDR_GAMUT", "p3");
            player.SetProperty("AURA_SDR_TONE", "auto,75,0,22,0,0,50,50,40,60,pro");
            player.SetProperty("AURA_AUDIO_MODE", "spatial");
            player.Prepare();
            Assert(preparedEv.Wait(8000), "Real libmpv VOD session prepares within 8s");
            player.Play();
            Thread.Sleep(350);

            // mpv itself asks Windows to keep the screen on while it plays and lets go when it pauses, so Aura adds no
            // power request of its own. Windows' own record of all requests, as in powercfg /requests.
            uint playing = ExecutionState();
            player.Pause();
            Thread.Sleep(400);
            uint paused = ExecutionState();
            player.Play();
            Console.WriteLine($"Display request: playing={playing:x} paused={paused:x}");
            Assert((playing & 2) != 0, "Playing keeps the display on");
            Assert((paused & 2) == 0, "Paused lets the display sleep");

            int sess = player.ToneSession();
            Assert(sess == 1 && player.ToneMode() == "sdr", "VOD SDR session exposes tone controls");
            using (var st = JsonDocument.Parse(player.StatsJson()))
            {
                string qual = st.RootElement.TryGetProperty("sdrQuality", out var qp) ? (qp.GetString() ?? "") : "";
                string color = st.RootElement.TryGetProperty("sdrColor", out var cp) ? (cp.GetString() ?? "") : "";
                string buf = st.RootElement.TryGetProperty("sdrBuffer", out var bp) ? (bp.GetString() ?? "") : "";
                Assert(qual.Contains("Cinema Pro (Tier 3)"), "Stats report active Cinema Pro (Tier 3) GPU shader");
                Assert(color.Contains("Display-P3 G2.2 (Signaled)"), "Stats report requested Display-P3 Signaled gamut");
                Console.WriteLine($"MpvRuntime VOD: color=\"{color}\" swapchain=\"{buf}\" qual=\"{qual}\"");
            }

            Assert(player.AdjustTone(sess, "auto,75,0,22,0,0,50,50,40,60,high"), "Live switch to High (Tier 2) shader");
            Thread.Sleep(200);
            Assert(player.StatsJson().Contains("High (Tier 2)"), "Stats reflect High (Tier 2) shader");

            Assert(player.AdjustTone(sess, "auto,75,0,22,0,0,50,50,40,60,perf"), "Live switch to Performance (Tier 1) shader");
            Thread.Sleep(200);
            Assert(player.StatsJson().Contains("Performance (Tier 1)"), "Stats reflect Performance (Tier 1) shader");
            Assert(string.IsNullOrEmpty(player.LastShaderError), "All 3 SDR Cinema shaders compiled with zero libplacebo errors: " + player.LastShaderError);
            player.Pause();
            player.SetProperty("AURA_WIN_PICTURE", "mpv");
            player.SetProperty("AURA_WIN_BASE_LAYER", "1");
            using (var st = JsonDocument.Parse(player.StatsJson()))
            {
                Assert(st.RootElement.GetProperty("winPicture").GetString() == "mpv" &&
                    st.RootElement.GetProperty("sdrQuality").GetString() == "Off", "mpv default removes SDR enhancements");
                Assert(!st.RootElement.TryGetProperty("winBaseLayer", out _), "SDR cannot request a DV base layer");
            }
            Assert(player.ToneSession() == 0 && !player.AdjustTone(sess, "auto,75,0,22,0,0"), "mpv comparison blocks stale tone edits");
            player.SetProperty("AURA_WIN_PICTURE", "aura");
            Assert(player.ToneSession() == sess && player.StatsJson().Contains("Performance (Tier 1)"), "Comparison restores the same session and settings");
            player.SetProperty("AURA_WIN_PICTURE", "mpv");

            TestSdrPicture(player, preparedEv, tmpDir);

            // 2. Session isolation: open Live TV without setting AURA_SDR_TONE or AURA_SDR_GAMUT
            preparedEv.Reset();
            player.OpenSession(y4m, 4);
            player.SetProperty("AURA_IS_LIVE", "1");
            player.Prepare();
            Assert(preparedEv.Wait(8000), "Real libmpv Live TV session prepares within 8s");
            player.Play();
            Thread.Sleep(250);

            Assert(player.ToneSession() == 0, "Live TV session does not expose VOD tone controls");
            string liveStats = player.StatsJson();
            Assert(!liveStats.Contains("winPicture") && !liveStats.Contains("mpv default"), "Live TV clears the comparison");
            Assert(liveStats.Contains("Rec.709") && !liveStats.Contains("Display-P3"), "Live TV does not inherit VOD wide gamut");
            Assert(!liveStats.Contains("Tier 1") && !liveStats.Contains("Tier 2") && !liveStats.Contains("Tier 3"), "Live TV does not inherit VOD SDR Cinema shaders");

            // 3. Audio devices & status JSON are valid during live runtime
            using (var devs = JsonDocument.Parse(player.AudioDevicesJson()))
                Assert(devs.RootElement.ValueKind == JsonValueKind.Array && devs.RootElement.GetArrayLength() >= 1, "AudioDevicesJson returns at least Auto");
            using (var astat = JsonDocument.Parse(player.AudioStatusJson()))
                Assert(astat.RootElement.TryGetProperty("spatialActive", out _), "AudioStatusJson reports Windows spatialActive");

            Assert(player.AdjustAudioStage("wide,80,60,sphere") && player.GetAudioStage() == "wide,80,60,sphere",
                "MpvPlayer AdjustAudioStage updates active soundstage");
            using (var astat2 = JsonDocument.Parse(player.AudioStatusJson()))
                Assert(astat2.RootElement.GetProperty("audioStageLabel").GetString()!.Contains("Wide Theater"),
                    "AudioStatusJson reports updated soundstage label");

            player.Close();
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    /// <summary>What the shipped mpv really draws for SDR: the neutral picture, the projector lift, and a scene meter that
    /// remembers the frame before. Everything else about these shaders is checked without a GPU.</summary>
    private static void TestSdrPicture(MpvPlayer player, ManualResetEventSlim prepared, string dir)
    {
        const int size = 256;  // Windows does not make a window narrower than about 136
        string Clip(string name, int frames, Func<int, int, byte> luma)
        {
            string path = Path.Combine(dir, name + ".y4m");
            using var fs = File.Create(path);
            fs.Write(System.Text.Encoding.ASCII.GetBytes($"YUV4MPEG2 W{size} H{size} F24:1 Ip A1:1 C420jpeg\n"));
            byte[] chroma = new byte[size * size / 2];
            Array.Fill(chroma, (byte)128);
            for (int n = 0; n < frames; n++)
            {
                fs.Write("FRAME\n"u8);
                for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) fs.WriteByte(luma(n, x));
                fs.Write(chroma);
            }
            return path;
        }
        void Open(string clip, int session, string tone)
        {
            prepared.Reset();
            player.OpenSession(clip, session);
            player.SetProperty("AURA_WIN_PICTURE", "aura");
            player.SetProperty("AURA_IS_LIVE", "0");
            player.SetProperty("AURA_SDR_GAMUT", "bt709");
            player.SetProperty("AURA_SDR_TONE", tone);
            player.SetProperty("AURA_AFR", "off");
            player.Prepare();
            Assert(prepared.Wait(8000), "SDR picture clip prepares");
            player.TestSet("dither-depth", "no");
            player.TestSet("screenshot-high-bit-depth", "no");
            player.TestSet("keep-open", "yes");
            player.Play();
            Thread.Sleep(300);
            player.Pause();
            Thread.Sleep(200);
        }
        int shots = 0;
        int[] Row()
        {
            string png = Path.Combine(dir, $"shot{shots++}.png");
            Assert(player.TestCommand("screenshot-to-file", png, "window") >= 0, "mpv captures its output");
            using var image = new System.Drawing.Bitmap(png);
            Assert(image.Width == size, "Captured at source size: " + image.Width);
            return Enumerable.Range(0, 16).Select(i => (int)image.GetPixel(i * 16 + 8, size / 2).G).ToArray();
        }

        // Sixteen gray bars from black to white. Each must come out as the code it went in as.
        byte Bar(int i) => (byte)Math.Round(16 + 219 * i / 15.0);
        int[] want = Enumerable.Range(0, 16).Select(i => (int)Math.Round((Bar(i) - 16) * 255 / 219.0)).ToArray();
        string bars = Clip("bars", 48, (_, x) => Bar(x / 16));
        Open(bars, 2, "auto,75,0,22,0,0");
        int[] neutral = Row();
        Console.WriteLine("SDR neutral: " + string.Join(" ", neutral) + " source: " + string.Join(" ", want));
        Assert(neutral.Zip(want).All(p => Math.Abs(p.First - p.Second) <= 1), "SDR without effects leaves as it came in");
        Assert(neutral[0] == 0 && neutral[15] == 255, "Exact black and white");
        Assert(player.AdjustTone(player.ToneSession(), "auto,75,0,22,0,0,0,50,0,0,high,60"), "Projector lift applies");
        Thread.Sleep(400);
        int[] lifted = Row();
        Console.WriteLine("SDR lifted:  " + string.Join(" ", lifted));
        Assert(lifted[0] == 0 && lifted[15] == 255 && lifted.Zip(lifted.Skip(1)).All(p => p.First < p.Second), "Lift keeps black, white and every step");
        Assert(lifted.Zip(neutral).All(p => p.First >= p.Second) && lifted[7] > neutral[7] + 8, "Lift never darkens");
        using (var st = JsonDocument.Parse(player.StatsJson()))
        {
            string Stat(string key) => st.RootElement.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
            Console.WriteLine($"SDR stats: {Stat("sdrQuality")} | {Stat("sdrScene")} | {Stat("sdrSize")} | {Stat("sdrRange")} error=\"{player.LastShaderError}\"");
            Assert(Stat("sdrScene") == "Auto · running", "The scene meter runs on this mpv build: " + player.LastShaderError);
            Assert(Stat("sdrQuality").Contains("High (Tier 2)") && Stat("sdrSize") == "256 × 256 → 256 × 256" && Stat("sdrRange").Length > 0, "Stream Info names size, range and quality");
        }
        Assert(player.AdjustTone(player.ToneSession(), "auto,75,0,22,0,0,0,50,0,0,high,60,fixed") &&
            player.StatsJson().Contains("\"sdrScene\":\"Fixed\""), "Fixed turns the meter off");

        // The picture gets brighter at frame 6, too little for a scene cut. A meter without memory would jump at once.
        string step = Clip("step", 48, (n, _) => n < 6 ? (byte)102 : (byte)123);
        Open(step, 3, "auto,75,0,22,0,0");
        player.TestShader(WindowsSdrShader.BuildMeterProbe());
        double Target(byte y) => .5 + 1.5 * (Math.Sqrt(Math.Pow((y - 16) / 219.0, 2.4)) - .42426);
        double low = Target(102), high = Target(123);
        player.TestCommand("seek", "0", "absolute+exact");
        Thread.Sleep(500);
        var levels = new List<(double Time, double Level)>();
        for (int i = 0; i < 20; i++)
        {
            levels.Add((player.TestPosition, Row()[8] / 255.0));
            player.TestCommand("frame-step");
            Thread.Sleep(120);
        }
        Console.WriteLine($"Scene meter {low:0.000}->{high:0.000}: " + string.Join(" ", levels.Select(l => $"{l.Time:0.000}={l.Level:0.000}")));
        foreach (var (time, level) in levels)
        {
            int frames = (int)Math.Round(time * 24) - 5;  // frames since the change, counting the first
            double expected = frames <= 0 ? low : high - (high - low) * Math.Exp(-frames / 24.0 / .15);
            Assert(Math.Abs(level - expected) < .02, $"Scene level at {time:0.000} s is {level:0.000}, expected {expected:0.000}");
        }
        Assert(levels.Count(l => l.Level > low + .02 && l.Level < high - .02) >= 3, "The scene meter remembers the frame before");
        player.TestCommand("seek", "0", "absolute+exact");
        Thread.Sleep(500);
        Assert(Math.Abs(Row()[8] / 255.0 - low) < .02, "A seek back starts the meter again");
        player.TestSet("keep-open", "no");
        player.TestSet("dither-depth", "auto");
    }
}
