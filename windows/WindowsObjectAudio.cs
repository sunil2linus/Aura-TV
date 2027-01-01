using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AuraTV;

// Optional per-user renderer. Only the two pinned upstream archives can be
// installed. Neither the network nor the web UI supplies an executable path.
internal static class WindowsObjectAudio
{
    private const string EngineUrl = "https://github.com/mgth/Omniphony/releases/download/mpv-v0.8.0/libmpv-omniphony-v0.8.0-windows-x86_64.zip";
    private const string EngineSha = "A35DB5B3381B779F05CCC68D2B2D4767824C1F16596EE00B0385D555BEB442F7";
    private const string BridgeUrl = "https://github.com/harletty/harletty-bridge/releases/download/v0.10.0/harletty-bridge-v0.10.0-windows-x86_64.zip";
    private const string BridgeSha = "81F6A40FC6338C8ADC3BC11436FF151396775B3F290F4847B378D9F3017D2903";
    private const string ManifestSha = "02496CD1C9AD1BE0E531FD8559FB79238FBF60C2627AB686B6A82B523046B2B2";
    // BBC R&D Listening Room (ITU-R BS.1116, System G 4+9+0, Neumann KU100, CC BY-SA 4.0)
    private const string BrirUrl = "https://data.bbcarp.org.uk/bbcrd-brirs/sofa/bbcrdlr_systemG.sofa";
    private const string BrirSha = "8F71FB79FD7E3F23A2AAF026EC1273204E67106650CB582008BB31F2F5470B2A";
    private const string Config = "render:\n  binaural:\n    output_mode: binaural\n";
    private const string Decoder = "harletty_dolby_bridge.dll";
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "AuraTV", "ObjectAudio");
    private static readonly string Folder = Path.Combine(Root, "0.8.0-0.10.0");
    private static readonly string BrirDir = Path.Combine(Root, "Rooms");
    private static readonly string BrirFile = Path.Combine(BrirDir, "bbcrdlr_systemG.sofa");
    private static readonly string StageConfigPath = Path.Combine(Root, "binaural-stage.yaml");
    private static readonly string StageSidecarPath = Path.Combine(Root, "binaural-stage.live.yaml");
    private static readonly object Gate = new();
    private static int _busy, _brirBusy;
    private static volatile string? _failure, _brirFailure;
    private static string? _verifiedBrirSig;
    private static MpvNative? _engine;
    private static readonly string RendererPath = Path.Combine(Folder, "orender.dll");
    private static IntPtr _renderer;
    private static int _oscPort;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetOverlayEnabled(int enabled);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nuint RenderOverlay(uint width, uint height, IntPtr buffer, nuint capacity);

    // The renderer reports the required drawing size even with no output buffer.
    internal static bool OverlayIsHidden()
    {
        if (_renderer == IntPtr.Zero) return false;
        var render = Marshal.GetDelegateForFunctionPointer<RenderOverlay>(
            NativeLibrary.GetExport(_renderer, "orender_overlay_ass"));
        return render(1280, 720, IntPtr.Zero, 0) == 0;
    }

    private static string? _verifiedFiles;
    internal static string State
    {
        get
        {
            if (Volatile.Read(ref _busy) != 0) return "installing";
            lock (Gate)
            {
                if (_engine != null) return "ready";
                if (_failure != null) return _failure;
                if (!Directory.Exists(Folder)) return "available";
                try
                {
                    // Cache the UI check only. TryLoad always re-verifies before loading.
                    var files = new DirectoryInfo(Folder).GetFiles()
                        .OrderBy(f => f.Name, StringComparer.Ordinal)
                        .Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}");
                    string signature = string.Join("|", files);
                    if (_verifiedFiles != signature) Verify(Folder);
                    _verifiedFiles = signature;
                    return "ready";
                }
                catch { return "verification failed"; }
            }
        }
    }

    internal static MpvNative? TryLoad()
    {
        if (_engine != null) return _engine;
        if (State != "ready") return null;
        lock (Gate)
        {
            if (_engine != null) return _engine;
            try
            {
                Verify(Folder);
                // Keep the verified module loaded alongside libmpv. Its overlay
                // state belongs to the process and is shared across sessions.
                _renderer = NativeLibrary.Load(RendererPath, typeof(WindowsObjectAudio).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
                return _engine = new MpvNative(Path.Combine(Folder, "libmpv-2.dll"));
            }
            catch (Exception)
            {
                if (_renderer != IntPtr.Zero) NativeLibrary.Free(_renderer);
                _renderer = IntPtr.Zero;
                _failure = "unavailable";
                return null;
            }
        }
    }

    internal static int OscPort
    {
        get
        {
            lock (Gate)
            {
                if (_oscPort == 0) _oscPort = WindowsSoundstage.AllocateLoopbackPort();
                return _oscPort;
            }
        }
    }

    internal static string BrirState
    {
        get
        {
            if (Volatile.Read(ref _brirBusy) != 0) return "installing";
            lock (Gate)
            {
                if (_brirFailure != null) return _brirFailure;
                if (!File.Exists(BrirFile)) return "available";
                try
                {
                    var fi = new FileInfo(BrirFile);
                    string sig = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
                    if (_verifiedBrirSig != sig) VerifyBrir(BrirFile);
                    _verifiedBrirSig = sig;
                    return "ready";
                }
                catch { return "verification failed"; }
            }
        }
    }

    internal static string? BrirPath => BrirState == "ready" ? BrirFile.Replace('\\', '/') : null;

    internal static void VerifyBrir(string path)
    {
        if (!File.Exists(path) || Hash(path) != BrirSha)
            throw new InvalidDataException("Studio BRIR checksum failed");
    }

    internal static string WriteStageConfig(WindowsSoundstage.StageProfile profile)
    {
        string? brirPath = BrirPath;
        lock (Gate)
        {
            if (_oscPort == 0) _oscPort = WindowsSoundstage.AllocateLoopbackPort();
            string yaml = WindowsSoundstage.BuildYaml(profile, _oscPort, brirPath);
            try
            {
                Directory.CreateDirectory(Root);
                string tmp = StageConfigPath + ".tmp";
                File.WriteAllText(tmp, yaml, Encoding.UTF8);
                File.Move(tmp, StageConfigPath, overwrite: true);
                try { File.Delete(StageSidecarPath); } catch { }
                return StageConfigPath;
            }
            catch
            {
                try
                {
                    File.WriteAllText(StageConfigPath, yaml, Encoding.UTF8);
                    return StageConfigPath;
                }
                catch { return Path.Combine(Folder, "headphones.yaml"); }
            }
        }
    }

    internal static bool SendLiveStage(WindowsSoundstage.StageProfile profile)
    {
        int port;
        lock (Gate) port = _oscPort;
        return port > 0 && WindowsSoundstage.SendLiveOsc(port, profile, BrirPath);
    }

    internal static bool ApplyStage(WindowsSoundstage.StageProfile profile, bool sendLive)
    {
        WriteStageConfig(profile);
        return !sendLive || SendLiveStage(profile);
    }

    internal static void Configure(MpvNative api, IntPtr ctx, WindowsSoundstage.StageProfile profile)
    {
        void Option(string name, string value)
        {
            if (api.mpv_set_option_string(ctx, name, value) < 0)
                throw new InvalidOperationException("Unsupported object renderer option " + name);
        }
        // Disable only Omniphony's room, labels and trails before mpv starts.
        // Set the master flag explicitly so reopening a file cannot toggle it on.
        var setOverlay = Marshal.GetDelegateForFunctionPointer<SetOverlayEnabled>(
            NativeLibrary.GetExport(_renderer, "orender_overlay_set_enabled"));
        setOverlay(0);
        string cfgPath = WriteStageConfig(profile);
        Option("ad-orender-library", RendererPath);
        Option("ad-orender-config", cfgPath);
        Option("ad-orender-bridge-path", Path.Combine(Folder, Decoder));
        // ad-orender-osc=no defers to render.osc/osc_bind/osc_rx_port in binaural-stage.yaml
        // (loopback 127.0.0.1 on Aura TV's dedicated ephemeral port for live Soundstage updates).
        Option("ad-orender-osc", "no");
        Option("ad-orender-channel-mode", "host"); // Non-object tracks use mpv's native decoder.
        Option("ad", "orender");
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static void Verify(string directory)
    {
        var manifest = new StringBuilder();
        foreach (string file in Directory.GetFiles(directory, "*.dll").OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
            manifest.Append(Path.GetFileName(file)).Append(' ').Append(Hash(file)).Append('\n');
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString()))) != ManifestSha ||
            File.ReadAllText(Path.Combine(directory, "headphones.yaml")) != Config)
            throw new InvalidDataException("Unexpected object audio files");
    }

    private static async Task Download(HttpClient client, string url, string dest, long limit, int timeoutMinutes = 5)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != "https") throw new InvalidDataException();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(timeoutMinutes));
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        await using var file = File.Open(dest, FileMode.CreateNew);
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, deadline.Token)) > 0)
        {
            if (file.Length + count > limit) throw new InvalidDataException();
            await file.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
        }
    }

    internal static void Extract(string engineZip, string bridgeZip, string target)
    {
        if (Hash(engineZip) != EngineSha || Hash(bridgeZip) != BridgeSha)
            throw new InvalidDataException("Audio archive checksum failed");
        Directory.CreateDirectory(target);
        foreach (string file in new[] { engineZip, bridgeZip })
        {
            using var archive = ZipFile.OpenRead(file);
            foreach (var entry in archive.Entries)
            {
                string name = entry.Name;
                bool library = file == engineZip ? name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) : name == Decoder;
                if (name != entry.FullName || (!library && !name.StartsWith("LICENSE", StringComparison.Ordinal)
                    && !name.StartsWith("NOTICE", StringComparison.Ordinal) && name != "README.md")) continue;
                entry.ExtractToFile(Path.Combine(target, name));
            }
        }
        File.WriteAllText(Path.Combine(target, "headphones.yaml"), Config);
        Verify(target);
    }

    internal static void Install()
    {
        if (_engine != null || State == "ready" || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            string temp = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                using var client = new HttpClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("AuraTV-Windows");
                string engine = Path.Combine(temp, "engine.zip"), bridge = Path.Combine(temp, "bridge.zip");
                await Download(client, EngineUrl, engine, 65000000);
                await Download(client, BridgeUrl, bridge, 2300000);
                string stage = Path.Combine(temp, "pack");
                Extract(engine, bridge, stage);
                lock (Gate)
                {
                    if (_engine != null) return;
                    string previous = Path.Combine(temp, "previous");
                    if (Directory.Exists(Folder)) Directory.Move(Folder, previous);
                    try { Directory.Move(stage, Folder); }
                    catch
                    {
                        if (Directory.Exists(previous))
                        {
                            try { Directory.Move(previous, Folder); }
                            catch { temp = ""; } // Retain the recovery copy if rollback fails.
                        }
                        throw;
                    }
                    _verifiedFiles = null;
                    _failure = null;
                }
            }
            catch (InvalidDataException) { _failure = "verification failed"; }
            catch (Exception) { _failure = "download failed"; }
            finally
            {
                try { if (temp.Length > 0) Directory.Delete(temp, true); } catch { }
                Volatile.Write(ref _busy, 0);
            }
        });
    }

    internal static void InstallBrir()
    {
        if (BrirState == "ready" || Interlocked.CompareExchange(ref _brirBusy, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            string temp = Path.Combine(Root, "brir-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                Directory.CreateDirectory(BrirDir);
                using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("AuraTV-Windows");
                string staged = Path.Combine(temp, "bbcrdlr_systemG.sofa");
                await Download(client, BrirUrl, staged, 290_000_000, timeoutMinutes: 10);
                VerifyBrir(staged);
                lock (Gate)
                {
                    File.Move(staged, BrirFile, overwrite: true);
                    _verifiedBrirSig = null;
                    _brirFailure = null;
                }
            }
            catch (InvalidDataException) { _brirFailure = "verification failed"; }
            catch (Exception) { _brirFailure = "download failed"; }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
                Volatile.Write(ref _brirBusy, 0);
            }
        });
    }
}
