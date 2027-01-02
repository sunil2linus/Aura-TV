using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AuraTV;

/// <summary>
/// Replaces the program's files so that it can always be undone. Everything lives in ".aura-update" inside the
/// program's folder, on the same disk, so the swap itself is only renames (Windows allows those on loaded files):
///   new/     the files that differ, copied there while the app still runs (a full disk or a protected folder shows then)
///   old/     the files they replaced, kept until the new version has started properly
///   journal  what was planned and how far it got
/// Accounts and settings are in %LOCALAPPDATA%\AuraTV and are never touched.
/// </summary>
internal static class UpdateSwap
{
    public const string Folder = ".aura-update";
    /// <summary>A new version that started this often without its page ever coming up is undone.</summary>
    public const int MaxLaunches = 3;

    internal sealed record Item(string Path, bool Had);
    internal sealed record Journal(string Phase, string From, string Version, List<Item> Files, int Launches, string Reason);

    private static string Dir(string target) => Path.Combine(target, Folder);
    private static string JournalPath(string target) => Path.Combine(Dir(target), "journal.json");
    private static string New(string target, string rel) => Path.Combine(Dir(target), "new", rel);
    private static string Old(string target, string rel) => Path.Combine(Dir(target), "old", rel);

    public static Journal? Read(string target)
    {
        try { return JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(JournalPath(target))); }
        catch { return null; }
    }

    private static void Write(string target, Journal j)
    {
        string tmp = JournalPath(target) + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            f.Write(JsonSerializer.SerializeToUtf8Bytes(j));
            f.Flush(true);
        }
        File.Move(tmp, JournalPath(target), true);
    }

    /// <summary>Can this folder be written to, without asking for more rights?</summary>
    public static bool Writable(string target)
    {
        try
        {
            Directory.CreateDirectory(Dir(target));
            string probe = Path.Combine(Dir(target), "probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>Copies what changed next to the program. The program itself is not touched yet.</summary>
    public static void Prepare(string target, string stage, string from, string version)
    {
        Clean(target);
        Directory.CreateDirectory(Dir(target));
        var files = new List<Item>();
        foreach (string file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(stage, file);
            string current = Path.Combine(target, rel);
            bool had = File.Exists(current);
            if (had && Same(file, current)) continue;
            string next = New(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(next)!);
            File.Copy(file, next);
            if (!Same(file, next)) throw new IOException("copy differs");
            files.Add(new Item(rel, had));
        }
        // The program itself goes last: until then the old one still starts, and undoes a swap that was cut short.
        files = [.. files.OrderBy(f => f.Path.StartsWith("AuraTV.", StringComparison.OrdinalIgnoreCase) ? 1 : 0)];
        Write(target, new Journal("prepared", from, version, files, 0, ""));
    }

    /// <summary>Renames the old files away and the new ones in. Puts everything back if one of them will not move.</summary>
    public static bool Swap(string target, Action<int>? beforeEach = null)
    {
        using var hold = Hold(target);
        var j = Read(target);
        if (j is not { Phase: "prepared" }) return false;
        try
        {
            Write(target, j with { Phase = "swapping" });
            int n = 0;
            foreach (var f in j.Files)
            {
                beforeEach?.Invoke(n++);
                string current = Path.Combine(target, f.Path);
                if (f.Had) Move(current, Old(target, f.Path));
                beforeEach?.Invoke(n++);
                Move(New(target, f.Path), current);
            }
            Write(target, j with { Phase = "swapped" });
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Rollback(target, "files");
            return false;
        }
    }

    /// <summary>Puts the previous version back. Safe to run again if it is itself cut short.</summary>
    public static bool Rollback(string target, string reason)
    {
        var j = Read(target);
        if (j is not { Phase: "swapping" or "swapped" }) return false;
        // "swapping" again: a start after a power cut in the middle of this carries on from here
        Write(target, j with { Phase = "swapping", Reason = reason });
        foreach (var f in Enumerable.Reverse(j.Files))
        {
            string current = Path.Combine(target, f.Path), old = Old(target, f.Path);
            bool restore = f.Had ? File.Exists(old) : !File.Exists(New(target, f.Path));
            if (!restore) continue;
            // moved, not deleted: a file that is in use can be renamed but not deleted
            if (File.Exists(current)) Move(current, Path.Combine(Dir(target), "undone", Guid.NewGuid().ToString("N")));
            if (f.Had) Move(old, current);
        }
        Write(target, j with { Phase = "undone", Reason = reason });
        return true;
    }

    /// <summary>First thing at every start. True when the files were put back and the program must start again.</summary>
    public static bool Recover(string target)
    {
        if (!Directory.Exists(Dir(target))) return false;
        // Started by hand while the swap is still running: wait for it
        using (Hold(target)) { }
        var j = Read(target);
        switch (j?.Phase)
        {
            case null when File.Exists(JournalPath(target)):
                return false;   // unreadable: keep whatever is there
            case null:
            case "confirmed":
            case "prepared":
                Clean(target);
                return false;
            case "swapping":
                return Rollback(target, j.Reason.Length > 0 ? j.Reason : "interrupted");
            case "swapped":
                if (j.Launches >= MaxLaunches) return Rollback(target, "start");
                Write(target, j with { Launches = j.Launches + 1 });
                return false;
            default:
                return false;
        }
    }

    /// <summary>The new version's page is up: its predecessor is no longer needed.</summary>
    public static void Confirm(string target)
    {
        var j = Read(target);
        if (j is not { Phase: "swapped" }) return;
        Write(target, j with { Phase = "confirmed" });
    }

    /// <summary>An update that was undone, told once: its version and why.</summary>
    public static (string Version, string Reason)? TakeUndone(string target)
    {
        var j = Read(target);
        if (j is not { Phase: "undone" }) return null;
        Clean(target);
        return (j.Version, j.Reason);
    }

    private static void Clean(string target)
    {
        var j = Read(target);
        // Never throw away the only copy of the previous version
        if (j is { Phase: "swapping" or "swapped" } || j is null && File.Exists(JournalPath(target))) throw new IOException("an update is not finished");
        // The journal goes last, so a clean-up that could not finish is not taken for something else
        foreach (string part in new[] { "new", "old", "undone" })
        {
            string p = Path.Combine(Dir(target), part);
            try { if (Directory.Exists(p)) Directory.Delete(p, true); }
            catch (Exception e) when (j is not null && e is IOException or UnauthorizedAccessException) { return; }
        }
        try { if (Directory.Exists(Dir(target))) Directory.Delete(Dir(target), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream? Hold(string target)
    {
        for (int i = 0; i < 60; i++)
        {
            try { return new FileStream(Path.Combine(Dir(target), "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
        return null;
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        for (int i = 0; ; i++)
        {
            try { File.Move(from, to); return; }
            // the page's browser processes and virus scanners let go a moment later
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < Retries && File.Exists(from) && !File.Exists(to))
            {
                Thread.Sleep(RetryMs);
            }
        }
    }

    internal static int Retries = 20, RetryMs = 250;

    private static bool Same(string a, string b)
    {
        using var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return x.Length == y.Length && SHA256.HashData(x).AsSpan().SequenceEqual(SHA256.HashData(y));
    }
}
