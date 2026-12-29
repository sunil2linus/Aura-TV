using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AuraTV;

/// <summary>
/// Seamless in-app updater for Aura TV Windows (portable x64 zip).
/// Mirrors Android's downloadAndInstallApk contract (window.__aplUpdateState) so clicking Update
/// inside Settings or the Update prompt downloads aura-tv-windows-x64.zip with a live progress bar,
/// verifies contents safely (anti-Zip-Slip), swaps files after exit, and relaunches AuraTV.exe.
/// </summary>
internal sealed class WindowsUpdater : IDisposable
{
    private readonly Action<string> _emitStateJson;
    private readonly Action _requestExit;
    private readonly Action<string, string>? _log;
    private readonly HttpClient _http;
    private readonly object _lock = new();

    private bool _busy;
    private string _stagedDir = "";
    private string _readyVersion = "";

    public WindowsUpdater(Action<string> emitStateJson, Action requestExit, Action<string, string>? log = null)
    {
        _emitStateJson = emitStateJson;
        _requestExit = requestExit;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraTV/1.5 (Windows)");
    }

    public string ReadyVersion { get { lock (_lock) return _readyVersion; } }

    internal static bool IsAllowedUpdateUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host.ToLowerInvariant();
        if (host == "github.com")
            return uri.AbsolutePath.StartsWith("/sunil2linus/Aura-TV/", StringComparison.OrdinalIgnoreCase);
        return host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    internal static bool ValidateArchive(string zipPath, out string error)
    {
        error = "";
        if (!File.Exists(zipPath)) { error = "Update file missing"; return false; }
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            bool hasExe = false;
            bool hasIndex = false;
            string probeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "aura-zip-check")) + Path.DirectorySeparatorChar;
            foreach (var entry in archive.Entries)
            {
                string norm = entry.FullName.Replace('\\', '/');
                if (norm.StartsWith('/') || norm.Contains("..")) { error = "Unsafe archive path"; return false; }
                string dest = Path.GetFullPath(Path.Combine(probeRoot, norm));
                if (!dest.StartsWith(probeRoot, StringComparison.OrdinalIgnoreCase)) { error = "Unsafe archive traversal"; return false; }
                if (norm.Equals("AuraTV.exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
                if (norm.Equals("app/index.html", StringComparison.OrdinalIgnoreCase)) hasIndex = true;
            }
            if (!hasExe) { error = "Package missing AuraTV.exe"; return false; }
            if (!hasIndex) { error = "Package missing app/index.html"; return false; }
            return true;
        }
        catch (Exception ex)
        {
            error = "Corrupt update archive: " + ex.Message;
            return false;
        }
    }

    public void StartDownloadAndInstall(string url)
    {
        lock (_lock)
        {
            if (_busy) return;
            _busy = true;
        }
        _ = Task.Run(() => RunUpdateAsync(url));
    }

    public void ReopenInstaller()
    {
        string staged;
        lock (_lock)
        {
            if (_busy || string.IsNullOrEmpty(_stagedDir) || !Directory.Exists(_stagedDir)) return;
            staged = _stagedDir;
        }
        try
        {
            LaunchSwapHelper(staged);
            Emit("installing", 100, 0, 0, "");
            _requestExit();
        }
        catch (Exception ex)
        {
            Emit("error", 0, 0, 0, ex.Message);
        }
    }

    private async Task RunUpdateAsync(string url)
    {
        try
        {
            if (!IsAllowedUpdateUrl(url))
                throw new InvalidOperationException("Blocked untrusted update URL");

            string updateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV", "update");
            Directory.CreateDirectory(updateDir);
            string zipPath = Path.Combine(updateDir, "aura-tv-windows-x64.zip");
            string stageDir = Path.Combine(updateDir, "staged");

            Emit("downloading", 0, 0, 0, "");
            _log?.Invoke("UPDATE", "downloading " + url);

            using (var res = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                if (!res.IsSuccessStatusCode)
                    throw new IOException($"Download HTTP {(int)res.StatusCode}");
                long total = res.Content.Headers.ContentLength ?? 0L;
                await using var net = await res.Content.ReadAsStreamAsync();
                await using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                byte[] buf = new byte[65536];
                long loaded = 0;
                long lastEmit = 0;
                int n;
                while ((n = await net.ReadAsync(buf)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n));
                    loaded += n;
                    long now = Environment.TickCount64;
                    if (now - lastEmit >= 150)
                    {
                        lastEmit = now;
                        int pct = total > 0 ? (int)Math.Clamp(loaded * 95L / total, 0, 95) : 0;
                        Emit("downloading", pct, loaded, total, "");
                    }
                }
                Emit("downloading", 96, loaded, total, "");
            }

            if (!ValidateArchive(zipPath, out string valErr))
                throw new InvalidDataException(valErr);

            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            Directory.CreateDirectory(stageDir);
            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
            try { File.Delete(zipPath); } catch { }

            string ver = ReadStagedVersion(stageDir);
            lock (_lock)
            {
                _stagedDir = stageDir;
                _readyVersion = ver;
            }

            Emit("installing", 100, 0, 0, "");
            _log?.Invoke("UPDATE", $"staged v{ver}, launching swap helper");
            LaunchSwapHelper(stageDir);
            _requestExit();
        }
        catch (Exception ex)
        {
            _log?.Invoke("UPDATE", "failed: " + ex.Message);
            Emit("error", 0, 0, 0, ex.Message);
        }
        finally
        {
            lock (_lock) _busy = false;
        }
    }

    private static string ReadStagedVersion(string stageDir)
    {
        try
        {
            string vFile = Path.Combine(stageDir, "app", "fork-version.txt");
            if (File.Exists(vFile)) return "1.5.0." + File.ReadAllText(vFile).Trim();
        }
        catch { }
        return "latest";
    }

    private static void LaunchSwapHelper(string stageDir)
    {
        string targetDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        string exePath = Path.Combine(targetDir, "AuraTV.exe");
        int pid = Environment.ProcessId;
        string scriptPath = Path.Combine(Path.GetDirectoryName(stageDir)!, "apply-update.ps1");

        // Wait cleanly for current AuraTV.exe PID to exit, copy staged files over targetDir, relaunch, and clean up.
        string ps = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            $pidToWait = {{pid}}
            for ($i = 0; $i -lt 40; $i++) {
                if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 500
            }
            Start-Sleep -Milliseconds 300
            $src = '{{stageDir.Replace("'", "''")}}'
            $dst = '{{targetDir.Replace("'", "''")}}'
            Get-ChildItem -Path $src -Force | ForEach-Object {
                Copy-Item -Path $_.FullName -Destination $dst -Recurse -Force
            }
            if (Test-Path '{{exePath.Replace("'", "''")}}') {
                Start-Process -FilePath '{{exePath.Replace("'", "''")}}' -WorkingDirectory $dst
            }
            Remove-Item -Path $src -Recurse -Force
            Remove-Item -Path $MyInvocation.MyCommand.Path -Force
            """;
        File.WriteAllText(scriptPath, ps, Encoding.UTF8);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private void Emit(string state, int pct, long loaded, long total, string error)
    {
        string json = JsonSerializer.Serialize(new { state, pct, loaded, total, error });
        _emitStateJson(json);
    }

    public void Dispose()
    {
        try { _http.Dispose(); } catch { }
    }
}
