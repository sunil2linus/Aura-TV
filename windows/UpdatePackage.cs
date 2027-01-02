using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace AuraTV;

/// <summary>A reason the user can read. Anything else that goes wrong is reported by its kind only.</summary>
internal sealed class UpdateException(string message) : Exception(message);

/// <summary>
/// What a release says about its Windows package: written by tools/windows-update-manifest.py after the final ZIP,
/// signed by the release job. Signing and rotation: windows/SIGNING.md.
/// </summary>
internal sealed record UpdateManifest(string Version, string Asset, long Size, string Sha256, int Files, long Expanded)
{
    public const string Type = "aura-tv-windows-update";
    public const long MaxPackage = 600L * 1024 * 1024, MaxExpanded = 1600L * 1024 * 1024;
    public const int MaxFiles = 5000, MaxManifest = 16 * 1024;

    public static string AssetName(string version) => $"aura-tv-windows-x64-{version}.zip";

    /// <summary>Reads the manifest and accepts it only for this platform and exactly the version asked for.</summary>
    public static UpdateManifest Parse(byte[] raw, string wanted, string running)
    {
        UpdateManifest m;
        string type, platform, arch;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var r = doc.RootElement;
            if (r.GetProperty("schema").GetInt32() != 1) throw new UpdateException("This update needs a newer updater. Install it by hand.");
            type = r.GetProperty("type").GetString() ?? "";
            platform = r.GetProperty("platform").GetString() ?? "";
            arch = r.GetProperty("arch").GetString() ?? "";
            m = new UpdateManifest(r.GetProperty("version").GetString() ?? "", r.GetProperty("asset").GetString() ?? "",
                r.GetProperty("size").GetInt64(), (r.GetProperty("sha256").GetString() ?? "").ToLowerInvariant(),
                r.GetProperty("files").GetInt32(), r.GetProperty("expanded").GetInt64());
        }
        catch (Exception e) when (e is not UpdateException) { throw new UpdateException("The update's description is damaged."); }

        if (type != Type || platform != "windows" || arch != "x64") throw new UpdateException("The update is for another kind of device.");
        if (m.Version != wanted || m.Asset != AssetName(wanted)) throw new UpdateException("The update's description is for another version.");
        if (!System.Version.TryParse(m.Version, out var v) || !System.Version.TryParse(running, out var have) || v <= have)
            throw new UpdateException("The update is not newer than this version.");
        if (m.Size is <= 0 or > MaxPackage || m.Expanded is <= 0 or > MaxExpanded || m.Files is <= 0 or > MaxFiles ||
            m.Sha256.Length != 64 || !m.Sha256.All(char.IsAsciiHexDigitLower))
            throw new UpdateException("The update's description is damaged.");
        return m;
    }
}

/// <summary>The public keys this version trusts (update-keys.json). Private keys never come near the repository.</summary>
internal sealed class UpdateKeys
{
    private readonly Dictionary<string, byte[]> _keys = [];

    public bool Any => _keys.Count > 0;

    public static UpdateKeys Pinned()
    {
        using var s = typeof(UpdateKeys).Assembly.GetManifestResourceStream("AuraTV.UpdateKeys.json")
            ?? throw new InvalidOperationException("update-keys.json is missing");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return Parse(m.ToArray());
    }

    public static UpdateKeys Parse(byte[] json)
    {
        var all = new UpdateKeys();
        using var doc = JsonDocument.Parse(json);
        foreach (var k in doc.RootElement.GetProperty("keys").EnumerateArray())
        {
            byte[] spki = Convert.FromBase64String(k.GetProperty("spki").GetString()!);
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out int read);
            if (read != spki.Length || ec.KeySize != 256) throw new InvalidDataException("Update keys must be P-256");
            all._keys.Add(k.GetProperty("id").GetString()!, spki);
        }
        return all;
    }

    /// <summary>True when one of the signatures over these exact bytes is by a pinned key. ECDSA P-256 with SHA-256, DER.</summary>
    public bool Verify(byte[] manifest, byte[] signatures)
    {
        try
        {
            using var doc = JsonDocument.Parse(signatures);
            foreach (var s in doc.RootElement.GetProperty("signatures").EnumerateArray().Take(4))
            {
                if (!_keys.TryGetValue(s.GetProperty("key").GetString() ?? "", out var spki)) continue;
                using var ec = ECDsa.Create();
                ec.ImportSubjectPublicKeyInfo(spki, out _);
                if (ec.VerifyData(manifest, Convert.FromBase64String(s.GetProperty("sig").GetString() ?? ""),
                        HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return true;
            }
        }
        catch { }
        return false;
    }
}

/// <summary>Checks on the package itself: the file, its names and, once unpacked, what it really contains.</summary>
internal static class UpdatePackage
{
    private static readonly string[] Required = ["AuraTV.exe", "AuraTV.dll", "mpv-2.dll", "app/index.html", "app/version.json"];

    public static void CheckFile(string zip, UpdateManifest m)
    {
        using var f = File.OpenRead(zip);
        if (f.Length != m.Size) throw new UpdateException("The download is incomplete.");
        if (Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant() != m.Sha256)
            throw new UpdateException("The download does not match the release.");
    }

    /// <summary>The name inside the package folder, or an error for anything that could land elsewhere.</summary>
    public static string SafeName(string entry)
    {
        string name = entry.Replace('\\', '/');
        bool dir = name.EndsWith('/');
        if (dir) name = name[..^1];
        foreach (string part in name.Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || ":*?\"<>|".Contains(c)))
                throw new UpdateException("The package contains an unsafe name.");
        if (name.Split('/')[0].Equals(UpdateSwap.Folder, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("The package contains an unsafe name.");
        return dir ? name + "/" : name;
    }

    /// <summary>Unpacks into a new, empty folder. Nothing is written until every name and the total size are checked.</summary>
    public static void Extract(string zip, string stage, UpdateManifest m)
    {
        if (Directory.Exists(stage) || File.Exists(stage)) throw new IOException("staging folder already exists");
        ZipArchive archive;
        try { archive = ZipFile.OpenRead(zip); _ = archive.Entries.Count; }
        catch (InvalidDataException) { throw new UpdateException("The package is damaged."); }
        using (archive)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<(ZipArchiveEntry entry, string name)>();
            long total = 0;
            if (archive.Entries.Count > UpdateManifest.MaxFiles * 2) throw new UpdateException("The package has too many files.");
            foreach (var e in archive.Entries)
            {
                string name = SafeName(e.FullName);
                // a Unix link, or a Windows reparse point
                if (((e.ExternalAttributes >> 16) & 0xF000) == 0xA000 || (e.ExternalAttributes & 0x400) != 0)
                    throw new UpdateException("The package contains a link.");
                if (!seen.Add(name.TrimEnd('/'))) throw new UpdateException("The package contains the same file twice.");
                if (name.EndsWith('/')) continue;
                files.Add((e, name));
                total += e.Length;
            }
            if (files.Count != m.Files || total != m.Expanded) throw new UpdateException("The package does not match the release.");
            foreach (string need in Required)
                if (!files.Any(f => f.name.Equals(need, StringComparison.OrdinalIgnoreCase)))
                    throw new UpdateException("The package is incomplete.");

            string root = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(stage);
            byte[] buf = new byte[81920];
            foreach (var (e, name) in files)
            {
                string dest = Path.GetFullPath(Path.Combine(stage, name));
                if (!dest.StartsWith(root, StringComparison.Ordinal)) throw new UpdateException("The package contains an unsafe name.");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using var from = e.Open();
                using var to = new FileStream(dest, FileMode.CreateNew, FileAccess.Write);
                long wrote = 0;
                int n;
                try
                {
                    while ((n = from.Read(buf)) > 0)
                    {
                        // the sizes in a ZIP are only claims
                        if ((wrote += n) > e.Length) throw new UpdateException("The package is damaged.");
                        to.Write(buf, 0, n);
                    }
                }
                catch (InvalidDataException) { throw new UpdateException("The package is damaged."); }
                if (wrote != e.Length) throw new UpdateException("The package is damaged.");
            }
        }
    }

    /// <summary>The unpacked program is the version it says, and its web files are the ones its own list names.</summary>
    public static void CheckStaged(string stage, string version)
    {
        string native;
        try { native = AssemblyName.GetAssemblyName(Path.Combine(stage, "AuraTV.dll")).Version?.ToString(4) ?? ""; }
        catch (BadImageFormatException) { throw new UpdateException("The package is damaged."); }
        if (native != version) throw new UpdateException("The package contains another version.");
        try
        {
            string app = Path.Combine(stage, "app");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(app, "version.json")));
            if (!Version.TryParse(doc.RootElement.GetProperty("version").GetString(), out var web) || web < Version.Parse(version))
                throw new UpdateException("The package contains another version.");
            int count = 0;
            foreach (var h in doc.RootElement.GetProperty("hashes").EnumerateObject())
            {
                using var f = File.OpenRead(Path.Combine(app, SafeName(h.Name)));
                if (!Convert.ToHexString(SHA256.HashData(f)).Equals(h.Value.GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("The package is damaged.");
                count++;
            }
            if (count == 0) throw new UpdateException("The package is incomplete.");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new UpdateException("The package is incomplete.");
        }
    }
}
