/* Opt-in TV Home. Row shells stay in document order so the existing hero,
   accessibility order and return-from-detail logic keep their coordinates. */
(function (TV) {
    "use strict";

    // Strip owns horizontal navigation, including queued taps and the OK target.
    // A cold shelf owns only its items, cursor and fixed-height clip.
    function Shelf(opts, engine) {
        this.engine = engine;
        TV.Strip.call(this, opts);
    }
    Shelf.prototype = Object.create(TV.Strip.prototype);
    Shelf.prototype.constructor = Shelf;
    Shelf.prototype.build = function () {};
    Shelf.prototype.lazy = function () {
        if (this.cards.length) this.engine.schedule(this);
    };
    Shelf.prototype.setItems = function (items, reuse) {
        if (this.cards.length) return TV.Strip.prototype.setItems.call(this, items, reuse);
        // vodView.back restores the cursor by title ID after the catalog merge.
        this.items = items;
        this.index = Math.min(this.index, items.length - 1);
        this.scroll = 0;
    };
    Shelf.prototype.mount = function () {
        if (this.cards.length) return;
        if (this.spare) {
            this.cards = this.spare;
            this.spare = null;
            var track = this.strip;
            this.cards.forEach(function (c) { track.appendChild(c); });
            if (this._seeAll) this._seeAll._countEl = track.querySelector(".card__seeall");
        } else this.grow(this.items.length);
        this.root.classList.add("is-near");
        // A catalog refresh may have moved the selection back to index zero.
        this.scroll = this.index ? this.desiredScroll(this.index) : 0;
        this.strip.style.transform = "translate3d(" + (-this.scroll) + "px,0,0)";
    };
    Shelf.prototype.retire = function () {
        this.setActive(false);
        this.stopGlide();
        TV.card.releaseAll(this.cards);
        if (this._seeAll) this._seeAll._countEl = null;
        this.spare = this.cards;
        this.strip.textContent = "";
        this.cards = [];
        this.root.classList.remove("is-near");
    };

    TV.homeMode = function () {
        var mode = TV.pref("homeMode");
        if (mode === "classic" || mode === "optimized" || mode === "experimental") return mode;
        return TV.pref("experimentalHome") === true ? "experimental" : "classic";
    };
    TV.homeEngine = function (page, fixed) {
        var rows = [], mounted = [], order = [], position = -1, direction = 1;
        var frame = 0, resume, running = false, movingUntil = 0, active = null, spares = [];
        var engine = { create: function (opts) {
            var s = new Shelf(opts, engine);
            if (fixed) s.grow(s.items.length);
            return s;
        }, schedule: schedule };
        page.classList.add(fixed ? "home--optimized" : "home--experimental");

        function schedule(s) {
            if (fixed && s && s.active && s.index !== s.lastIndex) {
                if (s.lastIndex !== undefined) movingUntil = performance.now() + 800;
                s.lastIndex = s.index;
            }
            if (running && !frame) frame = requestAnimationFrame(work);
        }
        function mount(s) {
            if (!s || s.cards.length) return;
            var old = spares.indexOf(s);
            if (old >= 0) spares.splice(old, 1);
            s.mount();
            mounted.push(s);
        }
        // Optimized keeps the classic DOM and easing. Change the artwork
        // window only after settling, with extra space in the travel direction.
        var warm = [];
        function updateWindow() {
            warm.forEach(function (s) {
                if (order.indexOf(s) < 0) {
                    s.root.classList.remove("is-near");
                    TV.card.releaseAll(s.cards);
                }
            });
            order.forEach(function (s) {
                var d = rows.indexOf(s) - position;
                s.root.classList.toggle("is-near", d >= -1 && d <= 2);
            });
            warm = order.slice();
            windowDirty = false;
        }
        function trim() {
            mounted = mounted.filter(function (s) {
                if (order.indexOf(s) >= 0) return true;
                s.retire();
                spares.push(s);
                while (spares.length > (TV.SMALL ? 1 : 2)) spares.shift().spare = null;
                return false;
            });
        }
        // The decoder and cancellation tokens belong to TV.card. Only feed it
        // visible posters and a short lookahead, in travel order.
        function work() {
            frame = 0;
            if (!running || document.hidden) return;
            var moving = performance.now() < movingUntil || TV.waveCruising;
            if (!fixed) trim();
            else if (windowDirty && (!moving || warm.length > (TV.SMALL ? 6 : 11))) updateWindow();
            var budget = moving ? 1 : 4;
            for (var i = 0; i < order.length; i++) {
                var s = order[i];
                if (!s.cards.length) { mount(s); schedule(); return; }
                if (fixed && moving && warm.indexOf(s) < 0) warm.push(s);
                if (!moving && !s._step && s.cards.length > 1 && (!fixed || s.root.classList.contains("is-near"))) s.step();
                var start = Math.max(0, s.index - 2), end = Math.min(s.cards.length, s.index + (s.kind === "wide" ? 6 : 10));
                start = Math.max(0, Math.min(start, end - (s.kind === "wide" ? 7 : 11)));
                for (var j = start; j < end; j++) {
                    var c = s.cards[j];
                    if (c._art && !c._loaded) {
                        c._loaded = true;
                        c._art();
                        if (!--budget) { schedule(); return; }
                    }
                }
                if (moving && (i >= 1 || i === order.length - 1)) {
                    // Don't spin a frame loop while the compositor is moving.
                    clearTimeout(resume);
                    resume = setTimeout(schedule, Math.max(90, movingUntil - performance.now() + 20));
                    return;
                }
                if (!moving) {
                    s.cards.forEach(function (card, k) {
                        if (card._loaded && (k < start - 2 || k >= end + 2)) TV.card.release(card);
                    });
                }
            }
        }
        var windowDirty = false;
        engine.reset = function (list) {
            engine.pause();
            rows = list;
            warm = warm.filter(function (s) { return rows.indexOf(s) >= 0; });
            order = [];
            mounted = mounted.filter(function (s) { return rows.indexOf(s) >= 0; });
            position = -1;
            direction = 1;
            engine.measure();
        };
        engine.measure = function () {
            // Batch the reads once after layout or a catalog change. The clip
            // height is fixed even for an empty strip.
            if (!rows.length) return;
            if (!page.offsetParent) {
                rows.forEach(function (s) { s.homeTop = undefined; });
                return;
            }
            var padding = parseFloat(getComputedStyle(rows[0].root).paddingTop) || 0;
            rows.forEach(function (s) { s.homeTop = s.root.offsetTop + padding; });
        };
        engine.move = function (index) {
            if (!rows.length) return;
            if (rows[0].homeTop === undefined) engine.measure();
            running = true;
            var z = Math.max(0, index);
            if (z !== position) {
                if (position >= 0) {
                    direction = z > position ? 1 : -1;
                    movingUntil = performance.now() + (fixed ? 800 : 360);
                }
                position = z;
                windowDirty = true;
                var offsets = [0, direction, -direction, 2 * direction, -2 * direction, 3 * direction];
                if (fixed) offsets.push(-3 * direction, 4 * direction, 5 * direction);
                order = offsets.slice(0, TV.SMALL ? 5 : offsets.length)
                    .map(function (d) { return rows[z + d]; }).filter(Boolean);
                // Normally release artwork on the next frame, outside keydown.
                // Cap the backlog even if multiple presses arrive in one frame.
                if (mounted.length > 7) trim();
            }
            if (!fixed) {
                mount(rows[z]);
                mount(rows[z + 1]);
            }
            schedule();
        };
        engine.focus = function (s) {
            if (active && active !== s) active.setActive(false);
            active = s;
            if (s) s.setActive(true);
        };
        // Single taps keep the original synopsis crossfade timing.
        engine.delay = function () { return fixed ? 0 : Math.max(0, movingUntil - performance.now()); };
        engine.pause = function () {
            running = false;
            cancelAnimationFrame(frame);
            frame = 0;
            clearTimeout(resume);
            movingUntil = 0;
            engine.focus(null);
            spares.forEach(function (s) { s.spare = null; });
            spares = [];
        };
        return engine;
    };
})(window.TV);
