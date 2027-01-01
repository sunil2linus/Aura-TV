using System.IO;
using System.Runtime.InteropServices;

namespace AuraTV;

/// <summary>
/// Probes the active Windows Core Audio endpoint and Windows Spatial Audio state
/// (Dolby Atmos for Headphones, DTS Headphone:X, Windows Sonic) via native COM
/// without external NuGet dependencies, and provisions the managed OpenAL Soft
/// HRTF configuration for built-in 3D headphone virtualization.
/// </summary>
internal static partial class WindowsAudioProbe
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
        bool HasHeightChannels, string SpatialFormat = "Unknown", uint FormFactor = 10, string Bitstreams = "");

    // Windows.Media.Audio.SpatialAudioDeviceConfiguration (Windows 10 1809+).
    // Both WinRT interfaces start with IInspectable after IUnknown. Use HSTRING
    // handles explicitly so older Windows installs need no WinRT projection.
    [ComImport, Guid("3EC37F7B-936D-4E04-9728-2827D9F758C4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpatialAudioDeviceConfigurationStatics
    {
        [PreserveSig] int GetIids(out uint count, out IntPtr iids);
        [PreserveSig] int GetRuntimeClassName(out IntPtr name);
        [PreserveSig] int GetTrustLevel(out int level);
        [PreserveSig] int GetForDeviceId(IntPtr id, out ISpatialAudioDeviceConfiguration config);
    }

    [ComImport, Guid("EE830034-61CF-5749-9DA4-10F0FE028199"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpatialAudioDeviceConfiguration
    {
        [PreserveSig] int GetIids(out uint count, out IntPtr iids);
        [PreserveSig] int GetRuntimeClassName(out IntPtr name);
        [PreserveSig] int GetTrustLevel(out int level);
        [PreserveSig] int GetDeviceId(out IntPtr id);
        [PreserveSig] int GetIsSpatialAudioSupported(out byte supported);
        [PreserveSig] int IsSpatialAudioFormatSupported(IntPtr format, out byte supported);
        [PreserveSig] int GetActiveSpatialAudioFormat(out IntPtr format);
    }

    [DllImport("combase.dll")] private static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out ISpatialAudioDeviceConfigurationStatics factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string value, int length, out IntPtr handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr value);
    [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr value, out int length);

    // IDs published by Windows.Media.Audio.SpatialAudioFormatSubtype.
    internal static string FormatName(string? id) => id?.Trim('{', '}').ToUpperInvariant() switch
    {
        "" or "00000000-0000-0000-0000-000000000000" => "Off",
        "1459AC38-3875-49BF-BB59-0FE80F4D395D" => "Dolby Atmos for Headphones",
        "4C81E564-C8EF-4AD9-9F2C-9EF995533790" => "Dolby Atmos for Speakers",
        "A289735D-FA3E-4E35-9D7D-B6F896ACB2E7" => "Dolby Atmos for Home Theater",
        "B53D940C-B846-4831-9F76-D102B9B725A0" => "Windows Sonic",
        "4444ACB0-8DC0-4C2C-A0D8-2C76DB470F86" => "DTS Headphone:X",
        "ADAFD3C6-AC4C-404A-836A-9615E9060564" => "DTS:X Ultra",
        "10201B4A-3322-4967-BF40-2CAA9BAFCA44" => "DTS:X for Home Theater",
        _ => "Unknown"
    };

    private static string ReadSpatialFormat(string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint) || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return "Unknown";
        const string type = "Windows.Media.Audio.SpatialAudioDeviceConfiguration";
        string id = @"\\?\SWD#MMDEVAPI#" + endpoint + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        ISpatialAudioDeviceConfigurationStatics? factory = null;
        ISpatialAudioDeviceConfiguration? config = null;
        IntPtr name = default, device = default, format = default;
        bool initialized = false;
        try
        {
            int hr = RoInitialize(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 0u : 1u);
            initialized = hr >= 0;
            Guid iid = typeof(ISpatialAudioDeviceConfigurationStatics).GUID;
            // RPC_E_CHANGED_MODE means the thread already has an apartment.
            if ((!initialized && hr != unchecked((int)0x80010106)) || WindowsCreateString(type, type.Length, out name) < 0 ||
                WindowsCreateString(id, id.Length, out device) < 0 ||
                RoGetActivationFactory(name, ref iid, out factory) < 0 || factory == null ||
                factory.GetForDeviceId(device, out config) < 0 || config == null ||
                config.GetActiveSpatialAudioFormat(out format) < 0) return "Unknown";
            if (format == IntPtr.Zero) return "Off";
            return FormatName(Marshal.PtrToStringUni(WindowsGetStringRawBuffer(format, out int length), length));
        }
        catch (Exception) { return "Unknown"; }
        finally
        {
            if (format != IntPtr.Zero) WindowsDeleteString(format);
            if (device != IntPtr.Zero) WindowsDeleteString(device);
            if (name != IntPtr.Zero) WindowsDeleteString(name);
            if (config != null) Marshal.ReleaseComObject(config);
            if (factory != null) Marshal.ReleaseComObject(factory);
            if (initialized) RoUninitialize();
        }
    }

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
        [FieldOffset(8)] public uint Number;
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
    public static AudioEndpointInfo Probe(string? mpvDeviceSpec = null, bool queryFormats = false)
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

            string format = ReadSpatialFormat(devId);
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
                }
            }
            catch { }
            finally
            {
                if (spatialObj != null && Marshal.IsComObject(spatialObj))
                    try { Marshal.ReleaseComObject(spatialObj); } catch { }
            }

            uint form = EndpointForm(device);
            return new AudioEndpointInfo(
                devId ?? "",
                friendly,
                format is not ("Unknown" or "Off"),
                maxDynamic,
                staticMask,
                (staticMask & TopChannelsMask) != 0, format, form,
                queryFormats && form is 8 or 9 ? SupportedFormats(device, form == 9) : "");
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

    private static AudioEndpointInfo Empty() => new("", "Device unavailable", false, 0, 0, false);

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
            return null; // A disconnected selection must never inherit another device’s format.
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
