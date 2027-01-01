/* ============================================================
   search.js: search across channels, movies and series, tvOS style.
   OK on the field opens the TV's own keyboard (Samsung's, LG's, Gboard),
   results as you type: channels first, then movies, then series. Accents
   and case do not matter ("cine" finds "Ciné+"). With a Stremio account,
   the Movies and Series rows also get the titles TMDB finds in your
   language that your addons play (checked as they come).
   ============================================================ */
(function (global) {
    "use strict";

    var TV = global.TV, el = TV.el, esc = TV.esc, T = TV.t, D = TV.data;
    var root, field, winInp = null, winClr = null, results, resIn, strips = [], zone = "field", query = "", visible = false, first = "";
    var sugChips = [], sugIdx = 0;

    function getRecent() {
        var arr = TV.load ? TV.load("recentSearches", []) : [];
        return Array.isArray(arr) ? arr : [];
    }
    function saveRecent(q) {
        q = String(q || "").trim().slice(0, 60);
        if (q.length < 2 || !TV.save) return;
        var low = q.toLowerCase();
        var next = [q].concat(getRecent().filter(function (x) { return String(x || "").toLowerCase() !== low; })).slice(0, 12);
        TV.save("recentSearches", next);
    }
    function clearRecent() {
        if (TV.save) TV.save("recentSearches", []);
        renderEmptySuggestions();
    }
    function trendingOn() { return TV.load ? TV.load("searchTrending", true) !== false : true; }
    function toggleTrending() {
        if (TV.save) TV.save("searchTrending", !trendingOn());
        renderEmptySuggestions();
    }
    function trendingNames() {
        if (!trendingOn() || !D || !D.itemsIn) return [];
        var out = [], seen = {};
        ["movies", "series"].forEach(function (k) {
            var list = D.itemsIn(k, "trend") || [];
            for (var i = 0; i < list.length && out.length < 10; i++) {
                var nm = list[i] && (list[i].title || list[i].name);
                if (nm && !seen[nm.toLowerCase()]) { seen[nm.toLowerCase()] = 1; out.push(nm); }
            }
        });
        return out;
    }
    function renderEmptySuggestions() {
        sugChips = []; sugIdx = 0;
        resIn.innerHTML = "";
        var recent = getRecent(), trends = trendingNames();
        var wrap = el("div", "search__sug");
        if (recent.length) {
            wrap.appendChild(el("div", "search__sughead", "Recent Searches"));
            var rRow = el("div", "search__chips");
            recent.forEach(function (q) {
                var c = el("div", "chip search__chip", esc(q));
                c.addEventListener("click", function (ev) { ev.stopPropagation(); ask(q); });
                rRow.appendChild(c);
                sugChips.push({ el: c, run: function () { ask(q); } });
            });
            var clr = el("div", "chip search__chip chip--clear", "Clear Recent");
            clr.addEventListener("click", function (ev) { ev.stopPropagation(); clearRecent(); });
            rRow.appendChild(clr);
            sugChips.push({ el: clr, run: clearRecent });
            wrap.appendChild(rRow);
        }
        var tHead = el("div", "search__sughead", "Trending Suggestions");
        wrap.appendChild(tHead);
        var tRow = el("div", "search__chips");
        if (trendingOn() && trends.length) {
            trends.forEach(function (nm) {
                var tc = el("div", "chip search__chip", esc(nm));
                tc.addEventListener("click", function (ev) { ev.stopPropagation(); ask(nm); });
                tRow.appendChild(tc);
                sugChips.push({ el: tc, run: function () { ask(nm); } });
            });
        }
        var tog = el("div", "chip search__chip chip--clear", trendingOn() ? "Hide Trending" : "Show Trending");
        tog.addEventListener("click", function (ev) { ev.stopPropagation(); toggleTrending(); });
        tRow.appendChild(tog);
        sugChips.push({ el: tog, run: toggleTrending });
        wrap.appendChild(tRow);
        if (!recent.length && (!trendingOn() || !trends.length)) {
            wrap.appendChild(el("div", "empty__text", esc(T("Type at least two letters."))));
        }
        resIn.appendChild(wrap);
        paint();
    }

    function build() {
        root = TV.$("v-search");
        root.innerHTML = "";
        field = el("div", "search__field");
        winInp = null;
        winClr = null;
        if (TV.WINDOWS) {
            field.classList.add("search__field--native");
            field.innerHTML = TV.icon("search", 34);
            winInp = document.createElement("input");
            winInp.type = "text";
            winInp.className = "search__input";
            winInp.placeholder = T("Channels, movies, series");
            winInp.setAttribute("aria-label", T("Search"));
            winInp.setAttribute("autocomplete", "off");
            winInp.setAttribute("autocapitalize", "off");
            winInp.setAttribute("autocorrect", "off");
            winInp.spellcheck = false;
            winClr = el("button", "search__clr", "×");
            winClr.type = "button";
            winClr.setAttribute("aria-label", "Clear");
            winClr.addEventListener("click", function (ev) {
                ev.stopPropagation();
                query = "";
                winInp.value = "";
                syncWinClear();
                run();
                zone = "field";
                paint();
                focusWinInput();
            });
            field.appendChild(winInp);
            field.appendChild(winClr);
            field.addEventListener("click", function (ev) {
                if (ev.target === winClr) return;
                zone = "field";
                if (TV.shell && TV.shell.focusOn && TV.shell.focusOn() !== "view") TV.shell.toView();
                paint();
                focusWinInput();
            });
            winInp.addEventListener("input", function () {
                query = String(winInp.value || "").slice(0, 60);
                if (winInp.value !== query) winInp.value = query;
                syncWinClear();
                zone = "field";
                paint();
                runSoon();
            });
            winInp.addEventListener("focus", function () {
                zone = "field";
                if (TV.shell && TV.shell.focusOn && TV.shell.focusOn() !== "view") TV.shell.toView();
                paint();
            });
            winInp.addEventListener("keydown", function (ev) {
                var c = ev.keyCode;
                if (c === 13) {
                    ev.preventDefault();
                    ev.stopPropagation();
                    query = String(winInp.value || "").slice(0, 60);
                    saveRecent(query);
                    runSoon.cancel();
                    if (ranFor !== query) run();
                    if (strips.length) { zone = 0; winInp.blur(); paint(); }
                    return;
                }
                if (c === 40) { // Down arrow -> browse results or suggestions
                    ev.preventDefault();
                    ev.stopPropagation();
                    if (strips.length) { zone = 0; winInp.blur(); TV.sound.tick(); paint(); }
                    else if (sugChips.length) { zone = "sug"; sugIdx = 0; winInp.blur(); TV.sound.tick(); paint(); }
                    return;
                }
                if (c === 38) { // Up arrow -> top tabs
                    ev.preventDefault();
                    ev.stopPropagation();
                    winInp.blur();
                    if (TV.shell && TV.shell.toTabs) TV.shell.toTabs();
                    return;
                }
                if (c === 27) { // Esc -> clear search if non-empty, else return to tabs
                    ev.preventDefault();
                    ev.stopPropagation();
                    if (winInp.value) {
                        query = "";
                        winInp.value = "";
                        syncWinClear();
                        run();
                        paint();
                    } else {
                        winInp.blur();
                        if (TV.shell && TV.shell.toTabs) TV.shell.toTabs();
                    }
                }
            });
        }
        results = el("div", "search__results");
        resIn = el("div", "search__in");
        results.appendChild(resIn);
        root.appendChild(field); root.appendChild(results);
        drawField();
    }
    function syncWinClear() {
        if (winClr) winClr.classList.toggle("is-on", !!query);
    }
    function focusWinInput() {
        if (!winInp || !visible) return;
        setTimeout(function () {
            if (!winInp || !visible || zone !== "field" || TV.shell.focusOn() !== "view" ||
                    TV.topNav() !== TV.shell.screen || TV.shell.current() !== "search") return;
            try { winInp.focus(); } catch (e) {}
        }, 20);
    }
    /* The TV's own keyboard (Gboard, Samsung's, LG's): what you type there searches as you type */
    function tvKeyboard() {
        var before = query;
        TV.editText({ value: query, anchor: field, placeholder: T("Channels, movies, series"),
            onInput: function (v) { query = String(v || "").slice(0, 60); drawField(); runSoon(); },
            // done: straight into the results
            /* Done: straight into the results. Already searched while typing: not again (#48: on a 2021 Samsung, the
               keyboard's area stayed black a moment after OK while the same results were made a second time); else
               once the keyboard has gone */
            onDone: function (v) {
                query = String(v || "").slice(0, 60); drawField();
                saveRecent(query);
                var into = function () { if (strips.length) zone = 0; paint(); };
                runSoon.cancel();
                if (ranFor === query) { into(); return; }
                setTimeout(function () { run(); into(); }, 60);
            },
            onCancel: function () { query = before; drawField(); run(); paint(); } });
    }
    function drawField() {
        if (winInp) {
            if (winInp.value !== query) winInp.value = query;
            syncWinClear();
            return;
        }
        field.innerHTML = TV.icon("search", 36) + "<span>" + (query ? "<bdi>" + esc(query) + "</bdi>" : "<span class='search__ph'>" + esc(T("Channels, movies, series")) + "</span>") + "<i class='caret'></i></span>";
    }
    /* A real keyboard (PC, Bluetooth) types into the field too */
    function type(k) {
        if (k === "del") query = query.slice(0, -1);
        else if (k === "clear") query = "";
        else if (k === "space") { if (query && query.slice(-1) !== " ") query += " "; }
        else query += k;
        if (winInp) { zone = "field"; paint(); focusWinInput(); }
        drawField();
        runSoon();
    }
    function language(it) {
        var lang = it.wLang || it.tLang || it.original_language || (it._ref && it._ref.l);
        if (!lang && TV.meta.known) {
            var m = TV.meta.known(it);
            if (m && !(m.imdbId && it.imdb && m.imdbId !== it.imdb) &&
                    !(m.tmdbId && it.tmdb && String(m.tmdbId) !== String(it.tmdb))) lang = m.olang;
        }
        return lang || "";
    }
    function labelCard(card, it, lang) {
        if (!card || !card._artSub || !lang) return;
        var name = TV.homeConfig && TV.homeConfig.langName ? TV.homeConfig.langName(lang) : lang;
        card._artSub.textContent = (it.year ? it.year + " · " : "") + name;
    }
    function searchPoster(it) {
        var card = TV.card.poster(it);
        labelCard(card, it, language(it));
        return card;
    }
    var runSoon = TV.debounce(run, 280), asked = 0, ranFor = null;
    function run() {
        ranFor = query;
        if (lastRemote) clearTimeout(lastRemote.timeout);
        lastRemote = null;
        /* The rows of the last search are kept: a title still found keeps its card (and its picture), so typing one more
           letter no longer makes every card again (1.5.0.4 replaced them all at each letter) */
        var was = {};
        strips.forEach(function (x) { was[x.what] = x; });
        strips = [];
        var my = ++asked;
        if (query.trim().length < 2) {
            if (!query) renderEmptySuggestions();
            else { sugChips = []; resIn.innerHTML = ""; }
            return;
        }
        sugChips = [];
        var r = D.search(query, 40);
        function add(title, items, kind, what) {
            if (!items.length) return null;
            var s = was[what];
            if (s && s.setItems) { delete was[what]; s.setItems(items.slice()); s.index = Math.min(s.index, items.length - 1); }
            else s = new TV.Strip({ title: title, items: items.slice(), kind: kind, height: kind === "channel" ? 290 : 440,
                make: function (it) { return kind === "channel" ? TV.card.channel(it) : searchPoster(it); } });
            s.kindOf = kind; s.what = what;
            strips.push(s);
            return s;
        }
        // Asked by voice for movies (or series, or channels): that row comes first
        var rows = [[T("Channels"), r.live, "channel", "live"], [T("Movies"), r.movies, "poster", "movies"], [T("Series"), r.series, "poster", "series"]];
        if (first) rows = rows.filter(function (x) { return x[3] === first; }).concat(rows.filter(function (x) { return x[3] !== first; }));
        rows.forEach(function (x) { add(x[0], x[1], x[2], x[3]); });
        var at = resIn.firstChild;
        strips.forEach(function (x) { if (x.root === at) at = at.nextSibling; else resIn.insertBefore(x.root, at); });
        while (at) { var nx = at.nextSibling; resIn.removeChild(at); at = nx; }
        // nothing here yet but the addons are still asked: "No results" only once they have answered
        if (!strips.length) noResults(remoteOn() ? T("Searching…") : "");
        TV.epg.ensure(r.live.slice(0, 12));
        remote(my);
    }
    // Combine playable results in the existing Movies and Series strips. Kids
    // profiles use only TMDB's filtered search, never the public catalog.
    var lastRemote = null;
    function allowCinemeta() {
        return TV.stremio.search && TV.stremio.wantHasImdb && !(TV.profiles && TV.profiles.isKids());
    }
    function remoteOn() { return !!(TV.stremio && TV.stremio.account() && (TV.meta.enabled() || allowCinemeta())); }
    function current(lr) { return lr === lastRemote && lr.my === asked && lr.q === query; }
    function noResults(wait) {
        resIn.innerHTML = "<div class='empty' style='top:110px'><div class='empty__text'>" + esc(wait || T("No results for “{q}”", { q: query })) + "</div></div>";
    }
    // A catalog can finish before its availability checks and the asynchronous
    // playlist lookup. Only the last completion can declare an empty search.
    function settled(lr) {
        if (--lr.pending || !current(lr)) return;
        clearTimeout(lr.timeout);
        if (!strips.length) noResults("");
    }
    function remote(my) {
        if (!remoteOn()) return;
        var cine = allowCinemeta(), tmdb = TV.meta.enabled();
        var lr = lastRemote = { my: my, q: query, list: [], pending: (cine ? 2 : 0) + (tmdb ? 1 : 0) };
        // Background checks can be paused or rate limited. Allow a retry
        // without discarding late replies or reporting a definitive miss.
        lr.timeout = setTimeout(function () {
            if (!current(lr) || strips.length) return;
            ranFor = null;
            noResults(T("Not available right now. Try again"));
        }, 45000);
        // Wait for typing to pause before starting the extra catalog requests.
        if (cine) setTimeout(function () {
            if (!current(lr)) return;
            searchCinemeta(lr, "movies");
            searchCinemeta(lr, "series");
        }, 350);
        if (!tmdb) return;
        TV.meta.searchTitles(query).then(function (list) {
            if (!current(lr)) return;
            if (!list.length) { settled(lr); return; }
            lr.list = list;
            // Cached answers are synchronous and included in the initial merge.
            // Batch later confirmations without delaying the first visible row.
            var initial = true, queued = false;
            function checked(yes) {
                if (!current(lr)) return;
                if (yes && !initial && !queued) {
                    queued = true;
                    lr.pending++;
                    setTimeout(function () {
                        queued = false;
                        if (current(lr)) mergeRemote();
                        settled(lr);
                    }, strips.length ? 250 : 0);
                }
                settled(lr);
            }
            lr.pending += list.length;
            list.forEach(function (x) {
                var tp = x.kind === "series" ? "series" : "movie";
                if (TV.stremio.rememberTmdb) TV.stremio.rememberTmdb(tp, x.id, x.t || x.o || x.title || x.name || "", x.y || x.year || 0, x.o || "", x.l || "");
                TV.stremio.wantHas(tp, x.id, checked, true);
            });
            initial = false;
            mergeRemote();
            settled(lr);
        }, function () { settled(lr); });
    }
    function titleKey(text) {
        return String(text || "").toLowerCase().replace(/[\s.\-_:’'–—]+/g, "");
    }
    function imdbOf(x) {
        var id = x.imdb || x.imdbId || x.seriesId || x.sid;
        if (/^tt\d+$/.test(id)) return id;
        return x.tmdb && TV.stremio.cachedImdb ? TV.stremio.cachedImdb(x.kind, x.tmdb) : "";
    }
    function sameResult(a, b) {
        if (a.id === b.id) return true;
        var ai = imdbOf(a), bi = imdbOf(b);
        if (ai && bi) return ai === bi;
        if (a.tmdb && b.tmdb) return String(a.tmdb) === String(b.tmdb);
        if (!a.year || String(a.year) !== String(b.year)) return false;
        var key = titleKey(a.title || a.name);
        if (!key || key !== titleKey(b.title || b.name)) return false;
        var la = language(a), lb = language(b);
        return !la || !lb || la === lb;
    }
    function searchCinemeta(lr, kind) {
        var key = titleKey(lr.q);
        function done() { settled(lr); }
        if (!key || !allowCinemeta()) { done(); return; }
        TV.stremio.search(lr.q, null, true, kind === "movies" ? "movie" : "series").then(function (rows) {
            if (!current(lr) || !allowCinemeta()) { done(); return; }
            // Only exact matches warrant extra stream checks.
            rows[kind].filter(function (it) {
                var title = titleKey(it.name);
                return (title === key || (it.year && title + it.year === key)) && !D.isHidden(it);
            }).slice(0, 4).forEach(function (it) {
                lr.pending++;
                TV.meta.searchImdb(it.kind, it.imdb).then(function (ref) {
                    if (!current(lr) || !allowCinemeta() || (ref && ref.adult)) { done(); return; }
                    if (ref) {
                        it.tmdb = String(ref.id);
                        it.wLang = ref.lang || it.wLang;
                    }
                    TV.stremio.rememberTitle(it.imdb, it.name, it.year, "", it.wLang);
                    function found(yes) {
                        if (yes && current(lr) && allowCinemeta() && !D.isHidden(it)) appendResults(kind, [D.addVirtual(it)]);
                        done();
                    }
                    if (ref && TV.stremio.knownHas(it.kind, it.tmdb)) found(true);
                    else TV.stremio.wantHasImdb(it.kind, it.imdb, found);
                }, done);
            });
            done();
        }, done);
    }
    function mergeRemote() {
        var lr = lastRemote;
        if (!lr || !current(lr)) return;
        ["movies", "series"].forEach(function (kind) {
            var list = lr.list.filter(function (x) { return x.kind === kind; });
            if (!list.length) return;
            lr.pending++;
            D.findTitles(kind, list).then(function (found) {
                if (current(lr)) appendResults(kind, found);
                settled(lr);
            }, function () { settled(lr); });
        });
    }
    function appendResults(kind, found) {
        var s = strips.filter(function (x) { return x.what === kind; })[0];
        var items = s ? s.items : [], fresh = [];
        found.forEach(function (it) {
            if (D.isHidden(it)) return;
            for (var i = 0; i < items.length; i++) {
                if (!sameResult(items[i], it)) continue;
                labelCard(s.cards[i], items[i], language(items[i]) || language(it));
                return;
            }
            if (!fresh.some(function (x) { return sameResult(x, it); })) fresh.push(it);
        });
        if (!fresh.length) return;
        if (s) {
            // lazy() paints existing cards only. Mount the new visible
            // results without resetting the selection or a moving strip.
            s.items.push.apply(s.items, fresh);
            s.grow(s.index + 9);
            s.lazy();
            return;
        }
        // the row is new: in its place (channels, movies, series)
        var cur = typeof zone === "number" ? strips[zone] : null;
        if (!strips.length) {
            clearTimeout(lastRemote.timeout);
            ranFor = query;
            resIn.innerHTML = "";
        }
        var ns = new TV.Strip({ title: kind === "series" ? T("Series") : T("Movies"), items: fresh, kind: "poster", height: 440, make: searchPoster });
        ns.kindOf = "poster"; ns.what = kind;
        var order = { live: 0, movies: 1, series: 2 };
        strips.push(ns);
        strips.sort(function (x, y) { return order[x.what] - order[y.what]; });
        var at = strips.indexOf(ns);
        if (at + 1 < strips.length) resIn.insertBefore(ns.root, strips[at + 1].root); else resIn.appendChild(ns.root);
        if (cur) zone = strips.indexOf(cur);
        paint();
    }
    // your addons were found to play more titles: they join the rows of the search on the screen
    D.onChange(function (w) { if (w === "virtual" && visible && lastRemote) mergeRemote(); });
    /* The results fill the whole screen under the field: the list inside moves, never the frame, so nothing
       is cut at the bottom. In the results the keyboard steps aside, the field goes up, the tab bar hides. */
    function paint() {
        var active = TV.shell.focusOn() === "view";
        if (typeof zone === "number" && !strips[zone]) zone = "field";
        var si = typeof zone === "number" ? zone : -1;
        strips.forEach(function (s, i) { s.setActive(active && i === si); s.root.classList.toggle("is-above", si >= 0 && i < si); });
        sugChips.forEach(function (c, i) { c.el.classList.toggle("is-focused", active && zone === "sug" && i === sugIdx); });
        field.classList.toggle("is-focused", zone === "field" && active);
        root.classList.toggle("is-results", si >= 0);
        document.body.classList.toggle("in-results", si >= 0 && visible);
        var y = 0;
        if (si >= 0) y = 170 - 290 - (strips[si].root.offsetTop - strips[0].root.offsetTop);
        resIn.style.transform = "translateY(" + y + "px)";
    }

    var view = {
        show: function () { if (!root) build(); visible = true; TV.bg("", "dark"); if (!query) renderEmptySuggestions(); else paint(); if (D.prefold) D.prefold(); },
        hide: function () { visible = false; if (winInp) { try { winInp.blur(); } catch (e) {} } TV.$("bg").classList.remove("is-dark"); document.body.classList.remove("in-results"); },
        enter: function () { zone = "field"; paint(); focusWinInput(); },
        desktopSelect: function (row, card) {
            var i = strips.indexOf(row._strip);
            if (i < 0 || row._strip.cards[card._idx] !== card) return;
            winInp.blur(); zone = i; paint();
            strips[i].focus(card._idx);
            view.ok();
        },
        desktopWheel: function (target, horizontal, dir) {
            var row = target.closest(".row"), i = row ? strips.indexOf(row._strip) : -1;
            if (horizontal && i >= 0) {
                winInp.blur(); zone = i; paint();
                strips[i].move(dir);
                return true;
            }
            return false;
        },
        blur: function () { if (winInp) { try { winInp.blur(); } catch (e) {} } paint(); },
        key: function (code) {
            var K = TV.KEY;
            if (code >= 65 && code <= 90) { type(String.fromCharCode(code + 32)); return true; }          // a real keyboard (PC, Bluetooth)
            if (code >= 48 && code <= 57) { type(String.fromCharCode(code)); return true; }
            if (code === 32) { type("space"); return true; }
            if (code === 8) { type("del"); return true; }
            if (zone === "field") {
                if (code === K.UP) return false;
                if (code === K.DOWN) {
                    if (strips.length) { zone = 0; TV.sound.tick(); paint(); }
                    else if (sugChips.length) { zone = "sug"; sugIdx = 0; TV.sound.tick(); paint(); }
                    else TV.sound.edge();
                    return true;
                }
                return code === K.LEFT || code === K.RIGHT;
            }
            if (zone === "sug") {
                if (code === K.LEFT) { if (sugIdx > 0) { sugIdx--; TV.sound.tick(); paint(); } else TV.sound.edge(); return true; }
                if (code === K.RIGHT) { if (sugIdx < sugChips.length - 1) { sugIdx++; TV.sound.tick(); paint(); } else TV.sound.edge(); return true; }
                if (code === K.UP || TV.isBack(code)) { zone = "field"; TV.sound.tick(); paint(); focusWinInput(); return true; }
                return true;
            }
            var s = strips[zone];
            if (code === K.LEFT || code === K.RIGHT) { if (!s.move(code === K.LEFT ? -1 : 1)) TV.sound.edge(); return true; }
            if (code === K.UP) { if (zone === 0) { zone = "field"; focusWinInput(); } else zone--; TV.sound.tick(); paint(); return true; }
            if (code === K.DOWN) { if (zone < strips.length - 1) { zone++; TV.sound.tick(); paint(); } else TV.sound.edge(); return true; }
            if (TV.isBack(code)) { zone = "field"; paint(); focusWinInput(); return true; }
            return false;
        },
        ok: function () {
            if (zone === "field") { if (winInp) { focusWinInput(); return; } tvKeyboard(); return; }
            if (zone === "sug") { if (sugChips[sugIdx]) sugChips[sugIdx].run(); return; }
            var s = strips[zone], it = s.current();
            if (!it) return;
            saveRecent(query);
            if (s.kindOf === "channel") TV.live.play(it, s.items); else TV.detail.open(it);
        },
        backHandled: function (code) {
            if (code === TV.KEY.BACKSPACE && zone === "field" && query) { type("del"); return true; }
            if (zone !== "field") { zone = "field"; paint(); focusWinInput(); return !document.body.classList.contains("is-mobile"); }
            return false;
        },
        canHold: function () { return typeof zone === "number" && strips[zone] && !!strips[zone].current(); },
        longOk: function () {
            var s = strips[zone], it = s && s.current();
            if (!it) return;
            if (s.kindOf === "channel") {
                var fav = D.isFav(it.id);
                TV.menu(it.name, [{ label: fav ? T("Remove from Favorites") : T("Add to Favorites"), icon: fav ? "starLine" : "star", run: function () { D.toggleFav(it.id); } },
                    TV.channelHideItem(it, function () { run(); paint(); })]);
            } else TV.titleMenu(it, function () { run(); paint(); });
        }
    };

    /* A search asked by voice ("search Dragon Ball movies"): the words typed in, the results shown at once
       with the asked kind first, the focus on the first result, ready to choose */
    function ask(q, kind) {
        if (!root) build();
        query = String(q || "").toLowerCase().slice(0, 60);
        saveRecent(query);
        first = kind || "";
        drawField();
        run();
        first = "";
        zone = strips.length ? 0 : "field";
        paint();
    }

    TV.views = TV.views || {};
    TV.views.search = view;
    TV.search = { ask: ask };
})(window);
