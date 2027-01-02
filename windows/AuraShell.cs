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

    private sealed record WindowPrefs(int X, int Y, int W, int H, bool Maximized);

    private readonly Form _videoForm;
    private readonly Panel _videoPanel;
    private readonly GlassOverlayForm _overlayForm;
    private readonly WebView2 _webView;
    private readonly HelperServer _helper;
    private readonly SecureStore _secure;
    private readonly DebridClient _debrid;
    private readonly TorrentScraper _scraper;
    private readonly WindowsUpdater _updater;
    private readonly MpvPlayer _player;
    private readonly Bridge _bridge;
    private readonly string _windowPrefsPath;

    private bool _isFullscreen;
    private bool _isMini;
    private bool _tilesHidden;
    private bool _savedTopMost;
    private bool _closing;
    private FormWindowState _savedState = FormWindowState.Normal;
    private Rectangle _savedBounds;
    private Rectangle _videoLogicalRect = new(0, 0, 1920, 1080);

    public Form MainForm => _videoForm;
    public bool SwapRequested => _updater.SwapRequested;

    public AuraShell()
    {
        string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV");
        Directory.CreateDirectory(dataDir);
        _windowPrefsPath = Path.Combine(dataDir, "window.json");

        _helper = new HelperServer();
        _helper.Start();
        _secure = new SecureStore();

        _videoForm = new Form
        {
            Text = "Aura TV",
            BackColor = Color.Black,
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(1280, 720),
            MinimumSize = new Size(640, 360)
        };
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var ico = Icon.ExtractAssociatedIcon(exe);
                if (ico != null) _videoForm.Icon = ico;
            }
        }
        catch { }

        RestoreWindowPrefs();

        _videoPanel = new Panel
        {
            BackColor = Color.Black,
            Bounds = new Rectangle(0, 0, _videoForm.ClientSize.Width, _videoForm.ClientSize.Height)
        };
        _videoForm.Controls.Add(_videoPanel);

        // Create handles upfront so libmpv binds its Direct3D11 HWND immediately
        _ = _videoForm.Handle;
        _ = _videoPanel.Handle;
        ApplyDarkTitleBar(_videoForm.Handle);

        Action<string, string>? bridgeLog = null;
        _player = new MpvPlayer(_videoPanel.Handle, EmitPlayerEvent, ApplyVideoRect, () => _isFullscreen, (t, m) => bridgeLog?.Invoke(t, m));
        _debrid = new DebridClient(_secure, (t, m) => bridgeLog?.Invoke(t, m));
        _scraper = new TorrentScraper(_debrid, (t, m) => bridgeLog?.Invoke(t, m));
        _updater = new WindowsUpdater(EmitUpdateState, ExitApp, (t, m) => bridgeLog?.Invoke(t, m), () => _player.HasMedia, Bridge.PackageVersion);
        _bridge = new Bridge(this, _player, _helper, _secure, _debrid, _scraper, _updater);
        bridgeLog = _bridge.vodLog;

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
        _videoForm.Activated += (_, _) =>
        {
            if (!_closing && _overlayForm.Visible && _webView.CoreWebView2 != null)
                _overlayForm.BeginInvoke(() => { if (!_closing && Form.ActiveForm == _videoForm) _webView.Focus(); });
        };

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
            bool minimized = _videoForm.WindowState == FormWindowState.Minimized;
            if (minimized != _tilesHidden)
            {
                _tilesHidden = minimized;
                foreach (var tile in _tiles.Values) tile.Player?.Show(!minimized);
            }
            if (minimized)
                _overlayForm.Hide();
            else
            {
                if (!_overlayForm.Visible) _overlayForm.Show(_videoForm);
                LayoutStage();
            }
        };
        _videoForm.FormClosing += (_, _) =>
        {
            _closing = true;
            SaveWindowPrefs();
        };
        _overlayForm.FormClosing += (_, _) =>
        {
            if (!_closing && !_videoForm.IsDisposed)
            {
                _closing = true;
                SaveWindowPrefs();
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

    private void RestoreWindowPrefs()
    {
        try
        {
            if (!File.Exists(_windowPrefsPath)) return;
            var p = JsonSerializer.Deserialize<WindowPrefs>(File.ReadAllText(_windowPrefsPath));
            if (p == null || p.W < 640 || p.H < 360) return;
            var rect = new Rectangle(p.X, p.Y, p.W, p.H);
            bool visibleOnAny = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect));
            if (!visibleOnAny) return;
            _videoForm.StartPosition = FormStartPosition.Manual;
            _videoForm.Bounds = rect;
            if (p.Maximized) _videoForm.WindowState = FormWindowState.Maximized;
        }
        catch { }
    }

    private void SaveWindowPrefs()
    {
        try
        {
            // Closed from the Mini-Player or full screen: the window before it is the one to come back to
            bool other = _isFullscreen || _isMini;
            bool max = (other ? _savedState : _videoForm.WindowState) == FormWindowState.Maximized;
            var b = other ? _savedBounds : max ? _videoForm.RestoreBounds : _videoForm.Bounds;
            if (b.Width < 640 || b.Height < 360) return;
            File.WriteAllText(_windowPrefsPath, JsonSerializer.Serialize(new WindowPrefs(b.X, b.Y, b.Width, b.Height, max)));
        }
        catch { }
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
        foreach (var tile in _tiles.Values)
            tile.Panel.Bounds = new Rectangle(stageX + (int)Math.Round(tile.Place.X * scale), stageY + (int)Math.Round(tile.Place.Y * scale),
                Math.Max(1, (int)Math.Round(tile.Place.Width * scale)), Math.Max(1, (int)Math.Round(tile.Place.Height * scale)));

        // Position DWM transparent WebView2 overlay over the exact 16:9 stage
        var origin = new WinPoint { X = 0, Y = 0 };
        ClientToScreen(_videoForm.Handle, ref origin);
        _overlayForm.Bounds = new Rectangle(origin.X + stageX, origin.Y + stageY, stageW, stageH);

        // Scale WebView2 ZoomFactor so the 1920x1080 UI fills the stage cleanly at any window size or DPI
        if (_webView.CoreWebView2 != null)
        {
            double dpiScale = Math.Max(1.0, _videoForm.DeviceDpi / 96.0);
            double targetZoom = Math.Clamp(scale / dpiScale, 0.1, 4.0);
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

    // ---- Multiview: the channels without sound (js/multiview.js) ----
    private sealed class TileWindow
    {
        public required Panel Panel;
        public required Rectangle Place;
        public WindowsTile? Player;
    }
    private readonly Dictionary<int, TileWindow> _tiles = [];

    /// <summary>Two channels to start with. The page needs the window's size too: it changes with every drag of an edge.</summary>
    public string MultiviewCapacity()
    {
        double dpi = Math.Max(1, _videoForm.DeviceDpi / 96.0);
        var size = _videoForm.ClientSize;
        return JsonSerializer.Serialize(new { players = _player.IsAvailable ? 2 : 1, w = (int)(size.Width / dpi), h = (int)(size.Height / dpi) });
    }

    public bool PlayTile(int slot, string? url, int x, int y, int w, int h)
    {
        if (_closing || slot != 1 || !_player.IsAvailable || w < 1 || h < 1 || x < 0 || y < 0 || x + w > 1920 || y + h > 1080) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")) return false;
        _videoForm.BeginInvoke(() =>
        {
            CloseTile(slot);
            if (_closing) return;
            var tile = new TileWindow { Panel = new Panel { BackColor = Color.Black }, Place = new Rectangle(x, y, w, h) };
            _tiles[slot] = tile;
            _videoForm.Controls.Add(tile.Panel);
            tile.Panel.BringToFront();
            LayoutStage();
            try
            {
                tile.Player = new WindowsTile(tile.Panel.Handle, url!, _player.Agent, _player.GpuInfo,
                    why => TileSays(slot, tile, () =>
                    {
                        CloseTile(slot);
                        TellTile("_onTileError", slot, $"'{why}',", url!);
                    }),
                    () => TileSays(slot, tile, () => TellTile("_onTileReady", slot, "", url!)));
                if (_videoForm.WindowState == FormWindowState.Minimized) tile.Player.Show(false);
            }
            catch (Exception ex)
            {
                _bridge.vodLog("MV", "tile failed: " + ex.GetType().Name);
                CloseTile(slot);
                TellTile("_onTileError", slot, "'decoder',", url!);
            }
        });
        return true;
    }

    // mpv's thread to the window's, and only while the tile is the one that is there
    private void TileSays(int slot, TileWindow tile, Action run)
    {
        try { _videoForm.BeginInvoke(() => { if (_tiles.TryGetValue(slot, out var now) && now == tile) run(); }); }
        catch (InvalidOperationException) { }
    }

    private void TellTile(string what, int slot, string why, string url)
        => EvalScript($"window.TV&&TV.multiview&&TV.multiview.{what}&&TV.multiview.{what}({slot},{why}{JsonSerializer.Serialize(url)});");

    public void MoveTile(int slot, int x, int y, int w, int h)
    {
        if (_closing || w < 1 || h < 1 || x < 0 || y < 0 || x + w > 1920 || y + h > 1080) return;
        _videoForm.BeginInvoke(() =>
        {
            if (!_tiles.TryGetValue(slot, out var tile)) return;
            tile.Place = new Rectangle(x, y, w, h);
            LayoutStage();
        });
    }

    public void StopTiles(int slot = 0)
    {
        if (_closing || !_videoForm.IsHandleCreated) return;
        _videoForm.BeginInvoke(() => { foreach (int s in slot > 0 ? [slot] : _tiles.Keys.ToArray()) CloseTile(s); });
    }

    private void CloseTile(int slot)
    {
        if (!_tiles.Remove(slot, out var tile)) return;
        tile.Panel.Visible = false;
        void Gone()
        {
            try { _videoForm.BeginInvoke(() => { _videoForm.Controls.Remove(tile.Panel); tile.Panel.Dispose(); }); }
            catch (InvalidOperationException) { }          // the window went first, and its panels with it
        }
        if (tile.Player == null) Gone(); else tile.Player.Close(Gone);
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
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || uri.Host != "auratv.local" || !uri.IsDefaultPort)
                e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreDevToolsEnabled = true;

        string appDir = ResolveAppDirectory();
        core.SetVirtualHostNameToFolderMapping("auratv.local", appDir, CoreWebView2HostResourceAccessKind.Allow);
        core.AddHostObjectToScript("apl", _bridge);

        await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildBootstrapScript());
        using var input = new StreamReader(typeof(AuraShell).Assembly.GetManifestResourceStream("AuraTV.DesktopInput.js")!);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(await input.ReadToEndAsync());
        core.NavigationCompleted += (_, _) =>
        {
            if (!_closing) EvalScript(WindowStateScript());
            if (UpdateSwap.Read(AppContext.BaseDirectory)?.Phase == "swapped") ConfirmUpdate();
        };
        core.Navigate("https://auratv.local/index.html");
    }

    /// <summary>A new version counts as working once its page is up. Until then the previous one is kept.</summary>
    private async void ConfirmUpdate()
    {
        for (int i = 0; i < 120 && !_closing; i++)
        {
            try
            {
                if (await _webView.CoreWebView2.ExecuteScriptAsync("window.TV_BOOT_OK === true") == "true")
                {
                    UpdateSwap.Confirm(AppContext.BaseDirectory);
                    return;
                }
            }
            catch { }
            await Task.Delay(1000);
        }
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
            if (window !== window.top || location.origin !== 'https://auratv.local' || window.APLAndroid) return;
            var raw = window.chrome && window.chrome.webview && window.chrome.webview.hostObjects && window.chrome.webview.hostObjects.sync && window.chrome.webview.hostObjects.sync.apl;
            if (!raw) return;
            var methods = [
                'platform','version','model','isTv','isMobile','isShield','isWifi','canUhd','supportsExoSdr',
                'supportsNativeMultiview','supportsCatalogScan','isCatalogScanRunning','catalogScan','request',
                'memory','light','startHelper','helperToken','helperFeatures','secureGet','secureSet',
                'open','openSession','prepare','play','pause','stop','close','seek','duration','position','rect','method',
                'tracks','current','select','subtitles','subtitleDelay','audioDelay','property','stats','audioDevices','audioStatus','audioRouteChanged','setAuraAtmos','adjustAudioStage','suspend','restore',
                'toneSession','toneMode','adjustTone','supportsSdrBrightness','sdrFeatures','previewSdrSplit','getVolume','setVolume','getBrightness','setBrightness','resetBrightness',
                'setFullscreen','toggleFullscreen','toggleMiniPlayer','setDisplayMode','setOrientation','setAutoPiPEnabled',
                'viewportInfo','exit','background','openLink','openExternal','editing','leftEdge',
                'audioVad','mvCapacity','mvRect','mvPlay','mvStop','mvStopAll','setDebridKeys','debridStatus','setScrapersEnabled','setScraperIndexes',
                'testDebridAsync','resolveDebridAsync','scrapeAsync','scrapeWithStatusAsync',
                'canInstallApks','openUnknownSources','installApkUpdate','installPackageUpdate','readyApkVersion','reopenApkInstaller','showUpdatePackage','takeUndoneUpdate',
                'vodLog','clearVodLog','exportVodLog','exportDiagLog','crashReport','crashDone'
            ];
            var api = {};
            for (var i = 0; i < methods.length; i++) {
                (function (m) {
                    api[m] = function (a0, a1, a2, a3, a4, a5, a6, a7) {
                        if (m === 'scrapeWithStatusAsync') {
                            return raw[m](a0, a1, a2, a3, a4, a5, a6, arguments.length >= 8 ? !!a7 : false);
                        }
                        if (m === 'setDebridKeys') {
                            // null leaves that service alone. It does not survive the trip into .NET, so each key goes on its own.
                            var kept = true;
                            if (a0 != null) kept = raw.setDebridKey('rd', String(a0));
                            if (a1 != null) kept = raw.setDebridKey('tb', String(a1)) && kept;
                            return kept;
                        }
                        if (m === 'exportVodLog') {
                            return raw[m](!!a0);
                        }
                        switch (arguments.length) {
                            case 0: return raw[m]();
                            case 1: return raw[m](a0);
                            case 2: return raw[m](a0, a1);
                            case 3: return raw[m](a0, a1, a2);
                            case 4: return raw[m](a0, a1, a2, a3);
                            case 5: return raw[m](a0, a1, a2, a3, a4);
                            case 6: return raw[m](a0, a1, a2, a3, a4, a5);
                            case 7: return raw[m](a0, a1, a2, a3, a4, a5, a6);
                            default: return raw[m](a0, a1, a2, a3, a4, a5, a6, a7);
                        }
                    };
                })(methods[i]);
            }
            window.APLAndroid = api;

        })();
        """;

    public void EmitPlayerEvent(string name, string jsonArg, int session)
    {
        EvalScript($"window.__aplEvent && window.__aplEvent({JsonSerializer.Serialize(name)}, {jsonArg}, {session});");
    }

    public void EmitUpdateState(string stateObjJson)
    {
        EvalScript($"window.__aplUpdateState && window.__aplUpdateState({stateObjJson});");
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

    private void RestoreNormalWindow()
    {
        _videoForm.WindowState = FormWindowState.Normal;
        _videoForm.FormBorderStyle = FormBorderStyle.Sizable;
        _videoForm.TopMost = _savedTopMost;
        _videoForm.MinimumSize = new Size(640, 360);
        _videoForm.Bounds = WindowsMiniWindow.Back(_savedBounds, Screen.AllScreens.Select(s => s.WorkingArea), Screen.FromControl(_videoForm).WorkingArea);
        _videoForm.WindowState = _savedState;
        _isMini = _isFullscreen = false;
    }

    private void ToggleWindowMode(bool mini)
    {
        if (_closing || !_videoForm.IsHandleCreated) return;
        _videoForm.BeginInvoke(() =>
        {
            if (_closing) return;
            bool restore = mini ? _isMini : _isFullscreen;
            if (_isMini || _isFullscreen) RestoreNormalWindow();
            if (!restore)
            {
                _savedState = _videoForm.WindowState;
                _savedTopMost = _videoForm.TopMost;
                _savedBounds = _savedState == FormWindowState.Maximized ? _videoForm.RestoreBounds : _videoForm.Bounds;
                Screen screen = Screen.FromControl(_videoForm);
                _videoForm.WindowState = FormWindowState.Normal;
                if (mini)
                {
                    _isMini = true;
                    _videoForm.MinimumSize = new Size(320, 180);
                    _videoForm.TopMost = true;
                    _videoForm.ClientSize = WindowsMiniWindow.Picture(screen.WorkingArea, _videoForm.DeviceDpi);
                    _videoForm.Location = WindowsMiniWindow.Corner(screen.WorkingArea, _videoForm.Size);
                }
                else
                {
                    _isFullscreen = true;
                    _videoForm.FormBorderStyle = FormBorderStyle.None;
                    _videoForm.Bounds = screen.Bounds;
                }
            }
            LayoutStage();
            _player.OnFullscreenChanged(_isFullscreen);
            _webView.Focus();
            EvalScript(WindowStateScript());
        });
    }

    private string WindowStateScript()
        => $"window.__aplFullscreenChanged && window.__aplFullscreenChanged({(_isFullscreen ? "true" : "false")});" +
           $"window.__auraMini = {(_isMini ? "true" : "false")}; window.__aplMiniChanged && window.__aplMiniChanged(window.__auraMini);";

    public void ToggleFullscreen() => ToggleWindowMode(false);
    public void ToggleMiniPlayer() => ToggleWindowMode(true);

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
        foreach (var tile in _tiles.Values) tile.Player?.Dispose();
        _tiles.Clear();
        try { _player.Dispose(); } catch { }
        try { _scraper.Dispose(); } catch { }
        try { _debrid.Dispose(); } catch { }
        try { _updater.Dispose(); } catch { }
        try { _helper.Dispose(); } catch { }
    }
}
