using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AuraTV;

/// <summary>DPAPI-backed encrypted key-value store for Windows (mirrors Android Keystore secureGet/secureSet).</summary>
internal sealed class SecureStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, string> _data = new();
    private bool _unreadable;

    public SecureStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV")) { }

    internal SecureStore(string dir)
    {
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "secure.dat");
        lock (_lock) Load();
    }

    private void Load()
    {
        _unreadable = false;
        try
        {
            if (!File.Exists(_path)) return;
            byte[] dec = ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser);
            _data = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(dec)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            _unreadable = true;       // not empty: nothing may be written over it unseen
        }
    }

    private bool Save(Dictionary<string, string> data)
    {
        string next = _path + ".new";
        try
        {
            byte[] enc = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(data), null, DataProtectionScope.CurrentUser);
            using (var f = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                f.Write(enc);
                f.Flush(true);
            }
            File.Move(next, _path, true);      // the old file or the new one, never half of one
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            try { File.Delete(next); } catch { }
            return false;
        }
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        lock (_lock)
        {
            if (_unreadable) Load();
            return _data.TryGetValue(key, out string? v) ? v : "";
        }
    }

    /// <summary>True only once it is on disk. Otherwise the previous value stays.</summary>
    public bool Set(string key, string? value)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (_lock)
        {
            if (_unreadable) Load();
            if (_unreadable)
            {
                // Still not readable: kept beside the new one, in case it is again
                try { File.Copy(_path, _path + ".unreadable", true); } catch { return false; }
            }
            var next = new Dictionary<string, string>(_data);
            if (string.IsNullOrEmpty(value)) next.Remove(key);
            else next[key] = value;
            if (!Save(next)) return false;
            _data = next;
            _unreadable = false;
            return true;
        }
    }
}
