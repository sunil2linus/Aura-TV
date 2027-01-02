/* WebView2 desktop input. Keep native text editing and the TV screen stack separate. */
(function () {
    'use strict';
    if (window !== window.top || location.origin !== 'https://auratv.local') return;
    var api = window.APLAndroid, savedVol = 1, idle, lastWheel = 0, lastAxis = '';
    // WebView2 clamps very small zoom factors on high-DPI screens.
    // Fit the complete TV canvas even below that minimum (mini player).
    function fitStage() {
        if (!document.documentElement || !innerWidth || !innerHeight) return;
        var scale = Math.min(innerWidth / 1920, innerHeight / 1080);
        document.documentElement.style.zoom = scale < 0.995 ? String(scale) : '';
    }
    window.addEventListener('resize', fitStage);
    window.addEventListener('DOMContentLoaded', fitStage);
    function ready() { return window.TV && TV.KEY && TV.shell && TV.topNav && window.__aplKey; }
    function player() { return ready() && TV.osd && TV.osd.isOpen() && TV.osd.ownsInput && TV.osd.ownsInput(); }
    function editing(el) { return el && el.matches && (el.matches('input,textarea,select') || el.isContentEditable); }
    function consume(e) { e.preventDefault(); e.stopImmediatePropagation(); }
    function tap(code) {
        window.__aplKey('keydown', code, false);
        window.__aplKey('keyup', code, false);
    }
    function back() {
        if (!ready()) return;
        if (player() && TV.osd.touchBack()) return;
        tap(TV.KEY.ESC);
    }
    window.__aplDesktopBack = back;

    function search() {
        if (!ready() || (TV.firstRun && TV.firstRun.active())) return;
        if (player()) TV.osd.close();
        if (document.querySelector('.alert.is-open,.menu.is-open,.sheet.is-open')) return;
        if (TV.person && TV.person.isOpen()) TV.person.close();
        if (TV.detail && TV.detail.isOpen()) TV.detail.dismiss();
        if (TV.topNav() === TV.shell.screen) TV.shell.go('search', true);
    }
    window.addEventListener('keydown', function (e) {
        if (!api || e.isComposing || !e.key) return;
        var key = e.key.toLowerCase();
        var action;
        if (key === 'f11' || (e.altKey && key === 'enter')) action = api.toggleFullscreen;
        else if (e.ctrlKey && key === 'm') action = api.toggleMiniPlayer;
        // Esc leaves the Mini-Player before it closes anything in it
        else if (key === 'escape' && window.__auraMini === true) action = api.toggleMiniPlayer;
        else if (key === 'browserback' || (e.altKey && key === 'arrowleft')) action = back;
        else if (editing(e.target)) return;
        else if (e.ctrlKey && (key === 'f' || key === 'k')) action = search;
        else if (player() && !e.altKey && !e.ctrlKey && !e.metaKey) {
            if (key === 'mediastop') action = TV.osd.close;
            else if (key === 'f') action = api.toggleFullscreen;
            else if (key === 'mediaplaypause' || key === ' ' || e.code === 'Space') action = TV.osd.togglePlay;
            else if (key === 'm') action = function () {
                var cur = Number(api.getVolume());
                if (cur > 0) { savedVol = cur; api.setVolume(0); TV.toast('Muted'); }
                else { api.setVolume(savedVol); TV.toast('Unmuted'); }
            };
        }
        if (action) { consume(e); if (!e.repeat) action(); }
    }, true);

    window.addEventListener('mouseup', function (e) {
        if (e.button === 3) { consume(e); back(); }
    }, true);
    window.addEventListener('auxclick', function (e) {
        if (e.button === 3) consume(e);
    }, true);
    window.addEventListener('contextmenu', function (e) {
        if (!ready() || editing(e.target)) return;
        consume(e);
        var top = TV.topNav();
        if (!top || !top.longOk) return;
        if (top === TV.shell.screen) {
            var card = e.target.closest('.card,.lcard'), page = card && card.closest('.home');
            if (page && page._vodFocusCard) {
                if (TV.shell.focusOn() === 'tabs') TV.shell.toView();
                page._vodFocusCard(card.closest('.row'), card);
            } else if (!e.target.closest('.is-focused')) return;
        }
        if (!top.canHold || top.canHold()) top.longOk();
    }, true);
    window.addEventListener('mousemove', function () {
        if (!document.body) return;
        document.body.classList.remove('cursor-idle');
        clearTimeout(idle);
        if (player()) TV.osd.desktopMove();
        idle = setTimeout(function () {
            if (player()) document.body.classList.add('cursor-idle');
        }, 2500);
    }, { passive: true });

    window.addEventListener('wheel', function (e) {
        if (!ready() || e.ctrlKey || (!e.deltaX && !e.deltaY)) return;
        var horizontal = e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY);
        var delta = horizontal && Math.abs(e.deltaX) > Math.abs(e.deltaY) ? e.deltaX : e.deltaY;
        var dir = delta > 0 ? 1 : -1;
        var axis = (horizontal ? 'x' : 'y') + dir, now = performance.now();
        consume(e);
        // Keep individual mouse notches. Coalesce the smaller deltas from a trackpad.
        if (axis === lastAxis && e.deltaMode === 0 && Math.abs(delta) < 80 && now - lastWheel < 85) return;
        lastWheel = now; lastAxis = axis;
        if (player() && !TV.osd.hasPop() && !TV.$('osd').classList.contains('has-list')) {
            if (horizontal) return;
            var v = Math.max(0, Math.min(1, Number(api.getVolume()) - dir * 0.05));
            api.setVolume(v);
            TV.toast('Volume ' + Math.round(v * 100) + '%');
            return;
        }
        if (TV.topNav() === TV.shell.screen) {
            var view = TV.views[TV.shell.current()];
            if (TV.shell.focusOn() === 'tabs' && !e.target.closest('#top') && (horizontal || dir > 0)) {
                TV.shell.toView();
                if (!horizontal && !e.target.closest('.set2')) return;
            }
            if (view && view.desktopWheel && view.desktopWheel(e.target,horizontal,dir)) return;
        }
        tap(horizontal ? (dir > 0 ? TV.KEY.RIGHT : TV.KEY.LEFT) : (dir > 0 ? TV.KEY.DOWN : TV.KEY.UP));
    }, {capture:true, passive:false});
})();
