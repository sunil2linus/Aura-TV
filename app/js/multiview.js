/* ============================================================
   multiview.js: up to 4 channels at once (TiviMate's Multiview).
   The first tile plays with sound (AVPlay); the others are silent extra
   players (AVPlayStore on recent screens, else a <video>). Whether a
   screen can decode several streams at once depends on its chip: a tile
   that cannot play says so.
   Arrows: choose a tile. OK: empty tile -> pick a channel; full tile ->
   its sound (it becomes the main one). OK held: full screen, change,
   remove. Back: full screen on the channel with sound.
   Touch and mouse: a tap on a tile is OK on it, held is OK held.
   What a device may do is in capacity(): an app says how many players it
   can run (APLAndroid.mvCapacity), the window says if two channels fit,
   and a decoder that gave up counts for the next five minutes.
   ============================================================ */
(function (global) {
    "use strict";

    var TV = global.TV, el = TV.el, esc = TV.esc, T = TV.t, D = TV.data, K = TV.KEY;
    var root, slots = [null, null, null, null], players = [null, null, null, null], tiles = [], focus = 0, open = false, layout = 2;
    var picker = null, limit = null, retry = false, drawn = "";
    var ROOM = 480, SLOW_MS = 20000, LIMIT_MS = 300000;      // ROOM: the window's shorter side, in dp or points

    /* ---------- what this device and this window can do ---------- */
    function isMobile() { return !!(document.body && document.body.classList.contains("is-mobile")); }
    function bridge() { return TV.ANDROID && global.APLAndroid || null; }
    /* {players, w, h} from the app; null from an app before 1.5.0.200 and on Samsung and LG TVs */
    function appSays() {
        var B = bridge();
        try {
            var c = B && B.mvCapacity ? JSON.parse(B.mvCapacity() || "null") : null;
            return c && typeof c === "object" && c.players >= 1 ? c : null;
        } catch (e) { return null; }
    }
    /* The window's shorter side: a phone has under 480 either way up, an unfolded phone, a tablet and half an iPad more */
    function shorter(cap) {
        var w = cap && +cap.w, h = cap && +cap.h;
        if (!(w > 0 && h > 0)) {
            try {
                var vp = JSON.parse(global.APLAndroid.viewportInfo() || "{}");
                var k = vp.logicalWidth > 0 ? vp.logicalWidth / vp.w : 1;
                w = vp.w * k; h = vp.h * k;
            } catch (e) { return 0; }
        }
        return Math.min(w, h) || 0;
    }
    function needsRoom() { return isMobile() || !!TV.WINDOWS; }
    function fits() { return !needsRoom() || shorter(appSays()) >= ROOM; }
    function players4() {
        var cap = appSays();
        // Televisions keep the four tiles they have; tablets and computers start with two until four are proven on them
        return needsRoom() ? (cap ? Math.min(2, cap.players) : 1) : (cap ? Math.min(4, cap.players) : 4);
    }
    /* { players: 1 to 4, why: "" | "device" | "window" | "seen" } */
    function capacity() {
        var n = players4();
        if (n < 2) return { players: 1, why: "device" };
        if (!fits()) return { players: 1, why: "window" };
        if (limit && Date.now() - limit.at > LIMIT_MS) limit = null;
        if (limit && limit.players < n) return { players: limit.players, why: "seen" };
        return { players: n, why: "" };
    }
    function can() { return capacity().players > 1; }
    function active() { return slots.filter(function (c, i) { return c && !c._mvErr && (i === 0 || players[i] && players[i].kind); }).length; }

    /* The page's pixels to the 1920 x 1080 that the apps place their video in */
    function stage(r) {
        var d = document.documentElement, vw = d && d.clientWidth || 1920, vh = d && d.clientHeight || 1080;
        if (!bridge()) return r;
        return [Math.round(r[0] * 1920 / vw), Math.round(r[1] * 1080 / vh), Math.round(r[2] * 1920 / vw), Math.round(r[3] * 1080 / vh)];
    }

    function rects() {
        if (document.body && document.body.classList.contains("is-mobile")) {
            var vw = (document.documentElement && document.documentElement.clientWidth) || 720;
            var vh = (document.documentElement && document.documentElement.clientHeight) || 1280;
            if (document.body.classList.contains("is-portrait")) {
                // Below the way out: its height and the notch above it, as the style sheet has them
                var css = global.getComputedStyle ? global.getComputedStyle(document.documentElement) : null;
                var px = function (k, d) { return css && parseInt(css.getPropertyValue(k), 10) || d; };
                var top = Math.max(96, 30 + px("--p-tap", 60) + px("--sat", 0)), avail = Math.max(360, vh - top - 112);
                if (layout === 2) {
                    var th = Math.min(Math.floor(avail / 2), Math.round(vw * 9 / 16));
                    var y0 = top + Math.max(0, Math.floor((avail - th * 2) / 2));
                    return [[0, y0, vw, th], [0, y0 + th, vw, th]];
                }
                var hw = Math.floor(vw / 2), hh = Math.floor(avail / 2);
                return [[0, top, hw, hh], [hw, top, hw, hh], [0, top + hh, hw, hh], [hw, top + hh, hw, hh]];
            }
            var lhw = Math.floor(vw / 2), lhh = Math.floor(vh / 2);
            if (layout === 2) {
                var lh = Math.min(vh, Math.round(lhw * 9 / 16));
                var ly = Math.max(0, Math.floor((vh - lh) / 2));
                return [[0, ly, lhw, lh], [lhw, ly, lhw, lh]];
            }
            return [[0, 0, lhw, lhh], [lhw, 0, lhw, lhh], [0, lhh, lhw, lhh], [lhw, lhh, lhw, lhh]];
        }
        if (layout === 2) return [[0, 270, 960, 540], [960, 270, 960, 540]];
        return [[0, 0, 960, 540], [960, 0, 960, 540], [0, 540, 960, 540], [960, 540, 960, 540]];
    }

    /* ---------- extra (silent) players ---------- */
    function Extra(i) { this.i = i; this.kind = ""; this.p = null; this.v = null; this.obj = null; }
    Extra.prototype.play = function (url, r, onErr, onWait) {
        this.stop();
        var self = this, B = bridge(), cap = appSays();
        this.url = url; this.onErr = onErr; this.onWait = onWait;
        if (B && B.mvPlay && (cap ? cap.players > 1 : !isMobile() && B.supportsNativeMultiview && B.supportsNativeMultiview())) {
            try {
                var q = stage(r);
                if (B.mvPlay(this.i, url, q[0], q[1], q[2], q[3]) !== false) {
                    this.kind = "android-exo";
                    if (cap) this.timer = setTimeout(function () { self.timer = 0; if (self.onWait) self.onWait(true); }, SLOW_MS);
                    TV.log("multiview: tile " + this.i + " with the app's own player");
                    return;
                }
            } catch (e) { TV.log("android multiview unavailable: " + e.message); }
        }
        if (cap) { onErr("decoder"); return; }
        var store = global.webapis && global.webapis.avplaystore;
        if (store && store.getPlayer && !TV.PREVIEW) {
            try {
                this.obj = el("object"); this.obj.type = "application/avplayer";
                this.obj.style.cssText = "position:fixed;left:0;top:0;width:1920px;height:1080px";
                TV.$("mv").appendChild(this.obj);
                this.p = store.getPlayer();
                this.p.open(url);
                this.p.setListener({ onerror: function (e) { TV.log("multiview extra error " + e); onErr(String(e)); }, onbufferingstart: function () {}, onbufferingcomplete: function () {} });
                this.p.setDisplayRect(r[0], r[1], r[2], r[3]);
                this.p.prepareAsync(function () { try { self.p.play(); } catch (e) { onErr(e.message); } }, function (e) { TV.log("multiview extra prepare " + (e && e.name)); onErr(String(e && e.name || e)); });
                this.kind = "store";
                TV.log("multiview: tile " + this.i + " with AVPlayStore");
                return;
            } catch (e) { TV.log("avplaystore unavailable: " + e.message); this.stop(); }
        }
        var v = this.v = el("video", "pvideo");
        v.muted = true; v.autoplay = true; v.playsInline = true;
        try { v.setAttribute("playsinline", ""); v.setAttribute("webkit-playsinline", ""); } catch (e) {}
        v.style.left = r[0] + "px"; v.style.top = r[1] + "px"; v.style.width = r[2] + "px"; v.style.height = r[3] + "px";
        TV.$("mv").appendChild(v);
        v.addEventListener("error", function () { onErr("video " + (v.error && v.error.code)); });
        v.src = url;
        var pr = v.play(); if (pr && pr.catch) pr.catch(function (e) { onErr(e.message); });
        this.kind = "video";
        TV.log("multiview: tile " + this.i + " with <video>");
    };
    Extra.prototype.stop = function () {
        if (this.kind === "android-exo" && global.APLAndroid && global.APLAndroid.mvStop) {
            try { global.APLAndroid.mvStop(this.i); } catch (e) {}
        }
        clearTimeout(this.timer); this.timer = 0;
        this.onErr = this.onWait = null; this.url = "";
        if (this.p) { try { this.p.stop(); } catch (e) {} try { this.p.close(); } catch (e) {} this.p = null; }
        if (this.obj && this.obj.parentNode) this.obj.parentNode.removeChild(this.obj);
        if (this.v) { try { this.v.pause(); this.v.removeAttribute("src"); this.v.load(); } catch (e) {} if (this.v.parentNode) this.v.parentNode.removeChild(this.v); this.v = null; }
        this.obj = null; this.kind = "";
    };

    /* Another place on the screen, without opening the channel again. False: this player has to start again. */
    Extra.prototype.place = function (r) {
        var q = stage(r), B = bridge();
        if (!this.kind) return true;
        if (this.kind === "android-exo") { if (!B.mvRect || !appSays()) return false; B.mvRect(this.i, q[0], q[1], q[2], q[3]); return true; }
        if (this.p) { try { this.p.setDisplayRect(r[0], r[1], r[2], r[3]); } catch (e) { return false; } }
        if (this.v) { this.v.style.left = r[0] + "px"; this.v.style.top = r[1] + "px"; this.v.style.width = r[2] + "px"; this.v.style.height = r[3] + "px"; }
        return true;
    };

    /* ---------- tiles ---------- */
    var WHY = {
        decoder: "This screen cannot play one more channel at once.",
        stream: "This channel did not start.",
        wait: "Still waiting for this channel…"
    };
    function draw() {
        if (picker) picker.cancel();
        root.innerHTML = "";
        tiles = [];
        var rs = rects(), hand = needsRoom();
        drawn = JSON.stringify(rs);
        rs.forEach(function (r, i) {
            var t = el("div", "mvt" + (i === 0 && slots[0] ? " is-audio" : ""));
            t.style.left = r[0] + "px"; t.style.top = r[1] + "px"; t.style.width = r[2] + "px"; t.style.height = r[3] + "px";
            var ch = slots[i];
            if (!ch) t.innerHTML = "<div class='mvt__empty'><div class='mvt__plus'>" + TV.icon("plus", 44) + "</div><span>" + esc(T("Add a channel")) + "</span></div>";
            else {
                t.innerHTML = "<div class='mvt__label'><span class='mvt__audio'>" + TV.icon("speaker", 22) + "</span><span>" + esc(ch.num + "  " + ch.name) + "</span></div>" +
                    (hand ? "<div class='mvt__stop' role='button' aria-label='" + esc(T("Remove")) + "'>" + "×" + "</div>" : "") +
                    (ch._mvErr ? "<div class='mvt__err'>" + esc(T(WHY[ch._mvErr] || WHY.decoder)) + "</div>" : "");
            }
            if (i === focus) t.classList.add("is-focused");
            root.appendChild(t);
            tiles.push(t);
        });
        if (hand) root.appendChild(el("div", "mvui__close", TV.icon("expand", 26) + "<span>" + esc(T("Full Screen")) + "</span>"));
        root.appendChild(el("div", "mvui__hint", esc(isMobile() ? T("Tap a channel for its sound · Hold for options") : T("OK: sound or add · Hold OK: options · Back: full screen"))));
    }
    function start(i) {
        var ch = slots[i], r = rects()[i];
        if (!ch) return;
        ch._mvErr = "";
        if (i === 0) {
            TV.player.play(D.streamUrl(ch), { live: true, rect: stage(r), onPlaying: function () { mainPlays(ch); }, onError: function (e) { TV.log("multiview main: " + e); mainFailed(ch); } });
            D.pushRecent(ch.id);
        } else {
            players[i] = players[i] || new Extra(i);
            players[i].play(D.streamUrl(ch), r, function (e) { tileFailed(i, ch, e); }, function (on) { ch._mvErr = on ? "wait" : ""; if (open) draw(); });
        }
    }
    /* A tile without sound gave up: only that one stops. Out of decoders (or an older app, which does not say why), the
       number that did play is the limit for a while. */
    function tileFailed(i, ch, e) {
        if (!open || slots[i] !== ch) return;
        var why = e === "stream" ? "stream" : "decoder";
        if (players[i]) players[i].stop();
        ch._mvErr = why;
        if (why === "decoder" && appSays()) limit = { players: Math.max(1, active()), at: Date.now() };
        draw();
    }
    /* The channel with sound comes first: when it stops with others beside it, it is tried once more alone */
    function mainFailed(ch) {
        if (!open || slots[0] !== ch) return;
        if (!retry && active() > 1) { retry = true; stopExtras(); start(0); return; }
        ch._mvErr = "stream";
        var alone = retry; retry = false;
        if (alone) for (var i = 1; i < rects().length; i++) if (slots[i] && !slots[i]._mvErr) start(i);
        draw();
    }
    function mainPlays(ch) {
        if (!open || slots[0] !== ch) return;
        if (retry) {
            retry = false;
            for (var i = 1; i < 4; i++) if (slots[i] && !slots[i]._mvErr) slots[i]._mvErr = "decoder";
            limit = { players: 1, at: Date.now() };
            draw();
        } else if (ch._mvErr) { ch._mvErr = ""; draw(); }
    }
    function stopExtras() { for (var i = 1; i < 4; i++) if (players[i]) players[i].stop(); }
    /* The window changed (a rotation, a fold, split screen, a desktop window): the tiles move, the channels play on.
       No room for two any more: the one with sound goes on, full screen. */
    function relayout() {
        if (!open) return;
        if (!fits()) {
            var ch = slots[0];
            closeMv(true);
            if (ch && TV.toast) TV.toast(T("There is no room for two channels here. {name} plays on.", { name: ch.name }));
            return;
        }
        var rs = rects();
        if (drawn === JSON.stringify(rs)) return;
        draw();
        TV.player.setRect(stage(rs[0]));
        for (var i = 1; i < rs.length; i++) if (players[i] && !players[i].place(rs[i])) start(i);
    }
    function remove(i) {
        if (players[i]) players[i].stop();
        slots[i] = null;
        if (i === 0) {
            TV.player.stop();
            for (var k = 1; k < 4; k++) if (slots[k]) { if (players[k]) players[k].stop(); slots[0] = slots[k]; slots[k] = null; break; }
        }
        if (setLayout()) { focus = Math.min(focus, rects().length - 1); draw(); restartAll(); }
        else { draw(); if (i === 0) start(0); }
    }
    function swap(i) {
        var main = slots[0];
        // Both stop before either starts: a provider that allows two connections never sees three
        if (players[i]) players[i].stop();
        TV.player.stop();
        retry = false;
        slots[0] = slots[i]; slots[i] = main; focus = 0;
        draw(); start(0); start(i);
    }
    function restartAll() {
        stopExtras();
        TV.player.stop();
        retry = false;
        slots.forEach(function (c, i) { if (c && i < rects().length) start(i); });
    }
    function setLayout() {
        var n = slots.filter(Boolean).length, before = layout;
        layout = (n > 2 || slots[2] || slots[3]) && players4() > 2 ? 4 : 2;
        return before !== layout;
    }

    function openMv(chans) {
        if (!root) root = TV.$("mvui");
        TV.osd.close();
        chans = (chans || []).filter(Boolean);
        var c = capacity();
        if (c.players < 2) {
            if (chans.length) TV.live.play(chans[chans.length - 1]);
            if (TV.toast) TV.toast(c.why === "window" ? T("Multiview needs a larger window.") : T("This screen cannot play one more channel at once."));
            return;
        }
        slots = [null, null, null, null];
        chans.slice(0, c.players).forEach(function (c, i) { slots[i] = c; });
        focus = slots[1] ? 0 : 1;
        setLayout();
        open = true;
        if (TV.views && TV.views.live && TV.views.live.stopTimer) TV.views.live.stopTimer();
        root.classList.add("is-on");
        document.body.classList.add("is-fullscreen");
        TV.pushNav(screen);
        draw();
        restartAll();
    }
    function closeMv(toFull) {
        if (picker) picker.cancel();
        open = false; retry = false; drawn = "";
        stopExtras();
        if (global.APLAndroid && global.APLAndroid.mvStopAll) { try { global.APLAndroid.mvStopAll(); } catch (e) {} }
        root.classList.remove("is-on");
        root.innerHTML = ""; tiles = [];
        document.body.classList.remove("is-fullscreen");
        TV.popNav(screen);
        var main = slots[0];
        if (toFull && main) { TV.player.stop(); TV.live.play(main); }
        else { TV.player.stop(); if (TV.shell) TV.shell.refreshView(); }
    }

    /* ---------- channel picker ---------- */
    function pick(i) {
        var seen = {}, items = [];
        D.favChannels().concat(D.recentChannels()).forEach(function (c) { if (!seen[c.id]) { seen[c.id] = 1; items.push(c); } });
        var cat = TV.pref("liveCat");
        if (cat && cat !== "fav" && cat !== "recent") D.channelsIn(cat).forEach(function (c) { if (!seen[c.id]) { seen[c.id] = 1; items.push(c); } });
        if (items.length < 10) D.channelsIn("all").slice(0, 300).forEach(function (c) { if (!seen[c.id]) { seen[c.id] = 1; items.push(c); } });
        var box = el("div", "osd__list");
        box.style.cssText = "opacity:1;transform:none;z-index:5;pointer-events:auto;background:rgba(20,22,30,0.97);left:" + (i % 2 ? Math.max(0, root.clientWidth - 760) : 40) + "px";
        box.appendChild(el("div", "osd__listhead", "<span>" + esc(T("Add a channel")) + "</span><small>" + items.length + "</small>"));
        var clip = el("div", "osd__listclip");
        box.appendChild(clip);
        root.appendChild(box);
        var vl = new TV.VList({ clip: clip, rowH: 100, viewH: 880, render: function (c) {
            var r = el("div", "crow"), logo = el("div", "crow__logo"); TV.logoBox(logo, c);
            r.appendChild(el("div", "crow__num", String(c.num))); r.appendChild(logo);
            var n = TV.epg.now(c);
            r.appendChild(el("div", "crow__txt", "<div class='crow__name'>" + esc(c.name) + "</div><div class='crow__prog'>" + (n && n.cur ? esc(n.cur[2]) : "&nbsp;") + "</div>"));
            return r;
        } });
        if (isMobile()) vl.viewH = clip.clientHeight || 880;
        vl.set(items, 0); vl.setActive(true);
        picker = {
            cancel: function () { done(null); },
            take: function (row) { if (typeof row._idx === "number") { vl.focus(row._idx); done(vl.current()); } },
            key: function (code) {
                if (code === K.UP) vl.move(-1); else if (code === K.DOWN) vl.move(1);
                else if (TV.isBack(code) || code === K.LEFT || code === K.RIGHT) done(null);
            },
            ok: function () { done(vl.current()); }
        };
        function done(c) {
            TV.popNav(picker); picker = null;
            if (box.parentNode) box.parentNode.removeChild(box);
            if (!c || !open) return;
            slots[i] = c;
            if (setLayout()) { draw(); restartAll(); } else { draw(); start(i); }
        }
        TV.pushNav(picker);
    }

    function focusTile(i) { focus = i; tiles.forEach(function (t, k) { t.classList.toggle("is-focused", k === i); }); }

    var screen = {
        key: function (code) {
            var n = rects().length, cols = 2;
            if (code === K.LEFT && focus % cols === 1) focus--;
            else if (code === K.RIGHT && focus % cols === 0 && focus + 1 < n) focus++;
            else if (code === K.UP && focus >= cols) focus -= cols;
            else if (code === K.DOWN && focus + cols < n) focus += cols;
            else if (code === K.DOWN && layout === 2 && capacity().players > 2) { layout = 4; draw(); restartAll(); focus = 2; }
            else if (TV.isBack(code)) { closeMv(true); return; }
            else { TV.sound.edge(); return; }
            TV.sound.tick();
            // a focus step only moves the focus ring (1.5.0.4 made every tile again)
            if (tiles.length === rects().length) focusTile(focus);
            else draw();
        },
        ok: function () {
            var ch = slots[focus];
            if (!ch) { pick(focus); return; }
            if (focus === 0) return;
            swap(focus);               // this tile's sound: it becomes the main one
        },
        canHold: function () { return !!slots[focus]; },
        longOk: function () {
            var ch = slots[focus], i = focus;
            TV.menu(ch.num + "  " + ch.name, [
                { label: T("Full Screen"), icon: "tv", run: function () { var m = slots[0]; slots[0] = ch; slots[i] = m; closeMv(true); } },
                { label: T("Change Channel"), icon: "list", run: function () { pick(i); } },
                { label: T("Remove"), icon: "trash", danger: true, run: function () { remove(i); } }
            ]);
        }
    };

    function addChannel(ch, currentCh) {
        if (!ch) return false;
        if (open) {
            for (var i = 0; i < 4; i++) if (slots[i] && slots[i].id === ch.id) return true;
            var most = capacity().players;
            for (var j = 1; j < most; j++) {
                if (!slots[j]) {
                    slots[j] = ch;
                    if (setLayout()) restartAll(); else start(j);
                    draw();
                    return true;
                }
            }
            return false;
        }
        if (!can()) return false;
        var list = currentCh && currentCh.id !== ch.id ? [currentCh, ch] : [ch];
        openMv(list);
        return true;
    }
    TV.multiview = {
        open: openMv,
        addChannel: addChannel,
        isOpen: function () { return open; },
        close: function () { if (open) closeMv(false); },
        can: can,
        capacity: capacity,
        relayout: relayout,
        /* The choice in a channel's menu; nothing where two channels cannot play */
        menuItem: function (run) { return can() ? [{ label: T("Watch in Multiview"), icon: "grid", run: run }] : []; },
        /* A tap or a click (js/touch.js) */
        touch: function (target) {
            function up(sel) { for (var n = target; n && n !== root; n = n.parentNode) if (n.classList && n.classList.contains(sel)) return n; return null; }
            if (picker) { var row = up("crow"); if (row) picker.take(row); else if (!up("osd__list")) picker.cancel(); return; }
            if (up("mvui__close")) { closeMv(true); return; }
            var i = tiles.indexOf(up("mvt"));
            if (i < 0) return;
            focusTile(i);
            if (up("mvt__stop")) remove(i); else screen.ok();
        },
        /* Held: that tile's options. False on an empty one. */
        hold: function (tile) {
            var i = picker ? -1 : tiles.indexOf(tile);
            if (i < 0 || !slots[i]) return false;
            focusTile(i);
            return true;
        },
        _onTileError: function (slot, msg, url) {
            var p = players[slot];
            if (url && (!p || p.url !== url)) return;           // from the channel that was there before
            if (p && p.onErr) p.onErr(String(msg || "decoder"));
            else if (!url && slots[slot]) { slots[slot]._mvErr = "decoder"; if (open) draw(); }
        },
        _onTileReady: function (slot, url) {
            var p = players[slot];
            if (!p || p.url !== url) return;
            clearTimeout(p.timer); p.timer = 0;
            if (slots[slot] && slots[slot]._mvErr === "wait" && p.onWait) p.onWait(false);
        },
        _onSuspend: function () {
            for (var i = 1; i < 4; i++) {
                if (players[i] && players[i].kind === "android-exo") {
                    players[i].stop();
                }
            }
            if (open) closeMv(false);
        }
    };
    TV.onLayout = TV.onLayout || [];
    TV.onLayout.push(relayout);
    var settle = 0;
    if (TV.WINDOWS && global.addEventListener) global.addEventListener("resize", function () { clearTimeout(settle); settle = setTimeout(relayout, 250); });
})(window);
