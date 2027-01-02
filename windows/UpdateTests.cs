using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AuraTV;

/// <summary>
/// The Windows updater against a made-up release, with keys made for the test. Needs no Windows, so it runs both in
/// --self-test and in tools/qa/windows/portable.
/// </summary>
internal static class UpdateTests
{
    private const string Running = "1.5.0.195", Wanted = "1.5.0.196";
    private static Action<bool, string> _assert = null!;
    private static string _root = "";

    public static void Run(Action<bool, string> assert)
    {
        _assert = assert;
        _root = Path.Combine(Path.GetTempPath(), "aura-update-test-" + Guid.NewGuid().ToString("N"));
        var (retries, wait, free) = (UpdateSwap.Retries, UpdateSwap.RetryMs, WindowsUpdater.FreeSpace);
        (UpdateSwap.Retries, UpdateSwap.RetryMs) = (1, 1);
        try
        {
            UpdateKeys.Pinned();   // the keys in this build can be read
            Addresses();
            Releases();
            Swaps();
        }
        finally
        {
            (UpdateSwap.Retries, UpdateSwap.RetryMs, WindowsUpdater.FreeSpace) = (retries, wait, free);
            try { Directory.Delete(_root, true); } catch { }
        }
    }

    private static void Addresses()
    {
        const string ok = "https://github.com/sunil2linus/Aura-TV/releases/download/aura-tv-windows-latest/a.zip";
        _assert(WindowsUpdater.IsAllowedUpdateUrl(ok), "the project's release address");
        foreach (string bad in new[] { ok.Replace("https", "http"), ok.Replace("sunil2linus/", "someone/"), ok.Replace("github.com", "github.com.example.com"),
                     ok.Replace("https://", "https://user@"), ok.Replace("github.com", "github.com:8443"), "https://example.com/a.zip", "", "file:///a.zip" })
            _assert(!WindowsUpdater.IsAllowedUpdateUrl(bad), "refused address " + bad);
    }

    // ---- A release ----

    private sealed class Release
    {
        public ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public ECDsa? SignWith;
        public Dictionary<string, byte[]> Files = new()
        {
            ["AuraTV.exe"] = Encoding.UTF8.GetBytes("new exe"), ["AuraTV.dll"] = Dll(Wanted), ["mpv-2.dll"] = Encoding.UTF8.GetBytes("same mpv"),
            ["app/index.html"] = Encoding.UTF8.GetBytes("new page"), ["app/js/new.js"] = Encoding.UTF8.GetBytes("added")
        };
        public string WebVersion = Wanted;
        public Action<ZipArchive>? More;
        public Func<byte[], byte[]>? ChangeZip, ChangeManifest;
        public Action<JsonObject>? Describe;
        public bool Published = true, Signed = true, Playing, OlderPage;
        public string Ask = Wanted, KeyId = "test";
        public string Target = "";

        public UpdateKeys Keys(bool none) => UpdateKeys.Parse(Encoding.UTF8.GetBytes(none ? "{\"keys\":[]}"
            : $"{{\"keys\":[{{\"id\":\"test\",\"spki\":\"{Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo())}\"}}]}}"));
    }

    private sealed class Net(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> Asked = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken c)
        {
            string name = q.RequestUri!.Segments[^1];
            lock (Asked) Asked.Add(name);
            var res = files.TryGetValue(name, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) } : new HttpResponseMessage(HttpStatusCode.NotFound);
            res.RequestMessage = q;
            return Task.FromResult(res);
        }
    }

    private sealed record Outcome(string State, string Error, string Reason, string Saved, bool Exit, string Target, WindowsUpdater Updater, Net Net, int LeftInWork);

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static Outcome Get(Release r, bool noKeys = false)
    {
        var all = new Dictionary<string, byte[]>(r.Files);
        if (!all.ContainsKey("app/version.json"))
            all["app/version.json"] = JsonSerializer.SerializeToUtf8Bytes(new { version = r.WebVersion, hashes = new Dictionary<string, string> { ["js/new.js"] = Hex(Encoding.UTF8.GetBytes("added")) } });
        using var mem = new MemoryStream();
        using (var z = new ZipArchive(mem, ZipArchiveMode.Create, true))
        {
            foreach (var (name, body) in all) Put(z, name, body);
            r.More?.Invoke(z);
        }
        byte[] zip = mem.ToArray();
        int files; long expanded;
        using (var z = new ZipArchive(new MemoryStream(zip))) (files, expanded) = (z.Entries.Count(e => !e.FullName.EndsWith('/')), z.Entries.Sum(e => e.Length));
        var d = new JsonObject
        {
            ["schema"] = 1, ["type"] = UpdateManifest.Type, ["platform"] = "windows", ["arch"] = "x64", ["version"] = Wanted,
            ["asset"] = UpdateManifest.AssetName(Wanted), ["size"] = zip.Length, ["sha256"] = Hex(zip), ["files"] = files, ["expanded"] = expanded
        };
        r.Describe?.Invoke(d);
        byte[] manifest = Encoding.UTF8.GetBytes(d.ToJsonString());
        byte[] sig = JsonSerializer.SerializeToUtf8Bytes(new { signatures = new[] { new { key = r.KeyId, sig = Convert.ToBase64String((r.SignWith ?? r.Key).SignData(manifest, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) } } });
        string stem = "aura-tv-windows-x64-" + r.Ask;
        var served = new Dictionary<string, byte[]>
        {
            [stem + ".json"] = r.ChangeManifest?.Invoke(manifest) ?? manifest,
            [UpdateManifest.AssetName(Wanted)] = r.ChangeZip?.Invoke(zip) ?? zip,
            ["version.json"] = Encoding.UTF8.GetBytes($"{{\"platforms\":{{\"windows\":{{\"package\":\"{r.Ask}\"}}}}}}")
        };
        if (!r.Published) served.Remove(stem + ".json");
        if (r.Signed) served[stem + ".json.sig"] = sig;

        string home = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        string target = r.Target.Length > 0 ? r.Target : Installed(home);
        var places = new WindowsUpdater.Places(target, Path.Combine(home, "work"), Path.Combine(home, "downloads"));
        bool exit = false;
        var done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var net = new Net(served);
        var up = new WindowsUpdater(json =>
        {
            var o = JsonNode.Parse(json)!.AsObject();
            if ((string)o["state"]! is not ("downloading" or "checking")) done.TrySetResult(o);
        }, () => exit = true, null, () => r.Playing, Running, r.Keys(noKeys), places, net);
        if (r.OlderPage) up.StartFromOlderPage(); else up.Start(r.Ask);
        if (!done.Task.Wait(20000)) throw new Exception("FAIL: the updater said nothing");
        for (int i = 0; i < 200 && Directory.Exists(places.Work); i++) Thread.Sleep(10);
        var end = done.Task.Result;
        return new Outcome((string)end["state"]!, (string)end["error"]!, (string)end["reason"]!, (string)end["path"]!, exit, target, up, net,
            Directory.Exists(places.Work) ? 1 : 0);
    }

    private static void Put(ZipArchive z, string name, byte[] body, int attributes = 0)
    {
        var e = z.CreateEntry(name);
        if (attributes != 0) e.ExternalAttributes = attributes;
        using var s = e.Open();
        s.Write(body);
    }

    private static string Installed(string home)
    {
        string t = Path.Combine(home, "Aura TV");
        Directory.CreateDirectory(Path.Combine(t, "app"));
        foreach (var (n, c) in Before) File.WriteAllText(Path.Combine(t, n), c);
        return t;
    }

    private static readonly Dictionary<string, string> Before = new()
    {
        ["AuraTV.exe"] = "old exe", ["AuraTV.dll"] = "old dll", ["mpv-2.dll"] = "same mpv", ["app/index.html"] = "old page", ["mine.txt"] = "the user's own file"
    };

    private static bool IsOld(string t) => Before.All(f => File.Exists(Path.Combine(t, f.Key)) && File.ReadAllText(Path.Combine(t, f.Key)) == f.Value)
        && !File.Exists(Path.Combine(t, "app", "js", "new.js"));
    private static bool IsNew(string t) => File.ReadAllText(Path.Combine(t, "AuraTV.exe")) == "new exe" && File.ReadAllText(Path.Combine(t, "app", "index.html")) == "new page"
        && File.ReadAllText(Path.Combine(t, "app", "js", "new.js")) == "added" && File.ReadAllText(Path.Combine(t, "mine.txt")) == Before["mine.txt"];

    /// <summary>A real, empty assembly with this version.</summary>
    private static byte[] Dll(string version)
    {
        var md = new MetadataBuilder();
        md.AddModule(0, md.GetOrAddString("AuraTV.dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
        md.AddAssembly(md.GetOrAddString("AuraTV"), Version.Parse(version), default, default, default, AssemblyHashAlgorithm.Sha1);
        md.AddTypeDefinition(default, default, md.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(md), new BlobBuilder());
        var blob = new BlobBuilder();
        pe.Serialize(blob);
        return blob.ToArray();
    }

    private static void Releases()
    {
        var good = Get(new Release());
        _assert(good.State == "installing" && good.Exit && good.Updater.SwapRequested, "a signed release is installed: " + good.State + " " + good.Error);
        _assert(IsOld(good.Target), "nothing is replaced while the app runs");
        _assert(good.LeftInWork == 0, "the download is cleaned up");
        _assert(UpdateSwap.Swap(good.Target) && IsNew(good.Target), "the swap puts the new version in place");

        var hand = Get(new Release { Signed = false }, noKeys: true);
        _assert(hand.State == "manual" && hand.Reason == "unsigned" && !hand.Exit && !hand.Updater.SwapRequested, "no pinned key: never replaced by itself");
        _assert(File.Exists(hand.Saved) && hand.Updater.SavedPackage == hand.Saved && IsOld(hand.Target) && !Directory.Exists(Path.Combine(hand.Target, UpdateSwap.Folder)), "the checked ZIP is in Downloads");
        _assert(!Get(new Release { Signed = true }, noKeys: true).Exit, "a signature without a pinned key proves nothing");

        string locked = Installed(Path.Combine(_root, "protected"));
        File.WriteAllText(Path.Combine(locked, UpdateSwap.Folder), "");   // the folder cannot be made, as in Program Files
        var prot = Get(new Release { Target = locked });
        _assert(prot.State == "manual" && prot.Reason == "protected" && !prot.Exit && IsOld(locked), "a protected folder is found out before the player closes");

        var film = Get(new Release { Playing = true });
        _assert(film.State == "ready" && !film.Exit && film.Updater.ReadyVersion == Wanted, "a film that is playing is not interrupted");
        film.Updater.Restart();
        _assert(film.Updater.SwapRequested, "restarted when asked");

        var older = Get(new Release { OlderPage = true });
        _assert(older.State == "installing", "an older page after a web rollback");
        older = Get(new Release { OlderPage = true, Signed = false }, noKeys: true);
        _assert(older.State == "error" && older.Error.Contains("Downloads", StringComparison.OrdinalIgnoreCase) && !older.Exit, "an older page is told where the checked ZIP is");

        void Refused(string what, Release r, string error, bool noKeys = false)
        {
            var o = Get(r, noKeys);
            _assert(o.State == "error" && !o.Exit && !o.Updater.SwapRequested && o.Updater.ReadyVersion == "" && o.Updater.SavedPackage == "", what + ": refused, was " + o.State);
            _assert(o.Error.Contains(error), what + ": said \"" + o.Error + "\"");
            _assert(IsOld(o.Target) && UpdateSwap.Read(o.Target) is null && o.LeftInWork == 0, what + ": the installation is as it was");
        }
        static Release With(string name, byte[] body) { var r = new Release(); r.Files[name] = body; return r; }
        static Release Without(string name) { var r = new Release(); r.Files.Remove(name); return r; }
        static Release Extra(string name, int attributes = 0) => new() { More = z => Put(z, name, [1], attributes) };

        Refused("missing signature", new Release { Signed = false }, "not signed");
        Refused("changed description", new Release { ChangeManifest = m => [.. m, (byte)' '] }, "signature");
        Refused("unknown key", new Release { KeyId = "other" }, "signature");
        Refused("another key under a known name", new Release { SignWith = ECDsa.Create(ECCurve.NamedCurves.nistP256) }, "signature");
        Refused("a description of another version under this name", new Release { Ask = "1.5.0.197" }, "another version");
        Refused("not published", new Release { Published = false }, "not published");
        Refused("odd version", new Release { Ask = "../evil" }, "damaged");
        foreach (bool noKeys in new[] { false, true })
        {
            Refused("wrong processor", new Release { Describe = d => d["arch"] = "arm64" }, "another kind", noKeys);
            Refused("wrong platform", new Release { Describe = d => d["platform"] = "android" }, "another kind", noKeys);
            Refused("another document", new Release { Describe = d => d["type"] = "x" }, "another kind", noKeys);
            Refused("stale description", new Release { Describe = d => d["version"] = "1.5.0.194" }, "another version", noKeys);
            Refused("other file", new Release { Describe = d => d["asset"] = "aura-tv-windows-x64.zip" }, "another version", noKeys);
            Refused("newer format", new Release { Describe = d => d["schema"] = 2 }, "newer updater", noKeys);
            Refused("changed package", new Release { ChangeZip = z => { z = [.. z]; z[z.Length / 2] ^= 1; return z; } }, "does not match", noKeys);
            Refused("cut-off package", new Release { ChangeZip = z => z[..^10] }, "incomplete", noKeys);
            Refused("longer package", new Release { ChangeZip = z => [.. z, 0] }, "does not match", noKeys);
        }
        Refused("unreadable description", new Release { ChangeManifest = _ => "{"u8.ToArray() }, "damaged", noKeys: true);
        Refused("huge description", new Release { ChangeManifest = _ => new byte[UpdateManifest.MaxManifest + 1] }, "damaged", noKeys: true);
        Refused("huge package", new Release { Describe = d => d["size"] = UpdateManifest.MaxPackage + 1 }, "damaged");
        Refused("huge contents", new Release { Describe = d => d["expanded"] = UpdateManifest.MaxExpanded + 1 }, "damaged");
        Refused("more files than described", new Release { Describe = d => d["files"] = 3 }, "does not match");
        Refused("more data than described", new Release { Describe = d => d["expanded"] = 10 }, "does not match");
        foreach (string name in new[] { "../evil.dll", "/evil.dll", "a/../../evil.dll", "C:/evil.dll", "app\\..\\..\\evil.dll", "app/a.js:stream", "app/evil. ", "app//evil", ".aura-update/journal.json" })
            Refused("name " + name, Extra(name), "unsafe name");
        Refused("link", Extra("app/link", unchecked((int)0xA1FF0000)), "link");
        Refused("reparse point", Extra("app/link", 0x400), "link");
        Refused("same file twice", Extra("APP/Index.html"), "twice");
        foreach (string need in new[] { "AuraTV.exe", "AuraTV.dll", "mpv-2.dll", "app/index.html" }) Refused("no " + need, Without(need), "incomplete");
        Refused("another program version", With("AuraTV.dll", Dll(Running)), "another version");
        Refused("not a program", With("AuraTV.dll", [1, 2, 3]), "damaged");
        Refused("older web files", new Release { WebVersion = Running }, "another version");
        Refused("changed web file", With("app/js/new.js", "other"u8.ToArray()), "damaged");
        Refused("missing web file", Without("app/js/new.js"), "incomplete");
        Refused("no list of web files", With("app/version.json", "{\"version\":\"1.5.0.196\"}"u8.ToArray()), "incomplete");

        WindowsUpdater.FreeSpace = _ => 1000;
        Refused("full disk", new Release(), "disk space");
        WindowsUpdater.FreeSpace = _ => throw new IOException("a network folder");
        _assert(Get(new Release()).State == "installing", "unknown free space is no reason to refuse");

        // the version that runs, asked for again
        try { UpdateManifest.Parse(Encoding.UTF8.GetBytes($"{{\"schema\":1,\"type\":\"{UpdateManifest.Type}\",\"platform\":\"windows\",\"arch\":\"x64\",\"version\":\"{Running}\",\"asset\":\"{UpdateManifest.AssetName(Running)}\",\"size\":1,\"sha256\":\"{new string('0', 64)}\",\"files\":1,\"expanded\":1}}"), Running, Running); _assert(false, "same version"); }
        catch (UpdateException e) { _assert(e.Message.Contains("not newer"), "the same version is not installed again"); }
    }

    // ---- The swap ----

    private sealed class PowerCut : Exception;

    private static string Prepared()
    {
        string home = Path.Combine(_root, Guid.NewGuid().ToString("N")), t = Installed(home), stage = Path.Combine(home, "stage");
        foreach (var (n, c) in new Dictionary<string, string> { ["AuraTV.exe"] = "new exe", ["AuraTV.dll"] = "new dll", ["mpv-2.dll"] = "same mpv", ["app/index.html"] = "new page", ["app/js/new.js"] = "added" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(stage, n))!);
            File.WriteAllText(Path.Combine(stage, n), c);
        }
        UpdateSwap.Prepare(t, stage, Running, Wanted);
        return t;
    }

    private static bool Gone(string t) => !Directory.Exists(Path.Combine(t, UpdateSwap.Folder));

    private static void Swaps()
    {
        string t = Prepared();
        _assert(IsOld(t) && !UpdateSwap.Read(t)!.Files.Any(f => f.Path == "mpv-2.dll"), "prepared: nothing replaced, equal files left alone");
        _assert(UpdateSwap.Read(t)!.Files.TakeLast(2).All(f => f.Path.StartsWith("AuraTV.")), "the program goes last");
        _assert(!UpdateSwap.Recover(t) && IsOld(t) && Gone(t), "never swapped: forgotten at the next start");
        _assert(!UpdateSwap.Swap(t), "no swap without a plan");

        t = Prepared();
        _assert(UpdateSwap.Swap(t) && IsNew(t), "swapped");
        for (int i = 0; i < UpdateSwap.MaxLaunches; i++) _assert(!UpdateSwap.Recover(t) && IsNew(t), "start " + i);
        _assert(UpdateSwap.Recover(t) && IsOld(t), "a version that never comes up is undone");
        _assert(!UpdateSwap.Recover(t), "and started normally after that");
        _assert(UpdateSwap.TakeUndone(t) is { Version: Wanted, Reason: "start" } && UpdateSwap.TakeUndone(t) is null && Gone(t), "told once");

        t = Prepared();
        UpdateSwap.Swap(t);
        UpdateSwap.Recover(t);
        UpdateSwap.Confirm(t);
        _assert(!UpdateSwap.Rollback(t, "x") && IsNew(t), "a version that works is not undone");
        _assert(!UpdateSwap.Recover(t) && IsNew(t) && Gone(t), "its predecessor goes at the next start");

        int steps = UpdateSwap.Read(Prepared())!.Files.Count * 2;
        for (int cut = 0; cut < steps; cut++)
        {
            t = Prepared();
            try { UpdateSwap.Swap(t, n => { if (n == cut) throw new PowerCut(); }); } catch (PowerCut) { }
            _assert(UpdateSwap.Recover(t) && IsOld(t), "power cut at step " + cut);
            _assert(UpdateSwap.TakeUndone(t)?.Reason == "interrupted", "told about step " + cut);

            t = Prepared();
            _assert(!UpdateSwap.Swap(t, n => { if (n == cut) throw new IOException("in use"); }) && IsOld(t), "a file in use at step " + cut);
            _assert(UpdateSwap.TakeUndone(t)?.Reason == "files", "told about the file at step " + cut);
        }

        if (OperatingSystem.IsWindows())
        {
            t = Prepared();
            using (new FileStream(Path.Combine(t, "AuraTV.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
                _assert(!UpdateSwap.Swap(t), "a file really in use");
            _assert(IsOld(t), "everything is back after a file in use");
        }

        // The record of a swap is damaged: both versions are kept, nothing is thrown away
        t = Prepared();
        UpdateSwap.Swap(t);
        File.WriteAllText(Path.Combine(t, UpdateSwap.Folder, "journal.json"), "{");
        _assert(!UpdateSwap.Recover(t) && IsNew(t) && File.ReadAllText(Path.Combine(t, UpdateSwap.Folder, "old", "AuraTV.exe")) == "old exe", "a damaged record");
    }
}
