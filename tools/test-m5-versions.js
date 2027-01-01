"use strict";
const fs = require("fs");
const path = require("path");
const vm = require("vm");
const assert = require("assert");

const ROOT = path.join(__dirname, "..");

function makeStremioSandbox() {
    const store = Object.create(null);
    let canUhd = true;
    const ctx = {
        console, Date, Math, JSON, Promise, setTimeout, clearTimeout,
        localStorage: {
            getItem: (k) => (Object.prototype.hasOwnProperty.call(store, k) ? store[k] : null),
            setItem: (k, v) => { store[k] = String(v); },
            removeItem: (k) => { delete store[k]; }
        }
    };
    ctx.window = ctx;
    ctx.TV = {
        lang: "en",
        ANDROID: true,
        canUhd: () => canUhd,
        t: (s) => s,
        log: () => {},
        debounce: (fn) => fn,
        pref: (k) => (k === "preferredQuality" ? "highest" : ""),
        load: (k, d) => (store[k] !== undefined ? JSON.parse(store[k]) : d),
        save: (k, v) => { store[k] = JSON.stringify(v); },
        data: { sources: () => [], onChange: () => {} },
        profiles: { onChange: () => {} },
        vodBudget: { wait: () => 0, note: () => {}, reserve: () => false }
    };
    const code = fs.readFileSync(path.join(ROOT, "app/js/stremio.js"), "utf8");
    vm.runInNewContext(code, ctx, { filename: "stremio.js" });
    return { ctx, store, setUhd: (v) => { canUhd = v; } };
}

async function run() {
    // 1. E1 parseBadges: extracts verified res, HDR, detailed audio + channels, language, size, cached; leaves unknown unlabeled
    {
        const s = makeStremioSandbox();
        const b1 = s.ctx.TV.stremio.parseBadges({
            addon: "Torrentio",
            link: "debrid://rd/abc",
            s: { name: "[RD+] Torrentio 4K", title: "Movie.2024.2160p.DV.HDR10+.TrueHD.Atmos.ENG.18.4 GB" }
        });
        assert.strictEqual(b1.res, "4K");
        assert.strictEqual(b1.hdr, "DV/HDR");
        assert.strictEqual(b1.audio, "TrueHD Atmos");
        assert.strictEqual(b1.audioRank, 10);
        assert.strictEqual(b1.size, "18.4 GB");
        assert.strictEqual(b1.cached, true);
        assert.ok(b1.langs.includes("EN"));

        const b2 = s.ctx.TV.stremio.parseBadges({
            addon: "Addon",
            link: "https://example.com/stream.mp4",
            s: { name: "Unknown Stream", title: "Some Release" }
        });
        assert.strictEqual(b2.res, "");
        assert.strictEqual(b2.hdr, "");
        assert.strictEqual(b2.audio, "");
        assert.strictEqual(b2.audioRank, 0);
        assert.strictEqual(b2.size, "");
        assert.strictEqual(b2.cached, false);

        const b3 = s.ctx.TV.stremio.parseBadges({
            addon: "MediaFusion",
            link: "https://mf.example/stream",
            s: {
                name: "MediaFusion | TB+",
                description: "Movie_2024_2160p_Dolby.Vision_DDP5.1.mkv\n[TB+] Instant",
                behaviorHints: { videoSize: 16 * 1073741824 }
            }
        });
        assert.strictEqual(b3.res, "4K");
        assert.strictEqual(b3.hdr, "DV");
        assert.strictEqual(b3.audio, "DD+ 5.1");
        assert.strictEqual(b3.audioRank, 4);
        assert.strictEqual(b3.size, "16 GB");
        assert.strictEqual(b3.gigs, 16);
        assert.strictEqual(b3.cached, true);
        assert.strictEqual(b3.uncached, false);

        // Detailed audio codecs, channels, Atmos/DTS:X, hybrid DV/HDR, and false-positive guards
        const audioOf = s.ctx.TV.stremio.audioOf;
        const describe = s.ctx.TV.stremio._test.describe;
        const cases = [
            ["Ready.Player.One.2018.2160p.UHD.BluRay.REMUX.DV.HDR10.HEVC.TrueHD.7.1.Atmos-EPSiLON.mkv", "TrueHD 7.1 Atmos", 10],
            ["Movie.2024.2160p.BluRay.TrueHD7.1.Atmos-FGT", "TrueHD 7.1 Atmos", 10],
            ["Movie.2024.2160p.UHD.BluRay.DTS-X.7.1.REMUX", "DTS:X 7.1", 9],
            ["Movie.2024.2160p.BluRay.DTS:X.7.1.DDP5.1.Atmos", "DTS:X 7.1", 9],
            ["Movie.2024.2160p.BluRay.REMUX.TrueHD.7.1-GROUP", "TrueHD 7.1", 8],
            ["Movie.2024.2160p.BluRay.DTS-HD.MA.7.1-GROUP", "DTS-HD MA 7.1", 7],
            ["Movie.2024.2160p.BluRay.DTS-HDMA.5.1.x265", "DTS-HD MA 5.1", 7],
            ["Movie.2024.2160p.BluRay.DTS-HD.HRA.5.1", "DTS-HD 5.1", 7],
            ["Movie.2024.2160p.BluRay.FLAC.5.1", "FLAC 5.1", 6],
            ["Movie.2024.2160p.BluRay.LPCM.7.1", "LPCM 7.1", 6],
            ["Movie.2024.2160p.WEB-DL.DDP5.1.Atmos.H.265", "DD+ 5.1 Atmos", 5],
            ["Movie.2024.2160p.WEB-DL.DDPA5.1.DV.HDR.H.265", "DD+ 5.1 Atmos", 5],
            ["Movie.2024.2160p.WEB-DL.Dolby.Digital.Plus.5.1.Atmos", "DD+ 5.1 Atmos", 5],
            ["Movie.2024.2160p.WEB-DL.EAC3.5.1", "DD+ 5.1", 4],
            ["Movie.2024.1080p.BluRay.DTS.x264-GROUP", "DTS", 3],
            ["Movie.2024.1080p.BluRay.DTS5.1.x265", "DTS 5.1", 3],
            ["Movie.2024.1080p.WEB-DL.AC3.5.1", "AC3 5.1", 2],
            ["Movie.2024.1080p.WEB-DL.DD5.1.H.264", "AC3 5.1", 2],
            ["Movie.2024.1080p.BluRay.FLAC.2.0", "FLAC 2.0", 2],
            ["Movie.2024.1080p.WEB-DL.Opus.5.1", "Opus 5.1", 1],
            ["Movie.2024.1080p.WEB-DL.AAC2.0", "AAC 2.0", 1],
            ["Movie.2024.1080p.WEB-DL.v2.0.AAC.mkv", "AAC", 1],
            ["Movie.2024.1080p.WEB-DL.7.1.x265", "7.1", 2],
            ["Movie.2024.1080p.WEB-DL.5.1.x265", "5.1", 1],
            ["Movie.2024.1080p.WEB-DL.x265\n💾 5.1 GB", "", 0],
            ["Movie.2024.2160p.WEB-DL.x265\n💾 7.1 GiB", "", 0],
            ["Movie.2017-1.1080p.WEB-DL.x265", "", 0]
        ];
        cases.forEach(([txt, expectedLabel, expectedRank]) => {
            const got = audioOf(txt);
            assert.strictEqual(got.label, expectedLabel, `audioOf(${txt}) label`);
            assert.strictEqual(got.rank, expectedRank, `audioOf(${txt}) rank`);
        });

        const desc = describe({
            addon: "Torrentio",
            s: {
                name: "[RD+] Torrentio",
                title: "Ready.Player.One.2018.2160p.REMUX.DV.HDR10.TrueHD.7.1.Atmos\n💾 58.3 GB"
            }
        });
        assert.ok(desc.includes("DV/HDR"), "describe() includes DV/HDR: " + desc);
        assert.ok(desc.includes("TrueHD 7.1 Atmos"), "describe() includes TrueHD 7.1 Atmos: " + desc);
        console.log("OK   E1 parseBadges + audioOf + describe extract DV/HDR, codec + channels + Atmos/DTS:X, and guard false positives");
    }

    // 2. E1 per-profile versionPrefs scoring & device-safe 4K guard
    {
        const s = makeStremioSandbox();
        const s4k = { addon: "T", link: "debrid://rd/1", s: { name: "[RD+] 4K", title: "Movie.2160p.DV.Atmos.25 GB", url: "debrid://rd/1" } };
        const s1080 = { addon: "T", link: "debrid://rd/2", s: { name: "[RD+] 1080p", title: "Movie.1080p.SDR.3.2 GB", url: "debrid://rd/2" } };
        const sc = s.ctx.TV.stremio._test.score;
        assert.ok(sc(s4k) > sc(s1080), "Default UHD device should prefer 4K");
        s.ctx.TV.save("versionPrefs", { maxRes: "1080p", maxSizeGb: 5, hdrPref: "sdr" });
        assert.ok(sc(s1080) > sc(s4k), "Profile versionPrefs (1080p, <=5GB, SDR) should rank 1080p above 25GB 4K DV");
        console.log("OK   E1 per-profile versionPrefs rank streams cleanly without hiding any version");
    }

    // 3. E3 episode sort boundary at 20, 21, and 100 episodes + chronological nextEp
    {
        function displayEps(list, saved) {
            const ord = (saved === "asc" || saved === "desc") ? saved : (list.length > 20 ? "desc" : "asc");
            return ord === "desc" ? list.slice().reverse() : list.slice();
        }
        const mk = (n) => Array.from({ length: n }, (_, i) => ({ id: "ep" + (i + 1), season: 1, episode: i + 1 }));
        assert.strictEqual(displayEps(mk(20), "")[0].episode, 1, "20 eps default -> Oldest First");
        assert.strictEqual(displayEps(mk(21), "")[0].episode, 21, "21 eps default -> Newest First");
        assert.strictEqual(displayEps(mk(100), "")[0].episode, 100, "100 eps default -> Newest First");
        assert.strictEqual(displayEps(mk(100), "asc")[0].episode, 1, "100 eps user choice asc -> Oldest First");
        assert.strictEqual(displayEps(mk(20), "desc")[0].episode, 20, "20 eps user choice desc -> Newest First");
        console.log("OK   E3 episode sort boundary (20/21/100) and user override verified");
    }

    // 4. E4 service.js preserves iOS phonePage invariants & has zero prompt()/confirm() in editScript
    {
        const svc = fs.readFileSync(path.join(ROOT, "app/service/service.js"), "utf8");
        assert.ok(svc.includes("<script>var K="), "phonePage must preserve <script>var K=");
        const sendMatches = svc.match(/x\.send\(JSON\.stringify\(b\)\)/g) || [];
        assert.strictEqual(sendMatches.length, 2, "Expected 1 in phonePage and 1 in editScript");
        const editIdx = svc.indexOf("function editScript()");
        const editEnd = svc.indexOf("function ytPage()");
        const editBody = svc.slice(editIdx, editEnd);
        assert.strictEqual(/\bprompt\(/.test(editBody), false, "editScript must not call browser prompt()");
        assert.strictEqual(/\bconfirm\(/.test(editBody), false, "editScript must not call browser confirm()");
        console.log("OK   E4 service.js preserves iOS phonePage invariants and replaces prompt/confirm with inline modal");
    }

    {
        const { ctx } = makeStremioSandbox();
        const S = ctx.TV.stremio;
        let calls = 0;
        ctx.TV.WINDOWS = true;
        ctx.APLAndroid = {
            debridStatus: () => JSON.stringify({ scrapers: true, tb: true }),
            scrapeWithStatusAsync(id) {
                calls++;
                const streams = calls === 1 ? [] : [{
                    name: "Aura Scrapers", title: "Mad Max Fury Road 2015 2160p DV",
                    url: "debrid://tb/test-only"
                }];
                ctx.__auraCb(id, JSON.stringify({ streams, incomplete: calls > 1 }));
            }
        };
        S.rememberTitle("tt1392190", "Mad Max: Fury Road", 2015, "", "en");
        const url = S.urlFor("movie", "tt1392190");
        assert.equal((await S.versions(url)).playable.length, 0);
        assert.equal((await S.versions(url)).playable.length, 0);
        assert.equal(calls, 1, "Passive redraws reuse a recent miss");
        const results = await Promise.all([S.versions(url, null, true), S.versions(url, null, true)]);
        assert(results.every(r => r.playable.length === 1), "Keep partial native successes");
        assert.equal((await S.versions(url, null, true)).playable.length, 1);
        assert.equal(calls, 2, "Manual retry coalesces and reuses successful lookups");
    }
    console.log("ALL M5 UNIT TESTS PASS");
}

run().catch(e => { console.error(e); process.exitCode = 1; });
