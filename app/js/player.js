/* ============================================================
   player.js: the main picture, with Samsung's AVPlay (HLS, MPEG-TS,
   MP4, MKV…) or, on LG (webOS), the HTML <video> and LG's own media
   pipeline, in a window (preview) or full screen.
   - One request at a time: zapping fast never leaves two streams open.
   - A stream that does not start within 25 s is an error.
   - Audio tracks and subtitles of the stream can be chosen.
   On the PC preview, the same HTML <video> stands in for AVPlay.
   ============================================================ */
(function (global) {
    "use strict";

    var TV = global.TV;
    var av = global.webapis && global.webapis.avplay;
    var useAv = !!av && !TV.PREVIEW;
    var T = TV.t;
    var video = null;
    var cur = null;            // { url, opts, token }
    var token = 0, rect = null, watchdog = null, lastTime = 0, buffering = false;
    var FULL = [0, 0, 1920, 1080];

    function emit(name, a) { if (cur && cur.opts && cur.opts[name]) { try { cur.opts[name](a); } catch (e) { TV.log("player cb " + name + ": " + e.message); } } }
    function setVideoState() { document.body.classList.toggle("has-video", !!cur); }

    /* The HTML <video>: the player on LG (webOS, whose own media pipeline reads HLS, MPEG-TS, MP4, MKV…)
       and on the PC preview. Its events only count for the stream it is playing now. */
    function mine() { return !!cur && !!video && video._token === cur.token; }
    function ensureVideo() {
        if (video) return video;
        video = document.createElement("video");
        video.className = "pvideo";
        video.autoplay = true;
        document.body.insertBefore(video, document.body.firstChild.nextSibling);
        video.addEventListener("waiting", function () { if (!mine()) return; buffering = true; emit("onBuffering", true); });
        video.addEventListener("playing", function () {
            if (!mine()) return;
            buffering = false;
            if (!started) { started = true; goodSince = Date.now(); TV.log("picture " + video.videoWidth + "x" + video.videoHeight); }
            tickAt = Date.now();
            emit("onBuffering", false); emit("onPlaying");
        });
        video.addEventListener("loadedmetadata", function () { if (mine()) emit("onReady"); });
        video.addEventListener("timeupdate", function () {
            if (!mine()) return;
            var ms = video.currentTime * 1000;
            if (ms !== lastTime) {
                tickAt = Date.now();
                // LG does not always say "playing" again after a short wait: the picture moving is enough
                if (buffering && lastTime > 0 && !video.paused) { buffering = false; emit("onBuffering", false); }
                if (!started && ms > 0 && !video.paused) { started = true; goodSince = Date.now(); emit("onPlaying"); }
            }
            lastTime = ms; emit("onTime", ms);
        });
        video.addEventListener("ended", function () { if (!mine()) return; if (cur.opts.live) reconnect("stream ended"); else emit("onEnded"); });
        video.addEventListener("error", function () {
            if (!mine() || !video.error) return;
            var why = "video error " + video.error.code + (video.error.message ? " " + video.error.message : "");
            TV.log(why);
            // LG refuses some MPEG-TS streams (4K HEVC channels): the same channel in HLS goes through LG's
            // own player, which reads them. Tried at once, and remembered for that channel.
            if (TV.WEBOS && video.error.code === 4 && !started && !cur.opts._hls && /\.ts(\?|$)/i.test(cur.url)) {
                TV.log("LG refused this stream: trying it in HLS");
                rememberHls(cur.url);
                cur.opts._hls = true;
                open(toHls(cur.url), cur.opts, true);
                return;
            }
            if (started || cur.opts.live) reconnect(why); else emit("onError", why);
        });
        return video;
    }
    /* What the <video> plays. On LG, a stream with several qualities (HLS, DASH) is told it may go up to
       4K and should start at the best quality (by default LG stops at 1080p and starts low). */
    var MIME = { m3u8: "application/vnd.apple.mpegurl", mpd: "application/dash+xml" };
    function adaptiveKind(url) { return /\.mpd(\?|$)/i.test(url) ? "mpd" : (/\.m3u8(\?|$)|\/hls\/|format=m3u8/i.test(url) ? "m3u8" : ""); }
    function setSource(v, url, opts) {
        v.removeAttribute("src");
        while (v.firstChild) v.removeChild(v.firstChild);
        var kind = adaptiveKind(url);
        if (!TV.WEBOS || !kind) { v.src = url; return; }
        var o = { option: {} };
        if (kind) o.option.adaptiveStreaming = { maxWidth: 3840, maxHeight: 2160, adaptiveResolution: true, seamlessPlay: true, bps: { start: 40000000 } };
        if (opts.start && !opts.live) o.option.transmission = { playTime: { start: Math.floor(opts.start * 1000) } };
        var s = document.createElement("source");
        s.setAttribute("src", url);
        if (kind) s.setAttribute("type", MIME[kind] + ";mediaOption=" + encodeURI(JSON.stringify(o)));
        v.appendChild(s);
        v.load();
    }
    function place(r) {
        rect = r || FULL;
        if (useAv) {
            try { av.setDisplayRect(rect[0], rect[1], rect[2], rect[3]); } catch (e) { TV.log("setDisplayRect: " + e.message); }
        } else if (video) {
            video.style.left = rect[0] + "px"; video.style.top = rect[1] + "px";
            video.style.width = rect[2] + "px"; video.style.height = rect[3] + "px";
        }
    }

    /* Picture Size (Settings > Playback, or the player's third button) */
    var METHODS = { fit: "PLAYER_DISPLAY_MODE_LETTER_BOX", fill: "PLAYER_DISPLAY_MODE_FULL_SCREEN", auto: "PLAYER_DISPLAY_MODE_AUTO_ASPECT_RATIO" };
    function pictureMode() {
        // A renderer switch resets only this playback, including any reconnects.
        if (cur && cur.opts._sourceShape) return "auto";
        var mode = TV.pref("pictureMode");
        return METHODS[mode] ? mode : "fit";
    }
    function applyPicture() {
        var mode = pictureMode();
        if (useAv) {
            try { av.setDisplayMethod(METHODS[mode]); } catch (e) {
                TV.log("picture " + mode + ": " + e.message);
                try { av.setDisplayMethod(METHODS.fit); } catch (e2) {}
            }
        } else if (video) video.style.objectFit = mode === "fill" ? "fill" : "contain";
    }
    function setPicture(mode) {
        if (cur) delete cur.opts._sourceShape;
        TV.setPref("pictureMode", mode);
        if (cur) applyPicture();
    }

    function closeAv() {
        if (!useAv) return;
        var t0 = Date.now(), t1 = t0;
        try { var st = av.getState(); if (st !== "NONE" && st !== "IDLE") av.stop(); } catch (e) {}
        t1 = Date.now();
        try { av.close(); } catch (e) {}
        if (TV.DEV && Date.now() - t0 > 50) TV.log("player: stop " + (t1 - t0) + " ms, close " + (Date.now() - t1) + " ms");
        if (TV.mark) TV.mark("player stop");
    }

    /* ---------- staying on air ----------
       A live stream that stops moving for 10 s (a movie for 20 s), or that breaks, is opened again by itself,
       up to 5 times in a row (0.8, 2, 4, 6, 8 s apart), a movie at the place it had reached. After a minute
       of good playback the count starts again. Nothing is reopened while the picture moves. */
    var tickAt = 0, started = false, attempts = 0, goodSince = 0, stallTimer = null, retryTimer = null, bufAt = 0, userPaused = false;
    var DELAYS = [800, 2000, 4000, 6000, 8000];
    /* The provider refused the connection (#27: an account for one screen, the stream just closed still counted by the
       provider for a while, at the next episode or after a stutter): longer waits, about a minute in all */
    var BUSY_DELAYS = [3000, 6000, 10000, 15000, 20000];
    function refusedConn(why) { return /CONNECTION_FAILED|InvalidAccess|CONNECTION/i.test(String(why || "")); }
    /* #27 again: an episode left before its end (Next pressed), and the provider counted it some five minutes more. The
       next episode was refused, then every channel of that provider, until then; APL TV gave up after a minute. Right
       after a video of the same server was left, a refusal is tried again for about five minutes, and said. */
    var LEFT_DELAYS = [3000, 7000, 15000, 25000, 40000, 60000, 60000, 60000];
    var left = null;                                           // { host, at }: the last video that played, when it was closed
    function hostOf(u) { var m = /^https?:\/\/([^\/?#]+)/i.exec(String(u || "")); return m ? m[1].toLowerCase() : ""; }
    function noteLeft() { if (cur && started && !cur.failed && hostOf(cur.url)) left = { host: hostOf(cur.url), at: Date.now() }; }
    function justLeft(u) { return !!left && Date.now() - left.at < 6 * 60000 && left.host === hostOf(u); }
    var audioLost = false, atmosRetry = false;   // no decoder for the sound of now: waiting for another track
    var retrying = null;          // the stream a retry is already planned for: its other errors of the moment count once
    /* A stream given up: Samsung's player is closed at once, never left open behind the message. A player left in
       error could keep the TV's decoder, and every app failed to play until the TV was restarted (#27). */
    function fail(why) {
        if (cur && cur.failed) return;                         // one message for one stream given up
        if (cur) cur.failed = true;
        clearTimeout(watchdog); clearTimeout(retryTimer);
        closeAv();
        emit("onError", why);
    }
    function vodTrace(tag, msg) {
        if (TV.ANDROID && global.APLAndroid && global.APLAndroid.vodLog) {
            try { global.APLAndroid.vodLog(tag, String(msg || "").replace(/(https?|rtsp|rtmp|mms):\/\/\S+/gi, "<url>")); } catch (e) {}
        }
    }
    var openAt = 0;

    function reconnect(why) {
        if (!cur) return;
        var c = cur;
        // Samsung's player says one failure two or three times (an error, then the prepare failing): one try (#27: the five
        // tries were used up in 8 s)
        if (retrying === c || c.failed) return;               // and once given up, the rest of its errors are not said again
        // another address is waiting for this video: only fail fast before playback actually starts;
        // once playing, reconnect the current stream instead of jumping to a different link
        if (c.opts && c.opts.quickFail && !started) { TV.log("not playing (" + why + "): its other address next"); fail(why); return; }
        var held = refusedConn(why) && justLeft(c.url), list = held ? LEFT_DELAYS : refusedConn(why) ? BUSY_DELAYS : DELAYS;
        if (attempts >= list.length) { TV.log("giving up after " + attempts + " reconnections (" + why + ")"); fail(held ? "held " + why : why); return; }
        if (held && !c.heldSaid) {
            c.heldSaid = true;
            TV.log("refused right after a video of this server was left: the provider may still count it, trying for about 5 minutes");
            TV.toast(TV.t("Your provider still counts the video you just left. APL TV keeps trying for a few minutes."));
        }
        var wait = list[attempts++];
        retrying = c;
        TV.log("reconnecting (" + why + "), attempt " + attempts + " in " + wait + " ms");
        emit("onReconnect", attempts);
        closeAv();
        clearTimeout(retryTimer);
        retryTimer = setTimeout(function () {
            retrying = null;
            if (cur !== c) return;
            var o = c.opts;
            if (!o.live && lastTime > 0) o.start = lastTime / 1000;
            /* A portal's stream is asked for again: its link's token was spent or ran out, and reopening it gave "start
               timeout" five times (#36: a channel or an episode stopped, and only changing channel and back played it) */
            if (/^stalker:/.test(o._via || "")) { TV.log("asking the portal for a new link"); play(o._via, o); return; }
            /* A debrid address stops answering after a while (TorBox: 3 hours): the same file under a new one. Refused by
               the server, or simply old; at most once a minute, so a network that is down does not ask for one each time */
            var age = Date.now() - (o._linkAt || 0);
            if (!o.live && o._link && TV.stremio.renewLink && (age > 15 * 60000 || (/HTTP|RESPONSE|STATUS/i.test(String(why)) && age > 60000))) {
                TV.log("asking the debrid service for a new link");
                o._linkAt = Date.now();
                TV.stremio.renewLink(o._link).then(function (real) { if (cur === c) open(real, o, true); },
                    function (e) { if (cur === c) { TV.log("new link: " + e.message); o._linkAt = 0; open(c.url, o, true); } });
                return;
            }
            open(c.url, o, true);
        }, wait);
    }
    function watchStall() {
        clearInterval(stallTimer);
        stallTimer = setInterval(function () {
            // hidden (another app, standby): the player is paused, no picture is expected (it reopened the channel in the background)
            if (!cur || !started || document.hidden || audioLost) return;
            /* The spinner itself: on, without the picture moving, for 15 s (a movie 30 s), the stream is opened again,
               whatever the TV says. An LG UR7500 kept a channel "buffering" for good on a black screen while its
               player said the video was paused or seeking, which the check below leaves alone (#30). Never after
               a pause of yours. */
            var now = Date.now();
            // libmpv must reopen at a file boundary to change object decoders.
            if (TV.WINDOWS && !buffering && retrying !== cur && !userPaused && !shelved &&
                    !cur.failed && global.APLAndroid.audioRouteChanged && global.APLAndroid.audioRouteChanged()) {
                var opts = cur.opts;
                delete opts._compareAtmos;
                opts._paused = userPaused || state() === "PAUSED";
                opts.start = opts.live ? 0 : lastTime / 1000;
                opts._compareTracks = keepTracks(!subtitlesDisabled);
                pause();
                open(cur.url, opts, false);
                return;
            }
            // An Android media interruption isn't a stalled stream.
            if (TV.ANDROID && state() === "PAUSED") { bufAt = 0; tickAt = now; return; }
            bufAt = buffering ? bufAt || now : 0;
            if (bufAt && !userPaused && now - Math.max(bufAt, tickAt) > (cur.opts.live ? 15000 : 30000)) {
                reconnect("spinner for " + Math.round((now - bufAt) / 1000) + " s");
                bufAt = 0;
                return;
            }
            if (useAv) { var st = "NONE"; try { st = av.getState(); } catch (e) {} if (st !== "PLAYING") return; }
            else if (!video || video.paused || video.ended || video.seeking) return;
            var limit = cur.opts.live ? 10000 : 20000;
            if (Date.now() - tickAt > limit) reconnect("no picture for " + Math.round((Date.now() - tickAt) / 1000) + " s");
            if (goodSince && Date.now() - goodSince > 60000) attempts = 0;
        }, 2000);
    }
    /* 4K: Samsung's player wants to be told before it prepares a UHD stream */
    var uhdPanel = null;
    function canUhd() {
        if (uhdPanel === null) {
            /* Android: the package says it (a 4K screen mode and a decoder for it); an older package, or a picture that
               already froze in 4K here ("no4k"): FHD first. Samsung: its panel. LG: 4K. */
            if (TV.ANDROID) { try { uhdPanel = !TV.load("no4k", 0) && !!(global.APLAndroid && global.APLAndroid.canUhd && global.APLAndroid.canUhd()); } catch (e) { uhdPanel = false; } }
            else { try { uhdPanel = !!global.webapis.productinfo.isUdPanelSupported(); } catch (e) { uhdPanel = true; } }
        }
        return uhdPanel;
    }
    TV.canUhd = canUhd;
    /* Buffer for 4K HDR converted to SDR: "4k" or "layout" (1080p). Without a choice in Settings, 4K on Shield only:
       its GPU has the headroom, and the player lowers the buffer for a video that drops frames. */
    TV.sdrRender = function () {
        var v = TV.pref("sdr4kMode");
        if (v === "4k" || v === "layout") return v;
        try { return global.APLAndroid && global.APLAndroid.isShield && global.APLAndroid.isShield() ? "4k" : "layout"; } catch (e) { return "layout"; }
    };
    /* 4K on a 1080p TV: "native" (the TV's own 4K video layer) or "supersample" (through the enhancer at 1080p), one
       choice for SDR and one for HDR. Until 1.5.0.196 a single setting covered both: HDR takes over what it said, once. */
    TV.uhdMode = function (kind) {
        var sdr = TV.pref("sdr4kSdrMode") === "supersample" ? "supersample" : "native";
        if (kind !== "hdr") return sdr;
        var hdr = TV.pref("sdr4kHdrMode");
        if (hdr !== "native" && hdr !== "supersample") TV.setPref("sdr4kHdrMode", hdr = sdr);
        return hdr;
    };
    /* Picture choices this app package knows. The page can be newer than the package. */
    TV.sdrFeature = function (name) {
        try {
            return !!(TV.ANDROID && !TV.IOS && global.APLAndroid && global.APLAndroid.sdrFeatures) &&
                String(global.APLAndroid.sdrFeatures()).split(",").indexOf(name) >= 0;
        } catch (e) { return false; }
    };
    /* HDR sources beyond HEVC HDR10 that the SDR engine may convert: [name for the player, setting, label, help].
       The app lists only what this device's decoders can do, and nothing is sent to an app that does not know them. */
    TV.hdrFormats = function () {
        return [
            ["hlg", "sdrHlg", TV.t("HLG to SDR"), TV.t("Converts HLG video, mostly TV recordings and phone clips, with its own brightness curve. Off keeps the device's own HLG picture.")],
            ["vp9", "sdrVp9Hdr", TV.t("VP9 HDR to SDR"), TV.t("Converts 10-bit VP9 video in HDR10. For HLG, turn on HLG to SDR too. Off keeps the device's own picture.")],
            ["av1", "sdrAv1Hdr", TV.t("AV1 HDR to SDR"), TV.t("Converts 10-bit AV1 video in HDR10. For HLG, turn on HLG to SDR too. Off keeps the device's own picture.")],
            ["film", "sdrFilmPeak", TV.t("Film Brightness Data"), TV.t("Uses the brightest level an HDR10 film declares, so its highlights reach full white. Off fits every film without using this data. Some films declare it wrongly and lose detail in very bright spots.")]
        ].filter(function (f) { return TV.sdrFeature(f[0]); });
    };
    TV.hdrPaths = function () {
        return TV.hdrFormats().filter(function (f) { return TV.pref(f[1]) === "on"; }).map(function (f) { return f[0]; }).join(",");
    };
    TV.noUhd = function () { TV.save("no4k", 1); uhdPanel = false; };
    function streamInfo() {
        try {
            var info = av.getCurrentStreamInfo() || [];
            for (var i = 0; i < info.length; i++) if (info[i].type === "VIDEO") {
                var x = JSON.parse(info[i].extra_info || "{}");
                return { w: +x.Width || 0, h: +x.Height || 0, fps: x.FrameRate || "", codec: x.fourCC || "", bitrate: x.Bit_rate || "" };
            }
        } catch (e) {}
        return null;
    }

    /* Streams found to be 4K once are opened in 4K mode next time (a short fingerprint, never the address) */
    function fp(url) { var h = 0, s = String(url); for (var i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0; return String(h); }
    function knownUhd(url) { return !!(TV.load("uhd", {}) || {})[fp(url)]; }
    function rememberUhd(url) { var m = TV.load("uhd", {}) || {}, k = Object.keys(m); if (k.length > 400) delete m[k[0]]; m[fp(url)] = 1; TV.save("uhd", m); }
    /* And the ones Samsung's player refused in 4K mode ("prepare failed InvalidAccessError" five times, #27: M6 and
       France 2, named 4K, on a UA50AU7000) but played without it: opened without it next time */
    function knownNoUhd(url) { return !!(TV.load("noUhd", {}) || {})[fp(url)]; }
    function rememberNoUhd(url) {
        var m = TV.load("noUhd", {}) || {}, k = Object.keys(m); if (k.length > 400) delete m[k[0]]; m[fp(url)] = 1; TV.save("noUhd", m);
        var u = TV.load("uhd", {}) || {}; if (u[fp(url)]) { delete u[fp(url)]; TV.save("uhd", u); }
    }
    /* LG: channels whose MPEG-TS it refused are opened in HLS straight away next time */
    function toHls(url) { return String(url).replace(/\.ts(\?|$)/i, ".m3u8$1"); }
    function knownHls(url) { return !!(TV.load("hlsOnly", {}) || {})[fp(url)]; }
    function rememberHls(url) { var m = TV.load("hlsOnly", {}) || {}, k = Object.keys(m); if (k.length > 400) delete m[k[0]]; m[fp(url)] = 1; TV.save("hlsOnly", m); }
    function play(url, opts) {
        opts = opts || {};
        loggedTracks = false;
        delete opts._atmosFailed;                               // another link or title: Atmos gets its chance again
        atmosRetry = true;
        if (!cur || cur.url !== url) noteLeft();
        lastTime = 0;
        // A Stalker portal's channel or movie, a media server's (Jellyfin, Emby, Plex), a Stremio title or a public
        // domain movie: its real link is asked first (a portal's lasts a short time only; a server's carries its key;
        // Stremio's addons are asked for their streams, chosen in a list)
        var via = /^stalker:/.test(url) ? TV.stalker : /^media:/.test(url) ? TV.media : /^(stremio:|debrid:\/\/)/i.test(url) ? TV.stremio : /^free:/.test(url) ? TV.freeFilms : null;
        if (via) {
            var my = ++token;
            clearTimeout(watchdog); clearTimeout(retryTimer);
            opts._via = url;                                   // a portal's link is asked again after a while in the background (unshelve)
            cur = { url: url, opts: opts, token: my };
            buffering = true; emit("onBuffering", true);
            via.resolve(url).then(function (real) {
                    if (!cur || cur.token !== my) return;
                    // the debrid file behind this address: a new address is asked for when this one runs out (reconnect)
                    opts._link = via === TV.stremio && /^debrid:/i.test(TV.stremio._lastLink || "") ? TV.stremio._lastLink : "";
                    opts._linkAt = Date.now(); opts._linkUrl = real;
                    play(real, opts);
                },
                function (e) { if (cur && cur.token === my) { TV.log("link: " + e.message); emit("onError", e.cancel ? "cancelled" : e.message); } });
            return;
        }
        if (opts._linkUrl !== url) opts._link = "";             // another address with the same options (a fallback): not that file
        attempts = 0;
        if (!opts.uhd && knownUhd(url)) opts.uhd = true;
        if (opts.uhd && TV.TIZEN && knownNoUhd(url)) { opts.uhd = false; opts._was4k = true; }
        if (TV.WEBOS && /\.ts(\?|$)/i.test(url) && knownHls(url)) { opts._hls = true; url = toHls(url); }
        // A movie or an episode in .mkv: its tracks' languages and names read from the file first, the player closed
        // meanwhile, so the provider sees one connection at a time (js/mkv.js, #34)
        if (useAv && TV.mkv && TV.mkv.wanted(url, opts)) {
            var mine = ++token;
            clearTimeout(watchdog); clearTimeout(retryTimer);
            closeAv();
            cur = { url: url, opts: opts, token: mine };
            buffering = true; emit("onBuffering", true);
            TV.mkv.read(url).then(function () { if (cur && cur.token === mine) open(url, opts, false); });
            return;
        }
        // a link already seen keeping its smallest picture (#54): straight to the helper's copy with the best one
        if (useAv && bestOf[url]) { opts._best = true; open(bestOf[url], opts, false); return; }
        open(url, opts, false);
    }
    /* A movie that showed nothing in 40 s: what its link answers, in the log (#30: a portal's movies on an LG ended in
       "start timeout" with nothing to say why). Only the status and the first line, never the address. */
    function probeLink(url, opts) {
        // an HLS playlist only (a few lines): a film's own file would be downloaded whole
        if (!/^https?:\/\/[^?#]+\.m3u8([?#]|$)/i.test(String(url)) || !TV.fetchText) return;
        TV.fetchText(url, { timeout: 10000 }).then(function (t) {
            TV.log("start timeout: the link answers, " + String(t || "").length + " characters, first line: " + TV.redact(String(t || "").split(/\r?\n/)[0]).slice(0, 80));
        }, function (e) {
            TV.log("start timeout: the link answers " + (e && e.status ? "HTTP " + e.status : (e && e.message) || "nothing") + (e && e.body ? ": " + TV.redact(String(e.body)).slice(0, 80) : ""));
            /* A portal's movie refused to the TV's own player, without the helper's relay (installed before 1.4.6): the new
               install is what plays it (#30) */
            if (e && e.status === 403 && /^stalker:/.test((opts && opts._via) || "") && String(url).indexOf("/px/f/") < 0)
                TV.toast(TV.t("This portal's movies only open for a MAG box. Install the latest APL TV once (LG: the .ipk or the Homebrew Channel; Samsung: APL Launcher Setup), then they play."), true);
        });
    }
    // The Windows renderer can switch on the current frame without reopening the stream.
    function switchWindowsPicture(key, current) {
        if (!TV.WINDOWS || !cur || cur.opts.live || shelved || !useAv) return false;
        var base = key === "winBaseLayer";
        if (!(base ? typeof current === "boolean" : key === "winPicture" && (current === "aura" || current === "mpv"))) return false;
        var next = base ? !current : current === "mpv" ? "aura" : "mpv";
        try {
            if ((stats() || {})[key] !== current) return false;
            av.setStreamingProperty(base ? "AURA_WIN_BASE_LAYER" : "AURA_WIN_PICTURE", base ? (next ? "1" : "0") : next);
            if ((stats() || {})[key] !== next) return false;
            if (!base) {
                cur.opts._winPicture = next;
                cur.opts._sourceShape = true;
                // mpv changes the picture in place, bypassing open() and its sizing pass.
                place(cur.opts.rect);
                applyPicture();
            }
            return true;
        } catch (e) { return false; }
    }
    // Android reopens the same resolved URL when switching ExoPlayer configurations.
    function comparisonEngine() {
        if (!TV.ANDROID || TV.WINDOWS || !useAv || !cur || cur.opts.live || !started || shelved ||
                typeof cur.sdr !== "boolean" || !global.APLAndroid || !global.APLAndroid.supportsExoSdr ||
                !global.APLAndroid.supportsExoSdr()) return "";
        return cur.sdr ? "exo_sdr" : "media3";
    }
    function comparePlayer(expected, subs) {
        if (!expected || comparisonEngine() !== expected) return false;
        var opts = cur.opts;
        opts._comparePlayer = cur.sdr ? "media3" : "exo_sdr";
        opts._sourceShape = true;
        opts.forceExo = false;
        opts._paused = userPaused || state() === "PAUSED";
        opts.start = lastTime / 1000;
        opts._compareTracks = keepTracks(subs);
        attempts = 0;
        vodTrace("COMPARE", expected + "->" + opts._comparePlayer + " atMs=" + lastTime + " paused=" + opts._paused);
        open(cur.url, opts, false);
        return true;
    }

    /* "Aura Atmos": the app's own Atmos renderer on headphones, or the ordinary decoder. The choice is kept (pref
       auraAtmos, also in Settings). When the player that runs holds both, the sound changes while the picture goes on;
       otherwise the same link opens again at the same moment, with the renderer forced for this video only (Settings'
       own output stays as it is). */
    function audioMode() {
        return TV.pref(TV.WINDOWS ? "winAudioMode" : TV.IOS ? "iosAudioMode" : "androidAudioMode") || "auto";
    }
    /* Objects were heard in this track. Their number goes to 0 in scenes without any, so a player that says so itself
       (objectsConfirmed) decides; an older one is asked for the number, and no answer is not a yes. */
    function objectsSeen(st) {
        return !!st.objectActive && (typeof st.objectsConfirmed === "boolean" ? st.objectsConfirmed : +st.audioObjects > 0);
    }
    // The renderer gave up on this video: opening it again by itself keeps the ordinary sound, only the switch asks again
    function noteAtmosFailure() {
        try {
            if (!TV.ANDROID || TV.IOS || TV.WINDOWS || !global.APLAndroid.audioStatus) return;
            var why = (JSON.parse(global.APLAndroid.audioStatus() || "{}") || {}).objectFallback;
            if (why) cur.opts._atmosFailed = String(why);
        } catch (e) {}
    }
    function auraAtmos() {
        var B = global.APLAndroid;
        if (!TV.ANDROID || TV.IOS || !useAv || !cur || cur.opts.live || !started || shelved || !B || !B.setAuraAtmos || !B.audioStatus) return null;
        try {
            var st = JSON.parse(B.audioStatus() || "{}") || {}, s = stats() || {};
            if (st.objectPack !== "ready") return null;
            if (st.atmosCompare === false) delete cur.opts._compareAtmos;
            if (st.objectFallback) cur.opts._atmosFailed = String(st.objectFallback);
            var live = !!st.atmosSwitch, rendering = TV.WINDOWS ? objectsSeen(st) : !!st.objectActive;
            var failed = cur.opts._atmosFailed || "";
            // On Android only a positive bitstream check qualifies. A codec name
            // or an Atmos label alone does not mean the object renderer can decode it.
            if (!TV.WINDOWS && (st.atmosAllowed === false ||
                    (!rendering && !(s.atmosEligible === true || (s.atmosEligible == null && s.audioAtmos))))) return null;
            if (TV.WINDOWS && !rendering && !s.audioAtmos && !/truehd|eac3|e-ac-3|ec-3|dolby digital plus/i.test(String(s.acodec || ""))) return null;
            if (!st.isHeadphones && !(live && audioMode() === "objects")) return null;
            // A forced comparison needs a reopen on Off to recover the original
            // sink, spatial effects and passthrough policy as well as the decoder.
            return { on: live && !!st.atmosOn && !failed, rendering: rendering, heard: objectsSeen(st), failed: failed,
                live: live && !(st.atmosCompare || cur.opts._compareAtmos) };
        } catch (e) { return null; }
    }
    // "live", "reopened", or "" when nothing could change
    function switchAuraAtmos(expected, subs) {
        var now = auraAtmos(), done = false;
        if (!now || now.on !== expected) return "";
        if (now.failed) {                                      // ask again, this once
            delete cur.opts._atmosFailed;
            TV.setPref("auraAtmos", "on");
            if (now.live) { try { if (global.APLAndroid.setAuraAtmos(true)) return "live"; } catch (e) {} }
            var own = audioMode();
            return reopenAtmos(own !== "auto" && own !== "objects", subs, true);
        }
        TV.setPref("auraAtmos", now.on ? "off" : "on");
        vodTrace("COMPARE", "atmos " + (now.on ? "on->off" : "off->on") + " live=" + now.live + " atMs=" + lastTime);
        if (now.live) { try { done = !!global.APLAndroid.setAuraAtmos(!now.on); } catch (e) {} }
        if (done) return "live";
        return reopenAtmos(!now.on, subs);
    }
    function setAtmosPreference(on) {
        TV.setPref("auraAtmos", on ? "on" : "off");
        // Settings can be opened while this title is paused or in the background.
        if (!on && cur && cur.opts._compareAtmos) {
            delete cur.opts._compareAtmos;
            if (started && !shelved) { reopenAtmos(false, !subtitlesDisabled); return; }
        }
        if (cur && cur.opts._atmosFailed) { if (!on) return; delete cur.opts._atmosFailed; }
        try { global.APLAndroid.setAuraAtmos(on); } catch (e) {}
    }
    function reopenAtmos(compare, subs, retry) {
        var opts = cur.opts;
        atmosRetry = !!retry;
        if (compare) opts._compareAtmos = true;
        else delete opts._compareAtmos;
        opts._paused = userPaused || state() === "PAUSED";
        opts.start = lastTime / 1000;
        opts._compareTracks = keepTracks(subs);
        attempts = 0;
        pause();
        open(cur.url, opts, false);
        return "reopened";
    }

    function open(url, opts, again) {
        if (TV.mark) TV.mark("player");
        var my = ++token;
        clearTimeout(watchdog); clearTimeout(retryTimer);
        if (cur && cur.opts === opts && !atmosRetry) noteAtmosFailure();
        atmosRetry = audioLost = false;
        closeAv();
        shelved = null;
        cur = { url: url, opts: opts, token: my };
        if (!again) lastTime = 0;
        // A new decoder has no confirmed playback position, even on a same-URL switch.
        if (!opts.live) emit("onPositionPending", opts.start || 0);
        openAt = Date.now();
        var wantExoSdr = !!(!TV.WINDOWS && TV.ANDROID && !opts.live && !opts.forceExo && (opts._comparePlayer || TV.pref("vodPlayer")) === "exo_sdr"
            && global.APLAndroid && global.APLAndroid.supportsExoSdr && global.APLAndroid.supportsExoSdr());
        var wantSdr = wantExoSdr || !!(TV.WINDOWS && !opts.live);
        cur.sdr = wantSdr;
        var wantSdr4k = !!(wantExoSdr && TV.sdrRender() === "4k");
        var rawSdrColor = wantSdr ? TV.pref("sdrColorMode") : null;
        var sdrGamut = (rawSdrColor === "p3" || rawSdrColor === "bt2020" || (TV.WINDOWS && rawSdrColor === "bt2020_signaled")) ? rawSdrColor : "bt709";
        var wantSdrWide = !!(wantExoSdr && sdrGamut !== "bt709");
        var wantSdrWcgWin = !!(wantSdrWide && TV.pref("sdrWinColorMode") === "wide");
        // Fall back on the already resolved URL once (Android experimental ExoPlayer only — never on Windows libmpv).
        function retryNative(reason) {
            if (!wantExoSdr || opts.forceExo || !cur || cur.token !== my) return false;
            opts.forceExo = true;
            opts._sourceShape = true;
            if (started && lastTime > 0) opts.start = lastTime / 1000;
            if (userPaused) opts._paused = true;
            if (started) opts._compareTracks = keepTracks(!subtitlesDisabled);
            vodTrace("FALLBACK", "t+" + (Date.now() - openAt) + "ms exo_sdr->exo " + reason);
            if (TV.toast) TV.toast(reason === "no_yuv_target" ?
                "This GPU lacks HDR texture support. Using default ExoPlayer." :
                reason === "perf_fallback" ?
                "Video enhancement too heavy for this stream. Using default ExoPlayer." :
                "SDR conversion unavailable. Using default ExoPlayer.");
            open(url, opts, false);
            return true;
        }
        function sdrError(reason) {
            if (reason === "SDR_BLANK_OUTPUT") return retryNative("blank_output");
            if (reason === "SDR_NO_YUV_TARGET") return retryNative("no_yuv_target");
            if (reason === "SDR_PERF_FALLBACK") return retryNative("perf_fallback");
            if (reason === "SDR_DECODER_OUTPUT") return retryNative("decoder_output");
            return /SDR_|VIDEO_FRAME_PROCESS|DECODING_FAILED|DECODER_INIT_FAILED/.test(String(reason)) && retryNative("video_error");
        }
        buffering = true; started = false; tickAt = Date.now(); goodSince = 0; bufAt = 0; userPaused = false;
        setVideoState();
        emit("onBuffering", true);
        TV.log((again ? "reopen " : "play ") + (opts.live ? "live " : "") + (opts.uhd ? "4K " : "") + url.replace(/^(https?:\/\/[^\/]+).*?([^\/]*)$/, "$1/…/$2"));
        vodTrace("PLAYER", "t+0ms " + (again ? "reopen" : "open") + " engine=" + (TV.WINDOWS ? "libmpv" : (wantExoSdr ? "exo_sdr" : "exo")) + " live=" + (opts.live ? 1 : 0)
            + (wantSdr ? (" sdr4k=" + (wantSdr4k ? 1 : 0) + " sdrGamut=" + sdrGamut + " sdrWide=" + (wantSdrWide ? 1 : 0) + " sdrWcg=" + (wantSdrWcgWin ? 1 : 0)) : ""));
        watchStall();
        watchdog = setTimeout(function () {
            if (cur && cur.token === my && !started && !userPaused && !(TV.ANDROID && state() === "PAUSED")) {
                TV.log("start timeout");
                vodTrace("PLAYER", "t+" + (Date.now() - openAt) + "ms start_timeout engine=" + (TV.WINDOWS ? "libmpv" : (wantExoSdr ? "exo_sdr" : "exo")));
                if (!opts.live) probeLink(url, opts);
                if (retryNative("start_timeout")) return;
                if (again || opts.live) reconnect("start timeout"); else emit("onError", "timeout");
            }
        }, opts.live ? 25000 : 40000);                     // a movie or an episode: some providers are slow to start them
        if (!useAv) {
            var v = ensureVideo();
            v._token = my;
            textOff();
            place(opts.rect);
            applyPicture();
            lgListen(my);
            setSource(v, url, opts);
            // Where a movie starts again (if LG's own start time was not already used)
            if (opts.start && !opts.live) v.addEventListener("loadedmetadata", function once() {
                v.removeEventListener("loadedmetadata", once);
                if (v._token === my && Math.abs(v.currentTime - opts.start) > 3) { try { v.currentTime = opts.start; } catch (e) {} }
            });
            var pr = v.play(); if (pr && pr.catch) pr.catch(function (e) { if (v._token === my && e && e.name !== "AbortError") TV.log("video play: " + e.message); });
            return;
        }
        var startMs = opts.start && !opts.live ? Math.floor(opts.start * 1000) : 0, startSeekRetried = false;
        try {
            av.open(url);
            if (TV.ANDROID) {
                try { av.setStreamingProperty("AURA_LIVE", "1"); } catch (e) {}
                try { av.setStreamingProperty("AURA_IS_LIVE", opts.live ? "1" : "0"); } catch (e) {}
                if (TV.iosPicture.can()) try { av.setStreamingProperty("AURA_SDR_PICTURE", TV.iosPicture.value()); } catch (e) {}
                // A portal's link plays once: the player must not look into it first
                if (TV.IOS && /^stalker:/.test(opts._via || "")) try { av.setStreamingProperty("AURA_ONE_USE", "1"); } catch (e) {}
                try { av.setStreamingProperty("AURA_AFR", TV.pref("matchFrameRate") || (TV.WINDOWS ? "auto" : "off")); } catch (e) {}
                if (wantSdr) {
                    if (wantExoSdr) {
                        try { av.setStreamingProperty("AURA_EXO_SDR", "1"); } catch (e) {}
                        try { av.setStreamingProperty("AURA_SDR_4K", wantSdr4k ? "1" : "0"); } catch (e) {}
                        try { av.setStreamingProperty("AURA_SDR_WIDE", wantSdrWide ? "1" : "0"); } catch (e) {}
                        try { av.setStreamingProperty("AURA_SDR_WCG_WIN", wantSdrWcgWin ? "1" : "0"); } catch (e) {}
                        try { av.setStreamingProperty("AURA_SDR_UHD_MODE", TV.uhdMode("sdr")); } catch (e) {}
                        if (TV.sdrFeature("hlg")) try { av.setStreamingProperty("AURA_SDR_FORMATS", TV.hdrPaths()); } catch (e) {}
                        if (TV.sdrFeature("uhdhdr")) try { av.setStreamingProperty("AURA_SDR_UHD_HDR_MODE", TV.uhdMode("hdr")); } catch (e) {}
                    }
                    try { av.setStreamingProperty("AURA_SDR_TONE", toneValues()); } catch (e) {}
                    try { av.setStreamingProperty("AURA_SDR_GAMUT", sdrGamut); } catch (e) {}
                }
                try { av.setStreamingProperty("AURA_DV_P7", TV.pref("dvP7Mode") || "native"); } catch (e) {}
                try { av.setStreamingProperty("AURA_START_MS", String(startMs || 0)); } catch (e) {}
                var atmosRequest = TV.pref("auraAtmos") === "off" || opts._atmosFailed ? "off" : opts._compareAtmos ? "compare" : "on";
                if (TV.WINDOWS) {
                    if (!opts.live) av.setStreamingProperty("AURA_WIN_DV_MAPPING", TV.pref("winDvMapping") === "custom" ? "custom" : "display");
                    if (!opts.live) av.setStreamingProperty("AURA_WIN_PICTURE", (opts._winPicture || TV.pref("winPicture")) === "mpv" ? "mpv" : "aura");
                    try { av.setStreamingProperty("AURA_HDR_GUARD", TV.pref("winHdrGuard") || "auto"); } catch (e) {}
                    try { av.setStreamingProperty("AURA_AUDIO_MODE", audioMode()); } catch (e) {}
                    try { av.setStreamingProperty("AURA_ATMOS", atmosRequest); } catch (e) {}
                    try { av.setStreamingProperty("AURA_AUDIO_DEVICE", TV.pref("winAudioDevice") || "auto"); } catch (e) {}
                    try { if (TV.audioStage) av.setStreamingProperty("AURA_AUDIO_STAGE", TV.audioStage.spec()); } catch (e) {}
                    try { av.setStreamingProperty("AURA_HEADPHONE_BASS", String(TV.pref("winBass") || "0")); } catch (e) {}
                    TV.surround.send(opts);
                } else if (TV.ANDROID) {
                    try { av.setStreamingProperty("AURA_AUDIO_MODE", audioMode()); } catch (e) {}
                    try { av.setStreamingProperty("AURA_ATMOS", atmosRequest); } catch (e) {}
                    if (!TV.IOS) TV.surround.send(opts);
                    if (!TV.IOS && TV.audioStage && TV.audioStage.packReady && TV.audioStage.packReady()) {
                        try { av.setStreamingProperty("AURA_AUDIO_STAGE", TV.audioStage.spec()); } catch (e) {}
                        try { av.setStreamingProperty("AURA_HEADPHONE_BASS", String(TV.pref("winBass") || "0")); } catch (e) {}
                    }
                }
                if (opts && opts.title) { try { av.setStreamingProperty("AURA_TITLE", String(opts.title)); } catch (e) {} }
            }
            // A server that only lets some players in (core.js remembered which): the same name for its streams
            var ua = TV.uaFor ? TV.uaFor(url) : "";
            if (ua || TV.ANDROID) { try { av.setStreamingProperty("USER_AGENT", ua); } catch (e) { TV.log("user agent: " + e.message); } }
            av.setListener({
                onbufferingstart: function () { if (cur && cur.token === my) { buffering = true; emit("onBuffering", true); } },
                onbufferingprogress: function () {},
                onbufferingcomplete: function () { if (cur && cur.token === my) { buffering = false; emit("onBuffering", false); } },
                oncurrentplaytime: function (ms) {
                    if (!cur || cur.token !== my) return;
                    ms = +ms || 0;
                    // Stationary 0 ms ticks must not fake startup or clear the startup watchdog
                    if (!started && ms <= 0 && lastTime <= 0) return;
                    if (TV.DEV && Math.floor(ms / 5000) !== Math.floor(lastTime / 5000)) TV.log("playing " + (ms / 1000).toFixed(1) + " s, " + av.getState());
                    if (!started) {
                        started = true; goodSince = Date.now();
                        // mpv only signals cache transitions. A fast open may
                        // reach its first frame without a buffering event.
                        if (TV.WINDOWS && buffering) { buffering = false; emit("onBuffering", false); }
                        clearTimeout(watchdog);
                        vodTrace("PLAYER", "t+" + (Date.now() - openAt) + "ms first_time ms=" + ms + " engine=" + (TV.WINDOWS ? "libmpv" : (wantSdr ? "exo_sdr" : "exo")));
                        // fork: if ExoPlayer/AVPlay ignored the pre-play seekTo (e.g. track switch or MKV/HLS start at 0), seek once playback begins
                        if (startMs > 5000 && !startSeekRetried && ms < startMs - 5000) {
                            startSeekRetried = true;
                            setTimeout(function () { if (cur && cur.token === my && lastTime < startMs - 5000) { try { av.seekTo(startMs); } catch (e) {} } }, 300);
                        }
                        var si = streamInfo();
                        if (si) TV.log("picture " + si.w + "x" + si.h + " " + si.codec + " " + si.fps + "fps");
                        if (si && si.h) bestPicture(url, opts, si.h, my, ms);
                        if (opts._try2k) { opts._try2k = false; rememberNoUhd(url); TV.log("plays without the 4K mode: remembered"); }
                        if (si && si.w >= 3000 && !opts.uhd && !opts._was4k && canUhd() && TV.TIZEN) {
                            // a 4K picture without Samsung's 4K mode: opened again in 4K mode, where it was
                            TV.log("4K stream without the 4K mode: opened again in 4K mode");
                            opts.uhd = true; rememberUhd(url);
                            if (!opts.live) opts.start = ms / 1000;
                            setTimeout(function () { if (cur && cur.token === my) open(url, opts, true); }, 0);
                            return;
                        }
                        if (si && si.w >= 3000) rememberUhd(url);
                        // opened again after the background while it was paused: paused again on its first picture
                        if (opts._paused) { opts._paused = false; userPaused = true; try { av.pause(); } catch (e) {} }
                    }
                    if (ms !== lastTime) tickAt = Date.now();
                    lastTime = ms; emit("onTime", ms);
                },
                onstreamcompleted: function () { if (cur && cur.token === my) { if (opts.live) reconnect("stream ended"); else emit("onEnded"); } },
                onerror: function (type) {
                    if (!cur || cur.token !== my) return;
                    TV.log("avplay error " + type);
                    if (sdrError(type)) return;
                    /* The ordinary decoder refused this sound too. Opening it again ends the same way: another audio
                       track of the file is the way on, and the player waits for that choice where it is. */
                    if (type === "AUDIO_DECODER_FAILED" && !opts.live && opts.onAudioFailed && !audioLost &&
                            tracks().filter(function (t) { return t.type === "AUDIO"; }).length > 1) {
                        audioLost = true;
                        clearTimeout(watchdog);
                        buffering = false; emit("onBuffering", false);
                        emit("onAudioFailed");
                        return;
                    }
                    // a movie's first open the provider refused (the episode before still counted): tried again too (#27)
                    // and one already under way, opened again, keeps its other tries when the first of them is refused
                    if (started || again || opts.live || refusedConn(type)) reconnect(String(type)); else fail(String(type));
                },
                onevent: function (type, data) { if (type !== "PLAYER_MSG_RESOLUTION_CHANGED") TV.log("avplay event " + type + " " + (data || "")); },
                onsubtitlechange: function (dur, text) { if (cur && cur.token === my) emit("onSubtitle", { text: text, dur: +dur || 0 }); },
                ondrmevent: function () {}
            });
            place(opts.rect);
            applyPicture();
            if (opts.uhd && canUhd()) { try { av.setStreamingProperty("SET_MODE_4K", "TRUE"); } catch (e) { TV.log("4K mode: " + e.message); } }
            // A stream with several qualities (HLS, DASH): the best one from the start, never the lowest
            // (by default the TV starts low and can stay there: the picture looked compressed)
            if (/\.(m3u8|mpd)(\?|$)|\/hls\/|format=m3u8/i.test(url)) {
                try { av.setStreamingProperty("ADAPTIVE_INFO", "STARTBITRATE=HIGHEST|SKIPBITRATE=LOWEST"); } catch (e) { TV.log("adaptive: " + e.message); }
            }
            // A cushion against small network hiccups: 3 s before starting, 8 s after a pause in the stream
            try {
                av.setBufferingParam("PLAYER_BUFFER_FOR_PLAY", "PLAYER_BUFFER_SIZE_IN_SECOND", opts.live ? 3 : 4);
                av.setBufferingParam("PLAYER_BUFFER_FOR_RESUME", "PLAYER_BUFFER_SIZE_IN_SECOND", opts.live ? 8 : 10);
            } catch (e) {}
            if (opts.live) { try { av.setTimeoutForBuffering(15); } catch (e) {} }
            av.prepareAsync(function () {
                if (!cur || cur.token !== my) return;
                // Android can replace the video surface during preparation. Respect a
                // manual size change made while the replacement was starting up.
                if (opts._sourceShape && !TV.WINDOWS) applyPicture();
                if (opts.start && !opts.live && !TV.ANDROID) { try { av.seekTo(Math.floor(opts.start * 1000)); } catch (e) {} }
                var keep = opts._compareTracks;
                if (keep) {
                    if (keep.audio >= 0) selectTrack("AUDIO", keptTrack("AUDIO", keep.audio, keep.audioFile));
                    if (keep.subs && keep.text >= 0) selectTrack("TEXT", keptTrack("TEXT", keep.text, keep.textFile));
                    subtitlesOff(!keep.subs);
                    delete opts._compareTracks;
                }
                emit("onReady");                                   // audio tracks and subtitles are known now
                // Audio focus can be lost while preparing. Don't take it back on ready.
                if (TV.ANDROID && av.getState() === "PAUSED") return;
                try { av.play(); emit("onPlaying"); } catch (e) { fail("play: " + e.message); }
            }, function (err) {
                if (!cur || cur.token !== my) return;
                var why = String(err && (err.name || err.message) || err);
                TV.log("prepare failed " + why);
                if (sdrError(why)) return;
                // refused in 4K mode: the next try without it, once; remembered if it plays then (#27)
                if (opts.uhd && TV.TIZEN && !opts._was4k) { opts.uhd = false; opts._was4k = true; opts._try2k = true; TV.log("next try without the 4K mode"); }
                // a movie that cannot open: its error stays, the start timer does not add a "timeout" later
                if (again || opts.live || refusedConn(why)) reconnect("prepare " + why); else fail(why);
            });
        } catch (e) {
            TV.log("open failed " + e.message);
            emit("onError", e.message);
        }
    }

    function stop() {
        noteLeft();
        token++;
        clearTimeout(watchdog); clearTimeout(retryTimer); clearInterval(stallTimer);
        closeAv();
        shelved = null;
        if (video) {
            video._token = 0; textOff(); lgShow(false);
            try { video.pause(); video.removeAttribute("src"); while (video.firstChild) video.removeChild(video.firstChild); video.load(); } catch (e) {}
        }
        cur = null;
        lastTime = 0;
        buffering = false;
        setVideoState();
    }

    function state() {
        if (!cur) return "NONE";
        if (useAv) { try { return av.getState(); } catch (e) { return "NONE"; } }
        return video && !video.paused ? "PLAYING" : "PAUSED";
    }
    function pause() { userPaused = true; try { if (useAv) av.pause(); else video.pause(); } catch (e) {} }
    function resume() {
        if (audioLost && cur) {                                 // Play without another track chosen: this one once more
            cur.opts.start = lastTime / 1000;
            cur.opts._compareTracks = keepTracks(!subtitlesDisabled);
            open(cur.url, cur.opts, true);
            return;
        }
        userPaused = false; try { if (useAv) av.play(); else video.play(); } catch (e) {} }
    function toggle() { if (state() === "PLAYING") { pause(); return false; } resume(); return true; }
    function position() { return lastTime / 1000; }
    function duration() {
        try { return useAv ? (av.getDuration() || 0) / 1000 : (video && isFinite(video.duration) ? video.duration : 0); } catch (e) { return 0; }
    }
    function seekTo(sec, ok, fail) {
        sec = Math.max(0, sec);
        var before = lastTime, seeking = cur;
        function failed(e) {
            if (cur !== seeking) return;
            TV.log("seek failed " + e);
            lastTime = before;
            emit("onPositionPending", 0);
            if (fail) fail(e);
        }
        emit("onPositionPending", sec);
        try {
            if (useAv) av.seekTo(Math.floor(sec * 1000), function () { tickAt = Date.now(); if (ok) ok(); }, failed);
            else { video.currentTime = sec; if (ok) setTimeout(ok, 300); }
            lastTime = sec * 1000;
            tickAt = Date.now();
        } catch (e) { failed(e); }
    }
    /* The <video>'s own audio tracks and subtitles (LG reads them from HLS, MP4, MKV…). Subtitles are
       not drawn by the TV: their text goes to the app, which draws it in its own style, as with AVPlay. */
    var textOn = null;
    function onCue() {
        if (!mine() || this !== textOn) return;
        var cues = this.activeCues, parts = [], end = 0;
        for (var i = 0; cues && i < cues.length; i++) { parts.push(cues[i].text); end = Math.max(end, cues[i].endTime); }
        emit("onSubtitle", { text: parts.join("\n"), dur: parts.length ? Math.max(0, (end - video.currentTime) * 1000) : 0 });
    }
    function textOff() {
        var t = video && video.textTracks;
        for (var i = 0; t && i < t.length; i++) { t[i].mode = "disabled"; t[i].oncuechange = null; }
        textOn = null;
    }
    /* LG: the subtitles inside a file (MKV, MP4…) are not given to the page, but LG's own player reads and
       draws them (luna://com.webos.media). Their list comes from its "sourceInfo"; the video's id changes
       while it opens, so each new id is listened to. Until the list comes (4 s at most) the app waits to
       choose the tracks, so your subtitle language is found there too. */
    var lgSubs = [], lgOn = -1, lgId = null, lgBridges = [], lgWatch = null, lgPending = false, lgInfo = {};
    function lgCall(method, p) {
        if (!lgId) return;
        p = p || {}; p.mediaId = lgId;
        TV.luna("luna://com.webos.media/" + method, p, function (r) { if (r && r.returnValue === false) TV.log("LG subtitles " + method + ": " + (r.errorText || "refused")); });
    }
    function lgListen(my) {
        clearInterval(lgWatch);
        lgBridges.forEach(function (b) { try { b.cancel(); } catch (e) {} });
        lgSubs = []; lgOn = -1; lgId = null; lgBridges = []; lgPending = false; lgInfo = {};
        if (!TV.WEBOS || !video || !global.PalmServiceBridge) return;
        var old = video.mediaId, last = null, n = 0;
        lgPending = true;
        lgWatch = setInterval(function () {
            if (!cur || cur.token !== my) { clearInterval(lgWatch); return; }
            if (++n > 80) { clearInterval(lgWatch); if (lgPending) { lgPending = false; emit("onReady"); } return; }
            var id = video.mediaId;
            if (!id || id === old || id === last || String(id).charAt(0) === "<") return;
            last = id;
            lgBridges.push(TV.luna("luna://com.webos.media/subscribe", { mediaId: id, subscribe: true }, function (m) {
                // what Stream Info shows: the picture as LG decodes it, and the file's tracks
                if (m && cur && cur.token === my) {
                    if (m.videoInfo) lgInfo.video = m.videoInfo;
                    if (m.sourceInfo) { lgInfo.prog = (m.sourceInfo.programInfo || [])[0] || {}; lgInfo.container = m.sourceInfo.container || ""; }
                }
                if (!m || !m.sourceInfo || !cur || cur.token !== my) return;
                clearInterval(lgWatch);
                lgId = id;
                var p = (m.sourceInfo.programInfo || [])[0] || {};
                lgSubs = (p.subtitleTrackInfo || []).map(function (s, i) { return { num: s.trackNum !== undefined ? s.trackNum : i, lang: s.language || "", label: s.languageName || "" }; });
                TV.log("LG subtitles in the file: " + (lgSubs.map(function (s) { return s.lang || "?"; }).join(",") || "none"));
                lgPending = false;
                emit("onReady");                               // the app chooses the tracks now
            }));
        }, 50);
    }
    function lgShow(on) { if (lgId) lgCall("setSubtitleEnable", { enable: !!on }); if (!on) lgOn = -1; }
    function htmlTracks() {
        if (lgPending) return [];
        var out = [], a = video && video.audioTracks, t = video && video.textTracks, i, n = 0;
        for (i = 0; a && i < a.length; i++) out.push({ index: i, type: "AUDIO", lang: a[i].language || "", name: a[i].label || "", codec: "", channels: "" });
        for (i = 0; t && i < t.length; i++) if (t[i].kind === "subtitles" || t[i].kind === "captions") { out.push({ index: i, type: "TEXT", lang: t[i].language || "", name: t[i].label || "", codec: "", channels: "" }); n++; }
        // LG's own: numbered after the page's (100, 101…), drawn by the TV
        if (!n) lgSubs.forEach(function (s, j) { out.push({ index: 100 + j, type: "TEXT", lang: s.lang || "", name: s.label || "", codec: "", channels: "", tv: true }); });
        return out;
    }
    function htmlCurrent(type) {
        var i, a = video && video.audioTracks, t = video && video.textTracks;
        if (type === "AUDIO") { for (i = 0; a && i < a.length; i++) if (a[i].enabled) return i; return -1; }
        if (lgOn >= 0) return 100 + lgOn;
        for (i = 0; t && i < t.length; i++) if (t[i] === textOn) return i;
        return -1;
    }
    function htmlSelect(type, index) {
        var i, a = video && video.audioTracks, t = video && video.textTracks;
        if (type === "AUDIO") {
            if (!a || !a[index]) return false;
            for (i = 0; i < a.length; i++) a[i].enabled = i === index;
            return true;
        }
        if (index >= 100 && lgSubs[index - 100]) {
            textOff();
            lgOn = index - 100;
            lgCall("setSubtitleEnable", { enable: true });
            lgCall("selectTrack", { type: "text", index: lgSubs[lgOn].num });
            lgStyle();
            return true;
        }
        if (!t || !t[index]) return false;
        textOff();
        textOn = t[index];
        textOn.mode = "hidden";                       // read, not drawn by the TV
        textOn.oncuechange = onCue;
        return true;
    }

    /* A track's details: JSON as Samsung's player documents it, or its pairs read one by one when a TV gives
       something that is not quite JSON (issue #9: subtitles named "Track 1, 2" on a QE65S90C) */
    var loggedTracks = false;
    function trackInfo(raw) {
        if (raw && typeof raw === "object") return raw;
        try { return JSON.parse(raw || "{}") || {}; } catch (e) {}
        var x = {}, re = /"?([A-Za-z_]+)"?\s*[:=]\s*"?([^",}]*)"?/g, m;
        while ((m = re.exec(String(raw || "")))) x[m[1]] = m[2].trim();
        return x;
    }
    /* Audio tracks and subtitles: [{ index, type: "AUDIO"|"TEXT", lang, name }] */
    function tracks() {
        if (!cur) return [];
        if (!useAv) { try { return htmlTracks(); } catch (e) { return []; } }
        try {
            var list = (av.getTotalTrackInfo() || []).filter(function (t) { return t.type === "AUDIO" || t.type === "TEXT"; });
            if (!loggedTracks && list.length) { loggedTracks = true; TV.log("tracks as the TV gives them: " + list.map(function (t) { return t.type + " " + String(t.extra_info || "").slice(0, 160); }).join(" | ")); }
            var out = list.map(function (t) {
                var x = trackInfo(t.extra_info);
                return { index: t.index, type: t.type, lang: x.language || x.track_lang || x.lang || x.Language || "", name: x.label || x.track_name || x.name || x.title || "",
                         codec: x.fourCC || "", codecProfile: x.codec_profile || x.codecProfile || "", channels: x.channels || "",
                         atmos: !!x.atmos, bitrate: +x.bitrate || 0,
                         commentary: !!(x.commentary === true || x.commentary === "true" || x.commentary === 1),
                         visualImpaired: !!(x.visual_impaired === true || x.visual_impaired === "true" || x.visual_impaired === 1),
                         hearingImpaired: !!(x.hearing_impaired === true || x.hearing_impaired === "true" || x.hearing_impaired === 1) };
            });
            // What the TV leaves empty, from the .mkv file itself (#34: no subtitle languages on a QE65S90C)
            return TV.mkv ? TV.mkv.fill(out, cur.url) : out;
        } catch (e) { return []; }
    }
    function currentTrack(type) {
        if (!useAv) { try { return htmlCurrent(type); } catch (e) { return -1; } }
        try { var c = av.getCurrentStreamInfo() || []; for (var i = 0; i < c.length; i++) if (c[i].type === type) return c[i].index; } catch (e) {}
        return -1;
    }
    /* The tracks of now, for the same file opened again. The Android list follows the decoders in the player, so the
       same index can be another track there: what the file calls it ("file") comes first. */
    function keepTracks(subs) {
        function name(type) {
            try { var c = av.getCurrentStreamInfo() || []; for (var i = 0; i < c.length; i++) if (c[i].type === type) return c[i].file || ""; } catch (e) {}
            return "";
        }
        return { audio: currentTrack("AUDIO"), text: currentTrack("TEXT"), subs: !!subs, audioFile: name("AUDIO"), textFile: name("TEXT") };
    }
    function keptTrack(type, index, file) {
        if (file) try {
            var all = av.getTotalTrackInfo() || [];
            for (var i = 0; i < all.length; i++) if (all[i].type === type && all[i].file === file) return all[i].index;
        } catch (e) {}
        return index;
    }
    function selectTrack(type, index) {
        if (type === "AUDIO" && audioLost) { audioLost = false; tickAt = Date.now(); bufAt = 0; }
        try { return useAv ? (av.setSelectTrack(type, index), true) : htmlSelect(type, index); } catch (e) { TV.log("track: " + e.message); return false; }
    }
    var subtitlesDisabled = true;
    function subtitlesOff(off) {
        subtitlesDisabled = !!off;
        if (!useAv) { if (off) { textOff(); lgShow(false); emit("onSubtitle", { text: "", dur: 0 }); } return; }
        try { av.setSilentSubtitle(!!off); } catch (e) {}
    }
    /* The video's own subtitles earlier or later (ms; positive = later) */
    var LG_SYNC_UNIT = 1;                                  // ms per unit of LG's setSubtitleSync (to confirm on the G5)
    function subtitleDelay(ms) {
        if (!cur) return;
        if (!useAv) { if (lgOn >= 0) { lgCall("setSubtitleSync", { sync: Math.round(ms / LG_SYNC_UNIT) }); TV.log("LG subtitles delay " + ms + " ms"); } return; }
        try { av.setSubtitlePosition(Math.round(ms)); } catch (e) { TV.log("subtitle delay: " + e.message); }
    }
    /* Subtitle Style for the subtitles LG draws itself (Settings > Subtitle Style). Seen on the G5: font
       sizes 0 to 4 (4 is huge, so Extra Large is 3), the colour by name, position 0 at the bottom and
       higher above. The background stays LG's own. */
    var LG_SIZE = { s: 0, m: 1, l: 2, xl: 3 }, LG_POS = { low: 0, high: 2 };
    function lgStyle() {
        if (lgOn < 0) return;
        var size = LG_SIZE[TV.pref("subSize")], pos = LG_POS[TV.pref("subPos")], color = TV.pref("subColor");
        lgCall("setSubtitleFontSize", { fontSize: size !== undefined ? size : 1 });
        lgCall("setSubtitleCharacterColor", { charColor: /^(white|yellow|cyan|green)$/.test(color) ? color : "white" });
        lgCall("setSubtitlePosition", { position: pos !== undefined ? pos : 0 });
    }
    TV.onPref(function (k) { if (/^sub(Size|Color|Pos|Bg)$/.test(k)) lgStyle(); });

    /* ---------- Stream Info: the picture, the sound and the connection, as the player sees them ----------
       Each value may be missing (each TV says different things). */
    function formatOf(url) {
        var u = String(url || "").toLowerCase().split("?")[0];
        return /\.m3u8$|\/hls\//.test(u) || /format=m3u8/.test(String(url)) ? "HLS" : /\.mpd$/.test(u) ? "DASH" : /\.mkv$/.test(u) ? "MKV" : /\.(mp4|m4v)$/.test(u) ? "MP4" :
               /\.avi$/.test(u) ? "AVI" : /\.ts$/.test(u) || /\/live\//.test(u) ? "MPEG-TS" : "";
    }
    function stats() {
        if (!cur) return null;
        var s = { format: formatOf(cur.url), engine: TV.WINDOWS ? "libmpv" : TV.IOS ? "KSPlayer" : TV.ANDROID ? "ExoPlayer" : useAv ? "Samsung AVPlay" : TV.WEBOS ? "LG webOS" : "HTML5" };
        var B = global.APLAndroid;
        // the Android app from 1.0.11 tells everything (the connection, the buffer, the lost frames)
        if (TV.ANDROID && B && typeof B.stats === "function") {
            try { var a = JSON.parse(B.stats() || "{}"); for (var k in a) if (a.hasOwnProperty(k)) s[k] = a[k]; return s; } catch (e) {}
        }
        if (useAv) {
            try {
                (av.getCurrentStreamInfo() || []).forEach(function (t) {
                    var x = {}; try { x = JSON.parse(t.extra_info || "{}"); } catch (e) {}
                    if (t.type === "VIDEO") { s.w = +x.Width || 0; s.h = +x.Height || 0; s.fps = +x.FrameRate || 0; s.vcodec = x.fourCC || ""; s.vbitrate = +x.Bit_rate || 0; }
                    if (t.type === "AUDIO") { s.acodec = x.fourCC || ""; s.channels = +x.channels || 0; s.rate = +x.sample_rate || 0; s.abitrate = +x.bit_rate || 0; }
                });
            } catch (e) {}
            if (s.fps > 1000) s.fps = s.fps / 1000;
            try { s.bandwidth = +av.getStreamingProperty("CURRENT_BANDWIDTH") || 0; } catch (e) {}
            return s;
        }
        if (video) {
            s.w = video.videoWidth || 0; s.h = video.videoHeight || 0;
            try { var q = video.getVideoPlaybackQuality && video.getVideoPlaybackQuality(); if (q) { s.dropped = q.droppedVideoFrames; s.frames = q.totalVideoFrames; } } catch (e) {}
            try { var b = video.buffered; if (b && b.length) s.buffered = Math.max(0, b.end(b.length - 1) - video.currentTime); } catch (e) {}
            var v = lgInfo.video, p = lgInfo.prog, vt = p && (p.videoTrackInfo || [])[0], at = p && (p.audioTrackInfo || [])[0];
            if (v) { s.w = v.width || s.w; s.h = v.height || s.h; s.fps = v.frameRate || 0; if (v.hdrType && v.hdrType !== "NONE") s.hdr = v.hdrType; }
            if (vt) { s.vcodec = vt.codec || ""; s.vbitrate = vt.bitRate || 0; if (!s.fps) s.fps = vt.frameRate || 0; }
            if (at) { s.acodec = at.codec || ""; s.channels = at.channels || 0; s.rate = at.sampleRate || 0; s.abitrate = at.bitRate || 0; }
            if (!s.format && lgInfo.container) s.format = lgInfo.container;
        }
        return s;
    }

    /* ---------- Quality: the qualities of a stream that has several ----------
       Android (the app from 1.0.11): its own player's list, changed without a break. Elsewhere, an HLS stream's
       master playlist is read once; a quality chosen plays that quality's own playlist (a movie where it was).
       Not offered when the sound comes in separate playlists (it would be lost). */
    var qCache = {};
    function absUrl(base, rel) {
        if (/^[a-z][a-z0-9+.-]*:\/\//i.test(rel)) return rel;
        var m = /^([a-z][a-z0-9+.-]*:\/\/[^\/?#]+)([^?#]*)/i.exec(base);
        if (!m) return rel;
        return rel.charAt(0) === "/" ? m[1] + rel : m[1] + m[2].replace(/[^\/]*$/, "") + rel;
    }
    function parseMaster(text, base, known) {
        if (!/#EXT-X-STREAM-INF/i.test(text) || /#EXT-X-MEDIA:[^\n]*TYPE=AUDIO[^\n]*URI=/i.test(text)) return null;
        var lines = String(text).split(/\r?\n/), out = [], byH = {};
        for (var i = 0; i < lines.length; i++) {
            var m = /^#EXT-X-STREAM-INF:(.*)$/i.exec(lines[i].trim());
            if (!m) continue;
            var j = i + 1;
            while (j < lines.length && (!lines[j].trim() || lines[j].trim().charAt(0) === "#")) j++;
            if (j >= lines.length) break;
            var uri = lines[j].trim(), res = /RESOLUTION=(\d+)x(\d+)/i.exec(m[1]) || [], bw = +((/(?:^|,)BANDWIDTH=(\d+)/i.exec(m[1]) || [])[1] || 0);
            if (!/^[a-z][a-z0-9+.-]*:\/\//i.test(uri) && !known) return null;      // a relative address, but where the master really is is not known
            var q = { url: absUrl(base, uri), w: +res[1] || 0, h: +res[2] || 0, bw: bw };
            var key = q.h ? "h" + q.h : "b" + bw;                                  // one per height: the best of each
            if (byH[key] && byH[key].bw >= bw) continue;
            if (byH[key]) out.splice(out.indexOf(byH[key]), 1);
            byH[key] = q; out.push(q);
        }
        out.sort(function (a, b) { return (b.h - a.h) || (b.bw - a.bw); });
        out.forEach(function (q, k) { q.id = k; });
        return out.length > 1 ? out : null;
    }
    /* #54: an HLS master whose sound is a separate track (RAI 1: EXT-X-MEDIA TYPE=AUDIO). Samsung's player keeps its
       smallest picture with it (720x408 while it says 5.6 Mb/s). When the picture shown is well below the master's best,
       it is opened again through the helper's copy with the best picture only, its sound kept (/hls/best: seen on the
       M8, 1920x1080 with the sound); remembered for that link. A helper from before 1.4.17 can't: left as it is. */
    var bestOf = {}, bestTried = {};
    function bestPicture(url, opts, h, my, ms) {
        if (!useAv || opts._best || adaptiveKind(url) !== "m3u8" || bestTried[url] || !TV.helper || !TV.helper.best) return;
        bestTried[url] = 1;
        TV.http(url, { timeout: 6000 }).then(function (r) {
            var t = r && r.status >= 200 && r.status < 300 ? String(r.text || "") : "";
            if (!/#EXT-X-MEDIA:[^\n]*TYPE=AUDIO[^\n]*URI=/i.test(t)) return;
            var top = 0;
            t.replace(/RESOLUTION=\d+x(\d+)/gi, function (m, y) { top = Math.max(top, +y); return m; });
            if (top < h + 200) return;
            return TV.helper.best(url).then(function (b) {
                if (!cur || cur.token !== my) return;
                TV.log("sound apart and " + h + "p shown of " + top + "p: the best picture through the helper");
                bestOf[url] = b;
                opts._best = true;
                if (!opts.live) opts.start = ms / 1000;
                open(b, opts, true);
            });
        }).catch(function (e) { TV.log("best picture: " + ((e && e.message) || e)); });
    }
    function readMaster(url) {
        return TV.http(url, { timeout: 8000 }).then(function (r) {
            if (r.status >= 200 && r.status < 300 && r.text) return parseMaster(r.text, r.url || url, true);
            if (r.status === 0 && TV.helper) return TV.helper.fetch(url, 8000).then(function (t) { return parseMaster(t, url, false); });
            return null;
        }).catch(function () { return null; });
    }
    function qualities() {
        if (!cur) return Promise.resolve(null);
        var c = cur, B = global.APLAndroid;
        if (TV.ANDROID && B && typeof B.videoTracks === "function") {
            try {
                var v = JSON.parse(B.videoTracks() || "{}");
                if (v.list && v.list.length > 1) return Promise.resolve({ native: true, current: v.override >= 0 ? v.override : "auto",
                    list: v.list.map(function (t) { return { id: t.index, w: t.w, h: t.h, bw: t.bitrate }; }).sort(function (a, b) { return (b.h - a.h) || (b.bw - a.bw); }) });
            } catch (e) {}
        }
        var master = c.opts._master || c.url;
        if (adaptiveKind(master) !== "m3u8") return Promise.resolve(null);
        var got = qCache[master] !== undefined ? Promise.resolve(qCache[master]) : readMaster(master).then(function (l) { qCache[master] = l; return l; });
        return got.then(function (l) {
            if (!l || cur !== c) return null;
            return { native: false, current: c.opts._variant !== undefined ? c.opts._variant : "auto", list: l };
        });
    }
    function setQuality(id) {
        if (!cur) return;
        var o = cur.opts, B = global.APLAndroid;
        if (TV.ANDROID && B && typeof B.selectVideo === "function" && o._master === undefined) {
            B.selectVideo(id === "auto" ? -1 : id | 0);
            TV.log("quality " + id);
            return;
        }
        var master = o._master || cur.url, l = qCache[master];
        if (!l) return;
        if (!o.live) o.start = position();
        if (id === "auto" || !l[id]) { delete o._master; delete o._variant; TV.log("quality: automatic"); open(master, o, true); }
        else { o._master = master; o._variant = id; TV.log("quality " + (l[id].h ? l[id].h + "p" : l[id].bw)); open(l[id].url, o, true); }
    }

    /* The video plane under the page: setting the window does not restart the stream */
    function setRect(r) { if (cur) cur.opts.rect = r; place(r); }

    /* Android: a live channel back from standby, or from another app after a while, starts again live. The stream
       paused for minutes or hours came back as a still picture, and the frozen picture made APL TV take HLS for the
       whole account (a KickPi box on Android TV 14, whose provider has no HLS). */
    var hiddenAt = 0, aliveAt = Date.now(), backAt = 0;
    function backLive(gap) {
        backAt = Date.now();
        if (!TV.ANDROID || !cur || !cur.opts.live || cur.opts.onHide || state() === "PAUSED") return false;
        TV.log("back after " + Math.round(gap / 1000) + " s: the channel starts again live");
        open(cur.url, cur.opts, true);
        return true;
    }
    // the page's timers stop while the box sleeps: a gap between two ticks is the box waking up
    if (TV.ANDROID) setInterval(function () {
        var now = Date.now(), gap = now - aliveAt;
        aliveAt = now;
        if (gap > 30000 && !document.hidden && now - backAt > 10000) backLive(gap);
    }, 5000);

    /* Samsung: in the background or in standby the player is closed, not only suspended. A suspended player kept the
       TV's decoder, and restored hours later, or after an error, it could leave Samsung's player stuck for every app
       until the TV was restarted (#27, a 2021 AU7000 on Tizen 6.0). Back in front, the video opens again where it
       was, paused if it was; a channel starts again live; a portal's link is asked again. */
    var shelved = null;
    function shelve() {
        var st = "NONE";
        try { st = av.getState(); } catch (e) {}
        clearTimeout(watchdog); clearTimeout(retryTimer);
        if (cur.failed) { closeAv(); return; }            // given up: nothing to open again
        if (!cur.opts.live && lastTime > 0) cur.opts.start = lastTime / 1000;
        shelved = { paused: st === "PAUSED" || userPaused };
        closeAv();
        TV.log("in the background: player closed");
    }
    function unshelve() {
        var s = shelved, c = cur;
        shelved = null;
        if (!c) return;
        TV.log("back in front: the " + (c.opts.live ? "channel" : "video") + " opens again");
        attempts = 0;
        c.opts._paused = s.paused;
        emit("onReconnect", 0);
        /* a link still being asked for (Stremio's app opened for its engine hides APL TV for a few seconds) is asked
           again; a portal's link, which lasts a short time only, too */
        var again = /^(stalker|media|stremio|free):/.test(c.url) ? c.url : /^stalker:/.test(c.opts._via || "") ? c.opts._via : "";
        if (again) play(again, c.opts);
        else open(c.url, c.opts, true);
    }

    document.addEventListener("visibilitychange", function () {
        var now = Date.now();
        if (document.hidden) hiddenAt = now;
        else tickAt = now;                  // the picture is given time to come back before "no picture" counts
        if (document.hidden && cur) {
            if (cur.opts.onHide) emit("onHide");
            else if (useAv && TV.TIZEN) shelve();
            else if (useAv && !TV.ANDROID) { try { av.suspend(); } catch (e) {} }
            else if (video && TV.WEBOS) { try { video.pause(); } catch (e) {} }
        } else if (!document.hidden && cur && useAv && shelved) {
            unshelve();
        } else if (!document.hidden && cur && useAv && !TV.TIZEN) {
            if (!(hiddenAt && now - hiddenAt > 30000 && now - backAt > 10000 && backLive(now - hiddenAt))) { try { av.restore(); } catch (e) {} }
        } else if (!document.hidden && cur && video && TV.WEBOS) {
            // Back in front on LG: a channel starts again live, a movie goes on where it was
            if (cur.opts.live) open(cur.url, cur.opts, true);
            else { try { video.play(); } catch (e) {} }
        }
    });

    // One schema for playback startup, Settings, the live panel and before/after comparison.
    var toneFields = [
        { key:"sdrScene", label:"Scene brightness", def:"auto", options:[["auto","Adaptive"],["fixed","Fixed"]],
          help:"Adjust gently as scenes change, or use a fixed curve. During conversion, open Picture Size to adjust live." },
        { key:"sdrWhite", label:"SDR paper white", def:"75", options:["60","70","75","80","85","90"].map(function (v) { return [v,v+"%"]; }),
          help:"Raise diffuse white for a brighter picture. Higher values leave less room for highlights." },
        { key:"sdrShadows", label:"Shadow recovery", def:"0", options:[["0","Off"],["1","Low"],["2","Medium"],["3","High"]],
          help:"Reveal detail near black while keeping true black. Try Low first." },
        { key:"sdrGamma", label:"Gamma", def:"22", options:["18","19","20","21","22","23","24","25"].map(function (v) { return [v,(Number(v)/10).toFixed(1)]; }),
          help:"2.2 is neutral. Lower values brighten the image. This adjusts the picture without changing the projector setting." },
        { key:"sdrMid", label:"Midtones", def:"0", options:["-3","-2","-1","0","1","2","3"].map(function (v) { return [v,v === "0" ? "Neutral" : (Number(v)>0 ? "+" : "")+v]; }),
          help:"Adjust the brightness of faces and other midtones while keeping black and peak white fixed." }
    ];
    var pctOptions = ["0","10","20","30","40","50","60","70","80","90","100"].map(function (v) {
        return [v, v === "0" ? "Off" : v + "%"];
    });
    var SDR_PRESETS = {
        off:    ["0",  "0",  "0",  "0"],
        cinema: ["50", "50", "40", "60"],
        vivid:  ["80", "90", "80", "80"]
    };
    function defaultSdrPreset() {
        try { return (TV.ANDROID && global.APLAndroid && global.APLAndroid.isShield && global.APLAndroid.isShield()) ? "cinema" : "off"; }
        catch (e) { return "off"; }
    }
    var sdrFields = [
        { key:"sdrEnhance", label:"SDR Cinema Enhancement", def:"off",
          options:[["off","Off"],["cinema","Cinema (Subtle)"],["vivid","Vivid (Pseudo-HDR)"],["custom","Custom"]],
          help:"GPU enhancement for SDR videos on capable devices (Shield TV, modern Android): FidelityFX CAS detail, scene-adaptive highlight pop, skin-safe vibrance, and 8-bit de-banding. Never alters HDR/Dolby Vision." },
        { key:"sdrDetail", label:"Detail (CAS)", def:"50", options:pctOptions,
          help:"Contrast-adaptive sharpening that restores soft texture detail with zero white edge halos." },
        { key:"sdrContrast", label:"Contrast & Highlight Pop", def:"50", options:pctOptions,
          help:TV.WINDOWS ? "Adjusts contrast and highlight expansion." : "Lifts midtones and highlights into available headroom. Black and peak white stay fixed. Choose Off under SDR Cinema Enhancement for native playback." },
        { key:"sdrVibrance", label:"Vibrance (Skin-Safe)", def:"40", options:pctOptions,
          help:"Enriches muted colors while protecting natural skin tones." },
        { key:"sdrDeband", label:"8-Bit De-Banding", def:"60", options:pctOptions,
          help:"Smooths blocky 8-bit color banding in dark skies, fog, and compressed SDR/IPTV streams." },
        { key:"sdrQuality", label:"Processing Quality", def:"auto",
          options:[["auto","Auto (Recommended)"],["perf","Performance"],["high","High"],["pro","Cinema Pro"]],
          help:"Auto selects Performance on lightweight TV GPUs, Cinema Pro (9-tap luminance CAS & dual-threshold de-banding) on Shield TV and flagship GPUs, and High on 4K60. Cinema Pro adds local contrast and multi-scale detail on capable GPUs below 4K. Auto can pause effects during sustained frame drops." }
    ];
    // Older Android bridges reject unknown tuple lengths, including for HDR.
    var supportsSdrLight = false;
    try {
        supportsSdrLight = !!(TV.ANDROID && !TV.IOS && global.APLAndroid &&
            global.APLAndroid.supportsSdrBrightness && global.APLAndroid.supportsSdrBrightness());
    } catch (e) {}
    if (supportsSdrLight) {
        // Detail, contrast, vibrance, de-banding. Leave quality under user control.
        SDR_PRESETS.projector = ["90", "0", "20", "0"];
        sdrFields[0].options.splice(3, 0, ["projector", "Projector"]);
        sdrFields[0].help = "Projector lifts SDR midtones and keeps fine detail without de-banding. Off uses native SDR video on the next play. HDR conversion stays separate.";
        sdrFields.push({ key:"sdrBrightness", label:"SDR Brightness", def:"0", options:pctOptions,
            help:"Lifts SDR shadows and midtones while keeping black and peak white fixed. Start at 60% for a projector." });
    }
    // The HDR choice is a different setting and never decides this one. Until 1.5.0.196 SDR always adapted.
    var supportsSdrScene = supportsSdrLight && TV.sdrFeature("scene");
    if (supportsSdrScene) sdrFields.push({ key:"sdrAdapt", label:"SDR Scene Adaptation", def:"auto",
        options:[["auto","Auto"],["fixed","Fixed"]],
        help:"Auto adds a little less highlight pop in bright scenes and a little more in dark ones. Fixed uses one curve and measures nothing. Works with Contrast & Highlight Pop. HDR has its own setting." });
    function presetBrightness(name) { return name === "projector" ? "60" : "0"; }
    function toneValue(field) {
        var v = TV.pref(field.key);
        if (field.key === "sdrEnhance" && !v) v = defaultSdrPreset();
        return field.options.some(function (o) { return o[0] === v; }) ? v : field.def;
    }
    function sdrTuple(sdrValues) {
        var preset = sdrValues ? sdrValues[0] : toneValue(sdrFields[0]);
        var sliders = SDR_PRESETS[preset]
            ? SDR_PRESETS[preset].slice()
            : (sdrValues && sdrValues.length >= 5
                ? sdrValues.slice(1, 5)
                : [toneValue(sdrFields[1]), toneValue(sdrFields[2]), toneValue(sdrFields[3]), toneValue(sdrFields[4])]);
        var qual = (sdrValues && sdrValues.length >= 6) ? sdrValues[5] : toneValue(sdrFields[5]);
        var brightness = "0";
        if (supportsSdrLight) brightness = SDR_PRESETS[preset] ? presetBrightness(preset)
            : (sdrValues && sdrValues[6] || toneValue(sdrFields[6]));
        var fixed = supportsSdrScene && (sdrValues && sdrValues[7] || toneValue(sdrFields[7])) === "fixed";
        return { sliders: sliders, qual: qual || "auto", brightness:brightness, fixed:fixed && Number(sliders[1]) > 0 };
    }
    function toneValues(values, mode) {
        var hdr = (mode === "sdr" ? toneFields.map(toneValue) : (values || toneFields.map(toneValue)))
            .concat(TV.pref("sdrTiming") === "on" ? "1" : "0");
        var sdr = sdrTuple(mode === "sdr" ? values : null);
        var hasSdr = mode === "sdr" || Number(sdr.brightness) > 0 || sdr.sliders.some(function (x) { return Number(x) > 0; });
        if (!hasSdr) return hdr.join(",");
        var out = hdr.concat(sdr.sliders);
        if (mode === "sdr" || sdr.qual !== "auto" || Number(sdr.brightness) > 0 || sdr.fixed) out.push(sdr.qual);
        if (Number(sdr.brightness) > 0 || sdr.fixed) out.push(sdr.brightness);
        if (sdr.fixed) out.push("fixed");
        return out.join(",");
    }
    // The picture from before the Projector preset, so that trying it costs nothing.
    function keepBeforeProjector(before) {
        if (before[0] !== "projector") TV.save("sdrBeforeProjector", before.slice());
    }
    function beforeProjector() {
        var v = TV.load("sdrBeforeProjector", null);
        return toneValue(sdrFields[0]) === "projector" && v && v.length ? v : null;
    }
    function restoreBeforeProjector() {
        var v = beforeProjector();
        if (!v) return null;
        sdrFields.forEach(function (field, i) {
            var known = field.options.some(function (o) { return o[0] === v[i]; });
            TV.setPref(field.key, known ? v[i] : field.def);
        });
        TV.save("sdrBeforeProjector", null);
        return sdrFields.map(toneValue);
    }
    /* iPhone and iPad: the same curves for SDR films, without detail, scene adaptation or HDR conversion. Off unless
       turned on (ios/AuraTV/SdrPicture.swift). */
    TV.iosPicture = {
        fields: [["iosContrast", "contrast"], ["iosVibrance", "vibrance"], ["iosBrightness", "brightness"]],
        can: function () {
            try { return !!(TV.IOS && global.APLAndroid && global.APLAndroid.sdrPicture && global.APLAndroid.sdrPicture()); } catch (e) { return false; }
        },
        percent: function (key) {
            var v = TV.pref(key);
            return pctOptions.some(function (o) { return o[0] === v; }) ? v : key === "iosContrast" ? "50" : key === "iosVibrance" ? "40" : "0";
        },
        options: pctOptions,
        value: function () {
            if (TV.pref("iosPicture") !== "on") return "off";
            return this.fields.map(function (f) { return TV.iosPicture.percent(f[0]); }).join(",");
        },
        send: function () { if (this.can()) try { global.APLAndroid.property("AURA_SDR_PICTURE", this.value()); } catch (e) {} },
        why: function (p) {
            return p.why === "" ? T("Running") :
                p.why === "hdr" ? T("Resting: this film is HDR and keeps its own picture") :
                p.why === "apple" ? T("Resting: this film plays with Apple's player") :
                p.why === "pip" ? T("Resting: picture-in-picture shows the film's own picture") :
                p.why === "hot" ? T("Resting: the device is hot") :
                p.why === "power" ? T("Resting: Low Power Mode is on") :
                p.why === "slow" ? T("Resting: too slow for this film on this device") :
                p.why === "next" ? T("From the next film on") :
                p.why === "live" ? T("Not used for live channels") : T("Resting: this film's format cannot be changed");
        }
    };
    TV.tone = {
        keepBeforeProjector:keepBeforeProjector, beforeProjector:beforeProjector, restoreBeforeProjector:restoreBeforeProjector,
        encoded:toneValues, fields:toneFields, sdrFields:sdrFields, presets:SDR_PRESETS, read:toneValue,
        defaultSdrPreset:defaultSdrPreset, presetBrightness:presetBrightness,
        mode:function () {
            try { return cur && cur.sdr && TV.ANDROID && global.APLAndroid.toneMode ? (global.APLAndroid.toneMode() || "") : ""; }
            catch (e) { return ""; }
        },
        session:function () {
            try { return cur && cur.sdr && TV.ANDROID && global.APLAndroid.toneSession ? global.APLAndroid.toneSession() : 0; }
            catch (e) { return 0; }
        },
        canSplit:function () {
            return !!(TV.ANDROID && global.APLAndroid && global.APLAndroid.previewSdrSplit);
        },
        apply:function (id, values, mode, split) {
            if (split && mode === "sdr" && this.canSplit()) {
                try { return !!id && global.APLAndroid.previewSdrSplit(id, toneValues(values, mode)); }
                catch (e) { return false; }
            }
            try { return !!id && global.APLAndroid.adjustTone(id, toneValues(values, mode)); }
            catch (e) { return false; }
        }
    };

    var STAGE_PRESETS = {
        direct: ["0",  "0",  "cube"],
        studio: ["30", "20", "cube"],
        cinema: ["50", "40", "cube"],
        wide:   ["80", "60", "sphere"]
    };
    var stageFields = [
        { key: "winAudioStagePreset", label: "Preset", def: "cinema",
          options: [["direct", "Direct (Dry)"], ["studio", "Studio"], ["cinema", "Cinema"], ["wide", "Wide Theater"], ["custom", "Custom"]],
          help: "Direct uses dry headphone rendering. Cinema and Wide Theater add early reflections and room ambience." },
        { key: "winAudioStageWidth", label: "Soundstage Width", def: "50", options: pctOptions,
          help: "Changes simulated room size, distance and early reflections. Distance-compensated so widening the stage does not boost reverb on voices." },
        { key: "winAudioStageAmbience", label: "Room Ambience", def: "40", options: pctOptions,
          help: "Controls room reverb tail. Lower it for tighter, cleaner dialogue." },
        { key: "winAudioStageGeometry", label: "Ceiling & Fronts", def: "cube",
          options: [["cube", "Wide Fronts"], ["sphere", "High Ceiling"]],
          help: "Changes how the headphone renderer maps virtual positions onto a cube or sphere." },
        { key: "winBass", label: "Headphone bass", def: "0",
          options: [["0", "Reference"], ["1", "+1 dB"], ["2", "+2 dB"], ["3", "+3 dB"], ["4", "+4 dB"], ["5", "+5 dB"], ["6", "+6 dB"]] },
        { key: "winAudioStageDialogue", label: "Dialogue Focus", def: "natural",
          options: [["natural", "Natural"], ["dry", "Dry Center"]],
          help: "Dry Center routes the center dialogue channel straight to both ears with zero room reverb or reflections while surrounds, heights and Atmos objects keep the full soundstage." },
        { key: "winAudioStageDfEq", label: "Diffuse-Field EQ", def: "0",
          options: [["0", "Off"], ["1", "On"]],
          help: "Equalizes the KEMAR HRTF diffuse-field response for more neutral timbre while keeping spatial cues. Applies in Virtual Room mode." },
        { key: "winAudioStageRoom", label: "Acoustic Room", def: "virtual",
          options: [["virtual", "Virtual Room (KEMAR)"], ["brir", "Studio BRIR · BBC KU100"]],
          help: "Virtual Room renders objects through a tunable synthetic room. Studio BRIR renders through the measured BBC R&D 9.1.4 listening room (install in Audio settings)." }
    ];
    function stageRead(field) {
        var v = TV.pref(field.key);
        return field.options.some(function (o) { return o[0] === v; }) ? v : field.def;
    }
    function stagePackReady() {
        try {
            if (!global.APLAndroid || !global.APLAndroid.audioStatus) return false;
            var st = JSON.parse(global.APLAndroid.audioStatus() || "{}") || {};
            return st.objectPack === "ready";
        } catch (e) { return false; }
    }
    function stageBrirReady(live) {
        try {
            if (TV.IOS || !global.APLAndroid || !global.APLAndroid.audioStatus) return false;
            var st = JSON.parse(global.APLAndroid.audioStatus() || "{}") || {};
            return st.brirPack === "ready" && (!live || TV.WINDOWS || st.brirLoaded === true);
        } catch (e) { return false; }
    }
    function stageValues(values) {
        var preset = values ? values[0] : stageRead(stageFields[0]);
        if (STAGE_PRESETS[preset]) {
            var p = STAGE_PRESETS[preset];
            return [preset, p[0], p[1], p[2]];
        }
        var w = values && values.length >= 2 ? values[1] : stageRead(stageFields[1]);
        var a = values && values.length >= 3 ? values[2] : stageRead(stageFields[2]);
        var g = values && values.length >= 4 ? values[3] : stageRead(stageFields[3]);
        return ["custom", w, a, g];
    }
    function stageExtras(values) {
        if (values && values.length >= 6) {
            return [
                values[5] === "dry" ? "dry" : "natural",
                values[6] === "1" ? "1" : "0",
                values[7] === "brir" ? "brir" : "virtual"
            ];
        }
        if (values) return ["natural", "0", "virtual"];
        return [
            stageRead(stageFields[5]),
            stageRead(stageFields[6]),
            stageBrirReady() ? stageRead(stageFields[7]) : "virtual"
        ];
    }
    function stageAllValues() {
        var base = stageValues();
        var ex = stageExtras();
        return [base[0], base[1], base[2], base[3], stageRead(stageFields[4]), ex[0], ex[1], ex[2]];
    }
    function stageSpec(values) {
        var base = stageValues(values);
        var ex = stageExtras(values);
        if (ex[0] === "natural" && ex[1] === "0" && ex[2] === "virtual") return base.join(",");
        return base.concat(ex).join(",");
    }
    function stageSummary(values) {
        var v = stageValues(values);
        var ex = stageExtras(values);
        if (ex[2] === "brir" && !stageBrirReady(true)) ex[2] = "virtual";
        if (ex[2] === "brir") return "Studio BRIR · BBC KU100" + (ex[0] === "dry" ? " · Dry Center" : "");
        if (v[1] === "0" && v[2] === "0" && v[3] !== "sphere" && ex[0] !== "dry" && ex[1] !== "1") return "Direct (Dry)";
        var names = { direct: "Direct", studio: "Studio", cinema: "Cinema", wide: "Wide Theater", custom: "Custom" };
        return (names[v[0]] || "Custom") + " · " + v[1] + "% width · " + v[2] + "% ambience" +
            (v[3] === "sphere" ? " · High Ceiling" : "") +
            (ex[0] === "dry" ? " · Dry Center" : "") +
            (ex[1] === "1" ? " · DF-EQ" : "");
    }
    TV.audioStage = {
        fields: stageFields, presets: STAGE_PRESETS, read: stageRead, values: stageValues,
        allValues: stageAllValues, packReady: stagePackReady, brirReady: stageBrirReady,
        spec: stageSpec, summary: stageSummary,
        canTune: function () {
            if ((!TV.WINDOWS && (!TV.ANDROID || TV.IOS)) || !global.APLAndroid) return false;
            var mode = audioMode();
            if (mode !== "auto" && mode !== "objects" && !(cur && cur.opts._compareAtmos)) return false;
            try {
                var st = JSON.parse((global.APLAndroid.audioStatus && global.APLAndroid.audioStatus()) || "{}") || {};
                return objectsSeen(st);
            } catch (e) { return false; }
        },
        apply: function (values) {
            if ((!TV.WINDOWS && (!TV.ANDROID || TV.IOS)) || !global.APLAndroid) return false;
            var spec = stageSpec(values);
            try {
                if (values && values.length > 4 && global.APLAndroid.property)
                    global.APLAndroid.property("AURA_HEADPHONE_BASS", String(values[4]));
                if (typeof global.APLAndroid.adjustAudioStage === "function") return !!global.APLAndroid.adjustAudioStage(spec);
                if (typeof global.APLAndroid.property === "function") { global.APLAndroid.property("AURA_AUDIO_STAGE", spec); return true; }
            } catch (e) {}
            return false;
        }
    };

    /* Aura Surround: ordinary 5.1 and 7.1 on headphones, made by the Android and Windows apps (AuraSurround.java,
       WindowsSurround.cs). They decide per track and output; this page only says what was asked for and why it runs or not.
       Apps from before 1.5.0.198 have no "surround" in their status: nothing of it is shown there. */
    var surroundReasons = {
        spatial_unknown: function (o) { return T("The system does not say whether its own 3D sound is on for {name}.", { name: o }); },
        system_spatial: function () { return T("The system's own 3D sound is on, so Aura leaves the sound alone."); },
        explicit_output: function () { return T("Needs Automatic as the audio output."); },
        unknown_output: function () { return T("The audio output is not known."); },
        not_headphones: function () { return T("Only for headphones. Other outputs keep their normal sound."); },
        underruns: function () { return T("Stopped for this video: the sound could not keep up."); },
        renderer_error: function () { return T("Stopped for this video: it could not start."); },
        device: function () { return T("This device is not fast enough."); },
        device_sdr: function () { return T("This device cannot do it together with the SDR picture."); },
        decoder_stereo: function () { return T("The decoder on this device only gives two channels for this track."); },
        sample_rate: function () { return T("This track's sample rate is not supported."); },
        layout: function () { return T("This track's speaker layout is not supported."); },
        dry_comparison: function () { return T("Aura Atmos is off: you hear the ordinary sound."); },
        live: function () { return T("Not used for live TV."); },
        stereo: function () { return T("This track is stereo."); }
    };
    TV.surround = {
        status: function () {
            try {
                if (TV.IOS || !global.APLAndroid || !global.APLAndroid.audioStatus) return null;
                var s = (JSON.parse(global.APLAndroid.audioStatus() || "{}") || {}).surround;
                return s && typeof s.processor === "string" ? s : null;
            } catch (e) { return null; }
        },
        bass: function () { var b = TV.pref("surroundBass"); return String((b === "same" ? TV.pref("winBass") : b) || "0"); },
        spec: function (opts) {
            return [TV.pref("auraSurround") === "auto" ? "auto" : "off", TV.pref("surroundWidth") === "wide" ? "wide" : "normal",
                    TV.pref("surroundCenter") === "direct" ? "direct" : "front", TV.surround.bass()].join(",") + (opts && opts._atmosFailed ? ",bed" : "");
        },
        send: function (opts) {
            if (!TV.surround.status() || !global.APLAndroid.property) return;
            try {
                global.APLAndroid.property("AURA_SURROUND_OUTPUT", TV.pref("surroundOutput") || "");
                global.APLAndroid.property("AURA_SURROUND", TV.surround.spec(opts));
            } catch (e) {}
        },
        why: function (s) { var f = s && surroundReasons[s.reason]; return f ? f(s.output || "") : ""; }
    };
    TV.onPref(function (k) {
        if (/^(auraSurround|surroundWidth|surroundCenter|surroundBass|surroundOutput|winBass)$/.test(k)) TV.surround.send(cur && cur.opts);
    });

    TV.player = {
        pictureMode: pictureMode,
        comparisonEngine: comparisonEngine, comparePlayer: comparePlayer, auraAtmos: auraAtmos, switchAuraAtmos: switchAuraAtmos, setAtmosPreference: setAtmosPreference, switchWindowsPicture: switchWindowsPicture,
        play: play, stop: stop, state: state, pause: pause, resume: resume, toggle: toggle, position: position, duration: duration, seekTo: seekTo,
        tracks: tracks, currentTrack: currentTrack, selectTrack: selectTrack, subtitlesOff: subtitlesOff, subtitleDelay: subtitleDelay, setRect: setRect, setPicture: setPicture,
        current: function () { return cur; }, isBuffering: function () { return !!(cur && buffering); }, FULL: FULL, native: useAv,
        backAt: function () { return backAt; },
        streamInfo: function () { return useAv && cur ? streamInfo() : null; },
        stats: stats, qualities: qualities, setQuality: setQuality
    };
})(window);
