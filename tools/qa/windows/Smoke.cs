using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace AuraTV;

/// <summary>
/// Real-app Windows integration test driver injected into an isolated test copy of AuraTV by
/// tools/qa/windows/run.py. Exercises real WebView2 + real libmpv D3D11 + DWM transparency,
/// real desktop keyboard/mouse/wheel input, screenshots, and programmatic assertions.
/// </summary>
internal sealed partial class AuraShell
{
    private async Task Smoke()
    {
        string outDir = Environment.GetEnvironmentVariable("AURATV_QA_OUT") ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(outDir);
        string logPath = Path.Combine(outDir, "report.jsonl");
        string videoPath = Environment.GetEnvironmentVariable("AURATV_QA_VIDEO")
            ?? Path.Combine(AppContext.BaseDirectory, "test.y4m");
        string videoPathJs = videoPath.Replace("\\", "/");
        File.WriteAllText(logPath, "");

        void Record(string name, bool passed, object? detail = null)
        {
            var entry = new { step = name, passed, detail };
            File.AppendAllText(logPath, JsonSerializer.Serialize(entry) + "\n");
        }

        bool TryV(JsonElement el, out JsonElement v)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("ok", out var okProp) && okProp.GetBoolean()
                && el.TryGetProperty("v", out v))
                return true;
            v = default;
            return false;
        }
        bool BoolProp(JsonElement el, string prop) => TryV(el, out var v) && v.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.True;
        string? StrProp(JsonElement el, string prop) => TryV(el, out var v) && v.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        int IntProp(JsonElement el, string prop, int fallback = int.MinValue) => TryV(el, out var v) && v.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number ? (int)Math.Round(p.GetDouble()) : fallback;
        double NumProp(JsonElement el, string prop, double fallback = double.NaN) => TryV(el, out var v) && v.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : fallback;

        async Task<JsonElement> Eval(string js, int delayMs = 200)
        {
            if (delayMs > 0) await Task.Delay(delayMs);
            string raw = await _webView.CoreWebView2.ExecuteScriptAsync(
                "(()=>{try{return {ok:true,v:(()=>{" + js + "})()};}catch(e){return {ok:false,err:String(e&&e.stack||e)};}})()");
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }

        async Task CdpKey(string type, string key, string code, int vk, int modifiers = 0, string? text = null)
        {
            var payload = new Dictionary<string, object>
            {
                ["type"] = type,
                ["key"] = key,
                ["code"] = code,
                ["windowsVirtualKeyCode"] = vk,
                ["nativeVirtualKeyCode"] = vk,
                ["modifiers"] = modifiers
            };
            if (!string.IsNullOrEmpty(text))
            {
                payload["text"] = text;
                payload["unmodifiedText"] = text;
            }
            await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent", JsonSerializer.Serialize(payload));
        }

        bool IsForeground() => Form.ActiveForm == _overlayForm || Form.ActiveForm == _videoForm;

        async Task FocusWebView()
        {
            try
            {
                _videoForm.Activate();
                _overlayForm.Activate();
                _webView.Focus();
            }
            catch { }
            await Task.Delay(120);
        }

        async Task SendRealText(string text)
        {
            await FocusWebView();
            if (IsForeground())
            {
                SendKeys.SendWait(text);
                await Task.Delay(150);
                return;
            }
            foreach (char ch in text)
            {
                string s = ch.ToString();
                int vk = char.ToUpperInvariant(ch);
                await CdpKey("rawKeyDown", s, "Key" + char.ToUpperInvariant(ch), vk);
                await CdpKey("char", s, "Key" + char.ToUpperInvariant(ch), vk, 0, s);
                await CdpKey("keyUp", s, "Key" + char.ToUpperInvariant(ch), vk);
            }
            await Task.Delay(120);
        }

        async Task SendRealSpecial(string sendKeysToken, string cdpKey, string cdpCode, int vk, int modifiers = 0)
        {
            await FocusWebView();
            if (IsForeground())
            {
                SendKeys.SendWait(sendKeysToken);
                await Task.Delay(180);
                return;
            }
            await CdpKey("keyDown", cdpKey, cdpCode, vk, modifiers);
            await CdpKey("keyUp", cdpKey, cdpCode, vk, modifiers);
            await Task.Delay(150);
        }

        (bool captured, int colorfulPixels, int brightPixels) Capture(string filename, bool analyzeVideoRegion = false)
        {
            if (!IsForeground() || _overlayForm.Width < 32 || _overlayForm.Height < 32)
                return (false, 0, 0);
            try
            {
                using var bmp = new Bitmap(_overlayForm.Width, _overlayForm.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(_overlayForm.Location, Point.Empty, bmp.Size);
                }
                int colorful = 0, bright = 0;
                if (analyzeVideoRegion)
                {
                    int x0 = (int)(bmp.Width * 0.15), x1 = (int)(bmp.Width * 0.85);
                    int y0 = (int)(bmp.Height * 0.15), y1 = (int)(bmp.Height * 0.55);
                    for (int y = y0; y < y1; y += 4)
                    {
                        for (int x = x0; x < x1; x += 4)
                        {
                            Color c = bmp.GetPixel(x, y);
                            int max = Math.Max(c.R, Math.Max(c.G, c.B));
                            int min = Math.Min(c.R, Math.Min(c.G, c.B));
                            if (max > 60) bright++;
                            if (max - min > 45) colorful++;
                        }
                    }
                }
                int tw = Math.Min(960, bmp.Width);
                int th = Math.Max(1, (int)Math.Round(bmp.Height * (tw / (double)bmp.Width)));
                using var scaled = new Bitmap(bmp, tw, th);
                scaled.Save(Path.Combine(outDir, filename), ImageFormat.Png);
                return (true, colorful, bright);
            }
            catch
            {
                return (false, 0, 0);
            }
        }

        try
        {
            // 1. Boot & libmpv availability
            Record("mpv_available", _player.IsAvailable, new { available = _player.IsAvailable, reason = _player.UnavailableReason });

            await FocusWebView();
            var boot = await Eval(@"
                window.__qaErrs = [];
                window.addEventListener('error', e => __qaErrs.push('error:' + (e.message || e)));
                window.addEventListener('unhandledrejection', e => __qaErrs.push('rej:' + (e.reason && e.reason.message || e.reason)));
                window.__qaQ = s => document.querySelector(s);
                window.__qaHit = s => {
                    var el = __qaQ(s);
                    if (!el) throw Error('Missing element: ' + s);
                    var b = el.getBoundingClientRect();
                    if (b.width <= 0 || b.height <= 0) throw Error('Zero rect: ' + s);
                    var t = document.elementFromPoint(b.x + b.width / 2, b.y + b.height / 2);
                    if (!t || !el.contains(t)) throw Error(s + ' covered by ' + (t ? t.outerHTML.slice(0, 100) : 'null'));
                    t.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: b.x + b.width / 2, clientY: b.y + b.height / 2 }));
                };
                window.__qaWheel = (s, dy, dx) => {
                    var el = __qaQ(s);
                    if (!el) throw Error('Missing wheel target: ' + s);
                    el.dispatchEvent(new WheelEvent('wheel', { bubbles: true, cancelable: true, deltaY: dy || 0, deltaX: dx || 0 }));
                };
                window.__qaState = () => ({
                    cur: TV.shell.current(),
                    focusOn: TV.shell.focusOn(),
                    activeClass: document.activeElement ? document.activeElement.className : '',
                    activeTag: document.activeElement ? document.activeElement.tagName : '',
                    fs: document.body.classList.contains('is-win-fs'),
                    w: innerWidth,
                    h: innerHeight,
                    hasFocus: document.hasFocus(),
                    avPresent: !!document.querySelector('#av')
                });
                return {
                    href: location.href,
                    bootOk: !!window.TV_BOOT_OK,
                    platform: TV.PLATFORM,
                    isWindows: !!TV.WINDOWS,
                    nativePlayer: !!(TV.player && TV.player.native),
                    topIsShell: TV.topNav() === TV.shell.screen,
                    state: __qaState()
                };
            ", 2600);
            bool bootPassed = boot.GetProperty("ok").GetBoolean()
                && boot.GetProperty("v").GetProperty("bootOk").GetBoolean()
                && boot.GetProperty("v").GetProperty("platform").GetString() == "windows"
                && boot.GetProperty("v").GetProperty("isWindows").GetBoolean()
                && boot.GetProperty("v").GetProperty("nativePlayer").GetBoolean()
                && !boot.GetProperty("v").GetProperty("state").GetProperty("avPresent").GetBoolean();
            Record("boot", bootPassed, boot);

            // 2. Settings mouse click, wheel on right & left panes, #winBackBtn, screenshot
            var setOpen = await Eval(@"
                __qaHit('[data-tab-id=settings]');
                return { state: __qaState(), cat: __qaQ('.set2__cat.is-current')?.innerText || '', row: __qaQ('.srow.is-focused')?.innerText || '' };
            ", 350);
            await Task.Delay(350);
            var setShot = Capture("settings.png");
            var setRight = await Eval(@"
                var before = __qaQ('.srow.is-focused')?.innerText || '';
                __qaWheel('.set2__right', 120, 0);
                var after = __qaQ('.srow.is-focused')?.innerText || '';
                return { before, after, changed: before !== after };
            ", 200);
            var setLeft = await Eval(@"
                var before = __qaQ('.set2__cat.is-current')?.innerText || '';
                __qaWheel('.set2__left', 120, 0);
                var after = __qaQ('.set2__cat.is-current')?.innerText || '';
                return { before, after, changed: before !== after };
            ", 200);
            var setBack = await Eval(@"
                __qaHit('#winBackBtn');
                return __qaState();
            ", 200);
            bool settingsPassed = setOpen.GetProperty("ok").GetBoolean()
                && setOpen.GetProperty("v").GetProperty("state").GetProperty("cur").GetString() == "settings"
                && setRight.GetProperty("v").GetProperty("changed").GetBoolean()
                && setLeft.GetProperty("v").GetProperty("changed").GetBoolean()
                && setBack.GetProperty("v").GetProperty("focusOn").GetString() == "tabs";
            Record("settings_nav_and_wheel", settingsPassed, new { setOpen, setRight, setLeft, setBack, screenshot = setShot.captured });

            // 3. Search native text box: real OS/WebView2 typing, Backspace (MUST NOT go home!), ArrowLeft, Ctrl+A + Backspace, Clear X, Mouse Back
            var searchOpen = await Eval(@"
                __qaHit('[data-tab-id=search]');
                return __qaState();
            ", 250);
            await Task.Delay(250);
            var searchFocused = await Eval(@"
                var inp = __qaQ('.search__input');
                var r = inp ? inp.getBoundingClientRect() : null;
                return {
                    exists: !!inp,
                    visible: !!(r && r.width > 100 && r.height > 20),
                    active: document.activeElement === inp,
                    state: __qaState()
                };
            ", 150);

            string inputDriver = IsForeground() ? "SendKeys(Win32)" : "CDP";
            await SendRealText("matrix");
            var afterType = await Eval(@"
                var inp = __qaQ('.search__input');
                return { val: inp ? inp.value : null, cur: TV.shell.current(), focusOn: TV.shell.focusOn(), active: document.activeElement === inp };
            ", 150);

            await SendRealSpecial("{BACKSPACE}", "Backspace", "Backspace", 8);
            var afterBs = await Eval(@"
                var inp = __qaQ('.search__input');
                return { val: inp ? inp.value : null, cur: TV.shell.current(), focusOn: TV.shell.focusOn(), active: document.activeElement === inp };
            ", 150);

            await SendRealSpecial("{LEFT}", "ArrowLeft", "ArrowLeft", 37);
            var afterLeft = await Eval(@"
                var inp = __qaQ('.search__input');
                return { val: inp ? inp.value : null, selStart: inp ? inp.selectionStart : -1, cur: TV.shell.current(), active: document.activeElement === inp };
            ", 150);

            await SendRealSpecial("^a", "a", "KeyA", 65, 2);
            var afterCtrlA = await Eval(@"
                var inp = __qaQ('.search__input');
                return { val: inp ? inp.value : null, selStart: inp ? inp.selectionStart : -1, selEnd: inp ? inp.selectionEnd : -1 };
            ", 150);

            await SendRealSpecial("{BACKSPACE}", "Backspace", "Backspace", 8);
            var afterCtrlABs = await Eval(@"
                var inp = __qaQ('.search__input');
                return { val: inp ? inp.value : null, cur: TV.shell.current(), active: document.activeElement === inp };
            ", 150);

            await SendRealText("dune");
            var afterClearBtn = await Eval(@"
                var before = __qaQ('.search__input')?.value;
                __qaHit('.search__clr');
                return { before, after: __qaQ('.search__input')?.value, cur: TV.shell.current() };
            ", 200);

            // Esc while query has text clears query first; Mouse Back on empty search exits to tabs
            await SendRealText("hi");
            await SendRealSpecial("{ESC}", "Escape", "Escape", 27);
            var afterEscClear = await Eval(@"
                return { val: __qaQ('.search__input')?.value, cur: TV.shell.current(), focusOn: TV.shell.focusOn() };
            ", 200);

            var afterMouseBack = await Eval(@"
                __qaQ('.search__input').dispatchEvent(new MouseEvent('mouseup', { button: 3, bubbles: true, cancelable: true }));
                return __qaState();
            ", 200);

            bool searchPassed = BoolProp(searchFocused, "visible")
                && BoolProp(searchFocused, "active")
                && StrProp(afterType, "val") == "matrix"
                && StrProp(afterBs, "val") == "matri"
                && StrProp(afterBs, "cur") == "search"
                && IntProp(afterLeft, "selStart") == 4
                && StrProp(afterLeft, "cur") == "search"
                && IntProp(afterCtrlA, "selStart") == 0
                && IntProp(afterCtrlA, "selEnd") == 5
                && StrProp(afterCtrlABs, "val") == ""
                && StrProp(afterCtrlABs, "cur") == "search"
                && StrProp(afterClearBtn, "before") == "dune"
                && StrProp(afterClearBtn, "after") == ""
                && StrProp(afterEscClear, "val") == ""
                && StrProp(afterEscClear, "cur") == "search"
                && StrProp(afterMouseBack, "focusOn") == "tabs";
            Record("search_native_input", searchPassed, new
            {
                inputDriver,
                searchOpen,
                searchFocused,
                afterType,
                afterBs,
                afterLeft,
                afterCtrlA,
                afterCtrlABs,
                afterClearBtn,
                afterEscClear,
                afterMouseBack
            });

            // 4. Text input prompt modal (TV.fieldPrompt used by IPTV / Setup / Settings fields)
            var promptOpen = await Eval(@"
                window.__qaPromptSaved = null;
                window.__qaPromptCancelled = false;
                TV.fieldPrompt({
                    title: 'IPTV Server URL',
                    message: 'Enter provider server address',
                    value: 'http://old.tv',
                    placeholder: 'http://server:port',
                    url: true,
                    onSave: function(v) { window.__qaPromptSaved = v; },
                    onCancel: function() { window.__qaPromptCancelled = true; }
                });
                return true;
            ", 150);
            var promptCheck = await Eval(@"
                var inp = __qaQ('#alert.is-open .kprompt__in');
                var r = inp ? inp.getBoundingClientRect() : null;
                return {
                    exists: !!inp,
                    visible: !!(r && r.width > 150 && r.height > 24),
                    focused: document.activeElement === inp,
                    val: inp ? inp.value : null
                };
            ", 250);
            var promptShot = Capture("prompt.png");
            await SendRealSpecial("^a", "a", "KeyA", 65, 2);
            await SendRealText("http://demo.tv");
            await SendRealSpecial("{ENTER}", "Enter", "Enter", 13);
            var promptSaved = await Eval(@"
                return { saved: window.__qaPromptSaved, stillOpen: !!__qaQ('#alert.is-open') };
            ", 250);
            // Also verify Escape cancels a second prompt cleanly
            await Eval(@"
                window.__qaPromptCancelled = false;
                TV.fieldPrompt({
                    title: 'Username',
                    value: 'alice',
                    onSave: function() {},
                    onCancel: function() { window.__qaPromptCancelled = true; }
                });
                return true;
            ", 150);
            await SendRealSpecial("{ESC}", "Escape", "Escape", 27);
            var promptCancelled = await Eval(@"
                return { cancelled: !!window.__qaPromptCancelled, stillOpen: !!__qaQ('#alert.is-open') };
            ", 200);
            bool promptPassed = BoolProp(promptCheck, "visible")
                && BoolProp(promptCheck, "focused")
                && StrProp(promptSaved, "saved") == "http://demo.tv"
                && TryV(promptSaved, out var psV) && !psV.GetProperty("stillOpen").GetBoolean()
                && BoolProp(promptCancelled, "cancelled")
                && TryV(promptCancelled, out var pcV) && !pcV.GetProperty("stillOpen").GetBoolean();
            Record("field_prompt_modal", promptPassed, new { promptCheck, promptSaved, promptCancelled, screenshot = promptShot.captured });

            // 5. Ctrl+K shortcut opens Search from Home
            await Eval("TV.shell.go('home', true); return __qaState();", 200);
            await SendRealSpecial("^k", "k", "KeyK", 75, 2);
            var ctrlK = await Eval("return __qaState();", 250);
            await Eval("__qaHit('#winBackBtn'); return __qaState();", 200);
            bool ctrlKPassed = StrProp(ctrlK, "cur") == "search"
                && StrProp(ctrlK, "focusOn") == "view";
            Record("ctrl_k_shortcut", ctrlKPassed, ctrlK);

            // 6. Fullscreen toggle (#winFsBtn enter)
            await Eval("__qaHit('#winFsBtn'); return true;", 150);
            var fsEnter = await Eval("return { state: __qaState(), nativeFs: " + (_isFullscreen ? "true" : "false") + " };", 550);
            bool fsEnterPassed = TryV(fsEnter, out var fsV) && fsV.GetProperty("state").GetProperty("fs").GetBoolean() && _isFullscreen;
            Record("fullscreen_enter", fsEnterPassed, new { fsEnter, nativeFs = _isFullscreen });

            // 7. Home shelves horizontal/vertical mouse wheel, card click, header non-overlap
            await Eval(@"
                TV.views.home = TV.vodView({
                    id: 'home',
                    data: () => Promise.resolve({
                        rows: [0, 1, 2, 3].map(r => ({
                            title: 'Shelf ' + r,
                            items: Array.from({ length: 14 }, (_, i) => ({
                                id: 'm' + r + '-' + i,
                                name: 'Test ' + r + ' ' + i,
                                kind: 'movie'
                            }))
                        }))
                    })
                });
                TV.shell.go('home', true);
                return __qaState();
            ", 250);
            var rowsInit = await Eval("window.__qaRows = () => [...document.querySelectorAll('#v-home .row')].map(r => [r._strip.index, r._strip.active]); return __qaRows();", 850);
            var rowsHoriz = await Eval("__qaWheel('#v-home .row', 0, 120); return __qaRows();", 250);
            var rowsVert = await Eval("__qaWheel('#v-home .row', 120, 0); return __qaRows();", 450);
            var rowsVertHoriz = await Eval("__qaWheel('#v-home .row:nth-child(2)', 0, 120); return __qaRows();", 650);
            var cardClick = await Eval(@"
                window.__qaClicked = '';
                var oldOpen = TV.detail.open;
                TV.detail.open = it => { window.__qaClicked = it.id; };
                __qaHit('#v-home .row:nth-child(2) .card:nth-child(4)');
                TV.detail.open = oldOpen;
                var wf = __qaQ('#v-home .wfocus__title') || __qaQ('#v-home .wfocus'), wb = __qaQ('#winBackBtn');
                var wfr = wf ? wf.getBoundingClientRect() : null, wbr = wb ? wb.getBoundingClientRect() : null;
                var overlaps = !!(wfr && wbr && !(wfr.right <= wbr.left || wfr.left >= wbr.right || wfr.bottom <= wbr.top || wfr.top >= wbr.bottom));
                return {
                    clicked: window.__qaClicked,
                    rows: __qaRows(),
                    focusedIdx: __qaQ('#v-home .card.is-focused')?._idx,
                    wfTop: wfr ? Math.round(wfr.top) : -1,
                    wbBottom: wbr ? Math.round(wbr.bottom) : -1,
                    noHeaderOverlap: !overlaps
                };
            ", 450);
            var homeShot = Capture("home.png");
            await Eval("__qaHit('#winBackBtn'); return __qaState();", 200);
            bool shelvesPassed = TryV(rowsHoriz, out var rhV) && rhV[0][0].GetInt32() == 1
                && TryV(rowsVert, out var rvV) && rvV[1][1].GetBoolean()
                && TryV(rowsVertHoriz, out var rvhV) && rvhV[1][0].GetInt32() == 1
                && StrProp(cardClick, "clicked") == "m1-3"
                && BoolProp(cardClick, "noHeaderOverlap");
            Record("home_shelves_mouse", shelvesPassed, new { rowsInit, rowsHoriz, rowsVert, rowsVertHoriz, cardClick });

            // 8. Real libmpv video playback, live pixel check, Space play/pause, wheel volume, seekbar click, Stream Info popup, Back button
            var playOpen = await Eval($@"
                TV.shell.go('home', true);
                TV.osd.vod({{ item: {{ id: 'smoke', kind: 'movie', name: 'Colorbars Smoke Test' }}, resumeKey: 'smoke', title: 'Colorbars Smoke Test', url: '{videoPathJs}' }});
                return TV.osd.isOpen();
            ", 250);
            var play1 = await Eval(@"
                return {
                    state: TV.player.state(),
                    pos: APLAndroid.position(),
                    dur: APLAndroid.duration(),
                    tracks: APLAndroid.tracks(),
                    avPresent: !!document.querySelector('#av'),
                    bodyClass: document.body.className
                };
            ", 1800);
            var play2 = await Eval("return { state: TV.player.state(), pos: APLAndroid.position() };", 700);

            // Show OSD over live video and capture screenshot + check non-black colorful video pixels!
            await Eval("window.dispatchEvent(new MouseEvent('mousemove')); return true;", 150);
            await Task.Delay(350);
            var playShot = Capture("playing.png", analyzeVideoRegion: true);

            // Real Space key toggles Pause -> Play
            await SendRealSpecial(" ", " ", "Space", 32);
            var afterPause = await Eval("return { state: TV.player.state() };", 350);
            await SendRealSpecial(" ", " ", "Space", 32);
            var afterResume = await Eval("return { state: TV.player.state() };", 350);

            // Real M key toggles Mute -> Unmute
            await SendRealText("m");
            var afterMute = await Eval("return { vol: Number(APLAndroid.getVolume()) };", 250);
            await SendRealText("m");
            var afterUnmute = await Eval("return { vol: Number(APLAndroid.getVolume()) };", 250);

            // Mouse wheel in player adjusts volume by 5%
            var volWheel = await Eval(@"
                var before = Number(APLAndroid.getVolume());
                window.dispatchEvent(new WheelEvent('wheel', { bubbles: true, cancelable: true, deltaY: 120 }));
                var after = Number(APLAndroid.getVolume());
                return { before, after, delta: Math.round((before - after) * 100) };
            ", 200);

            // Seek bar click
            await Eval("window.dispatchEvent(new MouseEvent('mousemove')); return true;", 150);
            var seekClick = await Eval(@"
                __qaHit('.osd__seek .bar');
                return { state: TV.player.state(), pos: TV.player.position() };
            ", 350);

            // Right-click opens Quick Menu during playback -> clicking outside panel dismisses it
            var ctxMenu = await Eval(@"
                __qaQ('#osd').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 600, clientY: 400 }));
                return { menuOpen: !!__qaQ('.menu.is-open'), items: document.querySelectorAll('.menu.is-open .menu__item').length };
            ", 250);
            var ctxClose = await Eval(@"
                var m = __qaQ('.menu.is-open');
                if (m) m.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, clientX: 50, clientY: 50 }));
                return { menuOpen: !!__qaQ('.menu.is-open'), osdOpen: TV.osd.isOpen() };
            ", 450);

            // Stream Info popup open -> #winBackBtn closes popup -> #winBackBtn closes player
            await Eval("window.dispatchEvent(new MouseEvent('mousemove')); return true;", 150);
            var infoPop = await Eval(@"
                __qaHit('.pv__btn[data-kind=info]');
                return { hasPop: TV.osd.hasPop(), title: __qaQ('.osd__pophead')?.innerText || '' };
            ", 250);
            var backClosesPop = await Eval(@"
                __qaHit('#winBackBtn');
                return { hasPop: TV.osd.hasPop(), osdOpen: TV.osd.isOpen() };
            ", 250);
            var backClosesOsd = await Eval(@"
                __qaHit('#winBackBtn');
                return { osdOpen: TV.osd.isOpen(), state: __qaState() };
            ", 300);

            double p1Pos = NumProp(play1, "pos", -1);
            double p2Pos = NumProp(play2, "pos", -1);
            double dur = NumProp(play1, "dur", -1);
            bool pixelCheckOk = !playShot.captured || (playShot.colorfulPixels > 500 && playShot.brightPixels > 500);
            bool playbackPassed = TryV(playOpen, out var poV) && poV.ValueKind == JsonValueKind.True
                && StrProp(play1, "state") == "PLAYING"
                && !BoolProp(play1, "avPresent")
                && dur >= 5000
                && p2Pos > p1Pos
                && pixelCheckOk
                && StrProp(afterPause, "state") == "PAUSED"
                && StrProp(afterResume, "state") == "PLAYING"
                && NumProp(afterMute, "vol", 1) == 0
                && NumProp(afterUnmute, "vol", 0) > 0.5
                && IntProp(volWheel, "delta") == 5
                && BoolProp(ctxMenu, "menuOpen")
                && IntProp(ctxMenu, "items") >= 3
                && !BoolProp(ctxClose, "menuOpen")
                && BoolProp(ctxClose, "osdOpen")
                && BoolProp(infoPop, "hasPop")
                && !BoolProp(backClosesPop, "hasPop")
                && BoolProp(backClosesPop, "osdOpen")
                && !BoolProp(backClosesOsd, "osdOpen")
                && TryV(backClosesOsd, out var bcoV) && bcoV.GetProperty("state").GetProperty("fs").GetBoolean(); // window mode preserved!
            Record("real_mpv_playback", playbackPassed, new
            {
                play1,
                play2,
                screenshot = playShot.captured,
                colorfulPixels = playShot.colorfulPixels,
                brightPixels = playShot.brightPixels,
                afterPause,
                afterResume,
                afterMute,
                afterUnmute,
                volWheel,
                seekClick,
                ctxMenu,
                ctxClose,
                infoPop,
                backClosesPop,
                backClosesOsd
            });

            // 9. Exit Fullscreen -> Mini Player toggle (480x270 + fitStage zoom + #winFsBtn inside viewport) -> Restore
            await Eval("__qaHit('#winFsBtn'); return true;", 150);
            var fsExit = await Eval("return __qaState();", 500);
            await Eval("APLAndroid.toggleMiniPlayer(); return true;", 150);
            var miniOn = await Eval(@"
                var r = __qaQ('#winFsBtn').getBoundingClientRect();
                return {
                    state: __qaState(),
                    vp: JSON.parse(APLAndroid.viewportInfo()),
                    fsRight: Math.round(r.right),
                    zoom: document.documentElement.style.zoom
                };
            ", 550);
            var miniShot = Capture("mini.png");
            await Eval("APLAndroid.toggleMiniPlayer(); return true;", 150);
            var miniOff = await Eval(@"
                return {
                    state: __qaState(),
                    vp: JSON.parse(APLAndroid.viewportInfo()),
                    zoom: document.documentElement.style.zoom
                };
            ", 550);
            bool miniPassed = TryV(fsExit, out var fseV) && !fseV.GetProperty("fs").GetBoolean()
                && !_isFullscreen
                && TryV(miniOn, out var moV) && moV.GetProperty("vp").GetProperty("w").GetInt32() == 480
                && moV.GetProperty("vp").GetProperty("h").GetInt32() == 270
                && moV.GetProperty("fsRight").GetInt32() <= 1920
                && TryV(miniOff, out var mofV) && mofV.GetProperty("vp").GetProperty("w").GetInt32() >= 640
                && !_isMini;
            Record("fullscreen_exit_and_mini_player", miniPassed, new { fsExit, miniOn, miniOff, screenshot = miniShot.captured });

            // 10. Zero uncaught page errors
            var errs = await Eval("return { errs: window.__qaErrs || [], osdOpen: TV.osd.isOpen(), playerState: TV.player.state() };", 150);
            bool zeroErrs = TryV(errs, out var errV) && errV.GetProperty("errs").GetArrayLength() == 0
                && !errV.GetProperty("osdOpen").GetBoolean();
            Record("zero_errors", zeroErrs, errs);
        }
        catch (Exception ex)
        {
            Record("unhandled_exception", false, ex.ToString());
        }
        finally
        {
            _videoForm.Close();
        }
    }
}
