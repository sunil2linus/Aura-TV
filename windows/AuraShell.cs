using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AuraTV;

/// <summary>
/// Dual-layer DWM hardware-composited Windows host:
///   1. VideoForm (WinForms) hosts the native libmpv Direct3D11 HWND underneath.
///   2. GlassOverlayForm (owned borderless DWM-extended WinForms Window) hosts WebView2 with
///      DefaultBackgroundColor = Transparent for true per-pixel alpha over live 4K HDR/SDR video.
/// </summary>
internal sealed class AuraShell : IDisposable
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X, Y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref WinPoint pt);

    private sealed class GlassOverlayForm : Form
    {
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                var m = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(Handle, ref m);
            }
            catch { }
        }
    }

    private readonly Form _videoForm;
    private readonly Panel _videoPanel;
    private readonly GlassOverlayForm _overlayForm;
    private readonly WebView2 _webView;
    private readonly HelperServer _helper;
    private readonly SecureStore _secure;
    private readonly DebridClient _debrid;
    private readonly MpvPlayer _player;
    private readonly Bridge _bridge;

    private bool _isFullscreen;
    private bool _isMini;
    private bool _closing;
    private FormWindowState _savedState = FormWindowState.Normal;
    private Rectangle _savedBounds;
    private Rectangle _videoLogicalRect = new(0, 0, 1920, 1080);

    public Form MainForm => _videoForm;

    public AuraShell()
    {
        _helper = new HelperServer();
        _helper.Start();
        _secure = new SecureStore();
        _debrid = new DebridClient();

        _videoForm = new Form
        {
            Text = "Aura TV",
            BackColor = Color.Black,
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(1280, 720),
            MinimumSize = new Size(640, 360)
        };
        _videoPanel = new Panel
        {
            BackColor = Color.Black,
            Bounds = new Rectangle(0, 0, 1280, 720)
        };
        _videoForm.Controls.Add(_videoPanel);

        // Create handles upfront so libmpv binds its Direct3D11 HWND immediately
        _ = _videoForm.Handle;
        _ = _videoPanel.Handle;
        ApplyDarkTitleBar(_videoForm.Handle);

        _player = new MpvPlayer(_videoPanel.Handle, EmitPlayerEvent, ApplyVideoRect);
        _bridge = new Bridge(this, _player, _helper, _secure, _debrid);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent
        };
        _overlayForm = new GlassOverlayForm
        {
            Text = "Aura TV Overlay",
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            BackColor = Color.Black
        };
        _overlayForm.Controls.Add(_webView);

        _videoForm.Shown += async (_, _) =>
        {
            LayoutStage();
            _overlayForm.Show(_videoForm);
            await InitWebViewAsync();
            LayoutStage();
        };
        _videoForm.Move += (_, _) => LayoutStage();
        _videoForm.DpiChanged += (_, _) => LayoutStage();
        _videoForm.Resize += (_, _) =>
        {
            if (_videoForm.WindowState == FormWindowState.Minimized)
                _overlayForm.Hide();
            else
            {
                if (!_overlayForm.Visible) _overlayForm.Show(_videoForm);
                LayoutStage();
            }
        };
        _videoForm.FormClosing += (_, _) => _closing = true;
        _overlayForm.FormClosing += (_, _) =>
        {
            if (!_closing && !_videoForm.IsDisposed)
            {
                _closing = true;
                try { _videoForm.Close(); } catch { }
            }
        };
        _videoForm.FormClosed += (_, _) =>
        {
            _closing = true;
            try { if (!_overlayForm.IsDisposed) _overlayForm.Close(); } catch { }
            Dispose();
        };
    }

    private static void ApplyDarkTitleBar(IntPtr hwnd)
    {
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        }
        catch { }
    }

    private void LayoutStage()
    {
        if (!_videoForm.IsHandleCreated || _videoForm.WindowState == FormWindowState.Minimized) return;
        var cs = _videoForm.ClientSize;
        if (cs.Width <= 0 || cs.Height <= 0) return;

        double scale = Math.Min(cs.Width / 1920.0, cs.Height / 1080.0);
        int stageW = Math.Max(1, (int)Math.Round(1920.0 * scale));
        int stageH = Math.Max(1, (int)Math.Round(1080.0 * scale));
        int stageX = (cs.Width - stageW) / 2;
        int stageY = (cs.Height - stageH) / 2;

        // Position native libmpv video plane in exact lockstep with the 1920x1080 UI stage
        int px = stageX + (int)Math.Round(_videoLogicalRect.X * scale);
        int py = stageY + (int)Math.Round(_videoLogicalRect.Y * scale);
        int pw = Math.Max(1, (int)Math.Round(_videoLogicalRect.Width * scale));
        int ph = Math.Max(1, (int)Math.Round(_videoLogicalRect.Height * scale));
        _videoPanel.Bounds = new Rectangle(px, py, pw, ph);

        // Position DWM transparent WebView2 overlay over the exact 16:9 stage
        var origin = new WinPoint { X = 0, Y = 0 };
        ClientToScreen(_videoForm.Handle, ref origin);
        _overlayForm.Bounds = new Rectangle(origin.X + stageX, origin.Y + stageY, stageW, stageH);

        // Scale WebView2 ZoomFactor so the 1920x1080 UI fills the stage cleanly at any window size or DPI
        if (_webView.CoreWebView2 != null)
        {
            double dpiScale = Math.Max(1.0, _videoForm.DeviceDpi / 96.0);
            double targetZoom = Math.Clamp(scale / dpiScale, 0.25, 4.0);
            if (Math.Abs(_webView.ZoomFactor - targetZoom) > 0.002)
            {
                try { _webView.ZoomFactor = targetZoom; } catch { }
            }
        }
    }

    private void ApplyVideoRect(int x, int y, int w, int h)
    {
        _videoLogicalRect = (w > 0 && h > 0) ? new Rectangle(x, y, w, h) : new Rectangle(0, 0, 1920, 1080);
        if (_videoForm.IsHandleCreated)
            _videoForm.BeginInvoke(LayoutStage);
    }

    private async Task InitWebViewAsync()
    {
        string userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraTV", "WebView2");
        Directory.CreateDirectory(userData);

        var env = await CoreWebView2Environment.CreateAsync(null, userData);
        await _webView.EnsureCoreWebView2Async(env);
        var core = _webView.CoreWebView2;

        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreDevToolsEnabled = true;

        string appDir = ResolveAppDirectory();
        core.SetVirtualHostNameToFolderMapping("auratv.local", appDir, CoreWebView2HostResourceAccessKind.Allow);
        core.AddHostObjectToScript("apl", _bridge);

        await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildBootstrapScript());
        core.Navigate("https://auratv.local/index.html");
    }

    private static string ResolveAppDirectory()
    {
        string nextToExe = Path.Combine(AppContext.BaseDirectory, "app");
        if (Directory.Exists(nextToExe) && File.Exists(Path.Combine(nextToExe, "index.html")))
            return nextToExe;
        string repoApp = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "app"));
        if (Directory.Exists(repoApp) && File.Exists(Path.Combine(repoApp, "index.html")))
            return repoApp;
        return nextToExe;
    }

    private static string BuildBootstrapScript() => """
        (function () {
            if (window.APLAndroid) return;
            var raw = window.chrome && window.chrome.webview && window.chrome.webview.hostObjects && window.chrome.webview.hostObjects.sync && window.chrome.webview.hostObjects.sync.apl;
            if (!raw) return;
            var methods = [
                'platform','version','model','isTv','isShield','isWifi','canUhd','supportsExoSdr','supportsNativeMultiview',
                'memory','light','startHelper','helperToken','secureGet','secureSet',
                'open','openSession','prepare','play','pause','stop','close','seek','duration','position','rect','method',
                'tracks','current','select','subtitles','subtitleDelay','audioDelay','property','stats','suspend','restore',
                'toneSession','toneMode','adjustTone','getVolume','setVolume','getBrightness','setBrightness','resetBrightness',
                'setFullscreen','toggleFullscreen','toggleMiniPlayer','setDisplayMode','setOrientation','setAutoPiPEnabled',
                'viewportInfo','exit','background','openLink','openExternal','typeText','typeEnd','editing','leftEdge',
                'audioVad','mvPlay','mvStop','mvStopAll','setDebridKeys','debridStatus','setScrapersEnabled','setScraperIndexes',
                'testDebridAsync','resolveDebridAsync','scrapeWithStatusAsync','vodLog','clearVodLog','exportVodLog','exportDiagLog',
                'crashReport','crashDone'
            ];
            var api = {};
            for (var i = 0; i < methods.length; i++) {
                (function (m) {
                    api[m] = function (a0, a1, a2, a3, a4, a5) {
                        switch (arguments.length) {
                            case 0: return raw[m]();
                            case 1: return raw[m](a0);
                            case 2: return raw[m](a0, a1);
                            case 3: return raw[m](a0, a1, a2);
                            case 4: return raw[m](a0, a1, a2, a3);
                            case 5: return raw[m](a0, a1, a2, a3, a4);
                            default: return raw[m](a0, a1, a2, a3, a4, a5);
                        }
                    };
                })(methods[i]);
            }
            window.APLAndroid = api;

            // Desktop keyboard & mouse shortcuts: F11 / Alt+Enter fullscreen, Ctrl+M mini Always-on-Top window,
            // Space play/pause in player, right-click quick settings menu in player, double-click fullscreen,
            // mouse wheel navigation, and fullscreen cursor auto-hide.
            window.addEventListener('keydown', function (e) {
                var tag = (e.target && e.target.tagName) || '';
                var inInput = tag === 'INPUT' || tag === 'TEXTAREA';
                if (e.key === 'F11' || (e.altKey && e.key === 'Enter')) {
                    e.preventDefault();
                    try { api.toggleFullscreen(); } catch (err) {}
                    return;
                }
                if (e.ctrlKey && (e.key === 'm' || e.key === 'M')) {
                    e.preventDefault();
                    try { api.toggleMiniPlayer(); } catch (err) {}
                    return;
                }
                if (!inInput && e.code === 'Space' && window.TV && TV.osd && TV.osd.isOpen && TV.osd.isOpen()) {
                    e.preventDefault();
                    try { TV.osd.togglePlay(); } catch (err) {}
                }
            }, true);

            window.addEventListener('contextmenu', function (e) {
                e.preventDefault();
                if (window.TV && TV.topNav) {
                    var top = TV.topNav();
                    if (top && top.longOk) {
                        try { top.longOk(); } catch (err) {}
                    }
                }
            }, false);

            var idleCursorTimer = 0;
            window.addEventListener('mousemove', function () {
                if (document.body) document.body.classList.remove('cursor-idle');
                clearTimeout(idleCursorTimer);
                idleCursorTimer = setTimeout(function () {
                    if (document.body && document.body.classList.contains('is-fullscreen')) {
                        document.body.classList.add('cursor-idle');
                    }
                }, 2500);
            }, { passive: true });

            window.addEventListener('dblclick', function () {
                if (window.TV && TV.osd && TV.osd.isOpen && TV.osd.isOpen()) {
                    try { api.toggleFullscreen(); } catch (err) {}
                }
            }, false);

            var lastWheel = 0;
            window.addEventListener('wheel', function (e) {
                if (!window.__aplKey || !window.TV || !TV.KEY) return;
                if (TV.osd && TV.osd.isOpen && TV.osd.isOpen()) return;
                var now = Date.now();
                if (now - lastWheel < 110) return;
                lastWheel = now;
                var ax = Math.abs(e.deltaX), ay = Math.abs(e.deltaY);
                var code = ax > ay
                    ? (e.deltaX > 0 ? TV.KEY.RIGHT : TV.KEY.LEFT)
                    : (e.deltaY > 0 ? TV.KEY.DOWN : TV.KEY.UP);
                window.__aplKey('keydown', code, false);
                window.__aplKey('keyup', code, false);
            }, { passive: true });
        })();
        """;

    public void EmitPlayerEvent(string name, string jsonArg, int session)
    {
        EvalScript($"window.__aplEvent && window.__aplEvent({JsonSerializer.Serialize(name)}, {jsonArg}, {session});");
    }

    public void EvalScript(string js)
    {
        try
        {
            if (!_overlayForm.IsHandleCreated) return;
            _overlayForm.BeginInvoke(() =>
            {
                if (_webView.CoreWebView2 != null)
                    _ = _webView.CoreWebView2.ExecuteScriptAsync(js);
            });
        }
        catch { }
    }

    public void SetFullscreen(bool on)
    {
        if (!_videoForm.IsHandleCreated) return;
        _videoForm.BeginInvoke(() =>
        {
            if (_isFullscreen == on) return;
            if (on)
            {
                _savedState = _videoForm.WindowState;
                _savedBounds = _videoForm.Bounds;
                _videoForm.FormBorderStyle = FormBorderStyle.None;
                _videoForm.WindowState = FormWindowState.Normal;
                _videoForm.Bounds = Screen.FromControl(_videoForm).Bounds;
                _isFullscreen = true;
            }
            else
            {
                _videoForm.FormBorderStyle = FormBorderStyle.Sizable;
                _videoForm.Bounds = _savedBounds.Width > 0 ? _savedBounds : new Rectangle(120, 80, 1280, 720);
                _videoForm.WindowState = _savedState;
                _isFullscreen = false;
            }
            LayoutStage();
        });
    }

    public void ToggleFullscreen() => SetFullscreen(!_isFullscreen);

    public void ToggleMiniPlayer()
    {
        if (!_videoForm.IsHandleCreated) return;
        _videoForm.BeginInvoke(() =>
        {
            if (_isFullscreen) SetFullscreen(false);
            _isMini = !_isMini;
            if (_isMini)
            {
                _savedBounds = _videoForm.Bounds;
                var wa = Screen.FromControl(_videoForm).WorkingArea;
                _videoForm.TopMost = true;
                _videoForm.Bounds = new Rectangle(wa.Right - 500, wa.Bottom - 300, 480, 270);
            }
            else
            {
                _videoForm.TopMost = false;
                if (_savedBounds.Width > 0) _videoForm.Bounds = _savedBounds;
            }
            LayoutStage();
        });
    }

    public string ViewportInfoJson()
    {
        var cs = _videoForm.ClientSize;
        return JsonSerializer.Serialize(new
        {
            w = Math.Max(1, cs.Width),
            h = Math.Max(1, cs.Height),
            top = 0,
            bottom = 0,
            left = 0,
            right = 0,
            tv = true
        });
    }

    public void MinimizeApp()
    {
        if (_videoForm.IsHandleCreated)
            _videoForm.BeginInvoke(() => _videoForm.WindowState = FormWindowState.Minimized);
    }

    public void ExitApp()
    {
        if (_videoForm.IsHandleCreated)
            _videoForm.BeginInvoke(() => _videoForm.Close());
    }

    public void Dispose()
    {
        try { _player.Dispose(); } catch { }
        try { _helper.Dispose(); } catch { }
    }
}
