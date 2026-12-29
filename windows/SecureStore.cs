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

    public SecureStore()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraTV");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "secure.dat");
        Load();
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_path)) return;
                byte[] enc = File.ReadAllBytes(_path);
                byte[] dec = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(dec));
                if (parsed != null) _data = parsed;
            }
            catch
            {
                _data = new Dictionary<string, string>();
            }
        }
    }

    private void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(_data);
            byte[] raw = Encoding.UTF8.GetBytes(json);
            byte[] enc = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_path, enc);
        }
        catch { }
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        lock (_lock) return _data.TryGetValue(key, out string? v) ? v : "";
    }

    public bool Set(string key, string? value)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (_lock)
        {
            if (string.IsNullOrEmpty(value)) _data.Remove(key);
            else _data[key] = value;
            Save();
            return true;
        }
    }
}
