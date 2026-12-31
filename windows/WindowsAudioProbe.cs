using System.IO;
using System.Runtime.InteropServices;

namespace AuraTV;

/// <summary>
/// Probes the active Windows Core Audio endpoint and Windows Spatial Audio state
/// (Dolby Atmos for Headphones, DTS Headphone:X, Windows Sonic) via native COM
/// without external NuGet dependencies, and provisions the managed OpenAL Soft
/// HRTF configuration for built-in 3D headphone virtualization.
/// </summary>
internal static class WindowsAudioProbe
{
    private const int ERender = 0;
    private const int EMultimedia = 1;
    private const uint ClsCtxAll = 0x17;
    private const uint StgmRead = 0x0;
    private const uint DeviceStateActive = 0x1;
    private const ushort VtLpwstr = 31;

    // AudioObjectType bitmask constants from SpatialAudioClient.h
    private const uint TopChannelsMask = 0x00003C00; // TopFrontL/R + TopBackL/R

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidSpatialAudioClient = new("BBF8E066-AAAA-49BE-9A4D-FD2A858EA27F");

    private static PropertyKey PkeyDeviceFriendlyName => new()
    {
        FmtId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        Pid = 14
    };

    internal sealed record AudioEndpointInfo(
        string DeviceId,
        string FriendlyName,
        bool SpatialActive,
        uint MaxDynamicObjects,
        uint StaticChannelMask,
        bool HasHeightChannels);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Ptr;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint clsCtx,
            IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object iface);

        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
    }

    [ComImport]
    [Guid("BBF8E066-AAAA-49BE-9A4D-FD2A858EA27F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpatialAudioClient
    {
        [PreserveSig] int GetStaticObjectPosition(uint type, out float x, out float y, out float z);
        [PreserveSig] int GetNativeStaticObjectTypeMask(out uint mask);
        [PreserveSig] int GetMaxDynamicObjectCount(out uint value);
    }

    /// <summary>
    /// Ensures Aura TV's managed OpenAL Soft HRTF config exists and points ALSOFT_CONF at it
    /// before libmpv / OpenAL initializes. Only affects the OpenAL (hrtf) audio mode; WASAPI
    /// modes ignore ALSOFT_CONF completely.
    /// </summary>
    public static string EnsureOpenAlHrtfConfig()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV");
        Directory.CreateDirectory(dir);
        string iniPath = Path.Combine(dir, "alsoft-hrtf.ini");
        const string iniContent =
            "# Managed by Aura TV for built-in 7.1 -> 3D binaural headphone HRTF mode\n" +
            "[general]\n" +
            "drivers = wasapi\n" +
            "channels = stereo\n" +
            "stereo-encoding = hrtf\n" +
            "cf_level = 0\n";
        try
        {
            if (!File.Exists(iniPath) || File.ReadAllText(iniPath) != iniContent)
                File.WriteAllText(iniPath, iniContent);
            Environment.SetEnvironmentVariable("ALSOFT_CONF", iniPath);
        }
        catch { }
        return iniPath;
    }

    /// <summary>
    /// Probes the active Windows render endpoint (or the specific WASAPI device selected in mpv)
    /// and checks whether Windows Spatial Sound (Dolby Atmos for Headphones / DTS:X / Sonic) is active.
    /// </summary>
    public static AudioEndpointInfo Probe(string? mpvDeviceSpec = null)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            Type? comType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (comType == null) return Empty();
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(comType);
            if (enumerator == null) return Empty();

            device = ResolveDevice(enumerator, mpvDeviceSpec);
            if (device == null) return Empty();

            string devId = "";
            try { device.GetId(out devId); } catch { }
            string friendly = ReadFriendlyName(device);

            bool spatialActive = false;
            uint maxDynamic = 0;
            uint staticMask = 0;
            object? spatialObj = null;
            try
            {
                Guid iid = IidSpatialAudioClient;
                int hr = device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out spatialObj);
                if (hr >= 0 && spatialObj is ISpatialAudioClient spatial)
                {
                    if (spatial.GetMaxDynamicObjectCount(out uint dyn) >= 0)
                        maxDynamic = dyn;
                    if (spatial.GetNativeStaticObjectTypeMask(out uint mask) >= 0)
                        staticMask = mask;
                    spatialActive = maxDynamic > 0 || (staticMask & TopChannelsMask) != 0;
                }
            }
            catch { }
            finally
            {
                if (spatialObj != null && Marshal.IsComObject(spatialObj))
                    try { Marshal.ReleaseComObject(spatialObj); } catch { }
            }

            return new AudioEndpointInfo(
                devId ?? "",
                friendly,
                spatialActive,
                maxDynamic,
                staticMask,
                (staticMask & TopChannelsMask) != 0);
        }
        catch
        {
            return Empty();
        }
        finally
        {
            if (device != null && Marshal.IsComObject(device))
                try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null && Marshal.IsComObject(enumerator))
                try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private static AudioEndpointInfo Empty() => new("", "Windows Default", false, 0, 0, false);

    private static IMMDevice? ResolveDevice(IMMDeviceEnumerator enumerator, string? mpvDeviceSpec)
    {
        if (!string.IsNullOrWhiteSpace(mpvDeviceSpec)
            && mpvDeviceSpec.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase))
        {
            string targetGuid = mpvDeviceSpec["wasapi/".Length..].Trim();
            if (!string.IsNullOrEmpty(targetGuid))
            {
                IMMDeviceCollection? col = null;
                try
                {
                    if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out col) >= 0 && col != null)
                    {
                        if (col.GetCount(out uint count) >= 0)
                        {
                            for (uint i = 0; i < count; i++)
                            {
                                if (col.Item(i, out IMMDevice item) >= 0 && item != null)
                                {
                                    string id = "";
                                    try { item.GetId(out id); } catch { }
                                    if (!string.IsNullOrEmpty(id)
                                        && id.EndsWith(targetGuid, StringComparison.OrdinalIgnoreCase))
                                    {
                                        return item;
                                    }
                                    if (Marshal.IsComObject(item))
                                        try { Marshal.ReleaseComObject(item); } catch { }
                                }
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (col != null && Marshal.IsComObject(col))
                        try { Marshal.ReleaseComObject(col); } catch { }
                }
            }
        }

        if (enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out IMMDevice def) >= 0)
            return def;
        return null;
    }

    private static string ReadFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(StgmRead, out store) < 0 || store == null)
                return "Windows Default";
            PropertyKey key = PkeyDeviceFriendlyName;
            PropVariant pv = default;
            try
            {
                if (store.GetValue(ref key, out pv) >= 0 && pv.Vt == VtLpwstr && pv.Ptr != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.Ptr) ?? "Windows Default";
            }
            finally
            {
                try { PropVariantClear(ref pv); } catch { }
            }
        }
        catch { }
        finally
        {
            if (store != null && Marshal.IsComObject(store))
                try { Marshal.ReleaseComObject(store); } catch { }
        }
        return "Windows Default";
    }
}
