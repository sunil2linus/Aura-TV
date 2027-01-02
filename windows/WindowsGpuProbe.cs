using System.Runtime.InteropServices;

namespace AuraTV;

/// <summary>
/// Lightweight DXGI adapter probe to identify low-CU integrated GPUs (e.g. 2-CU AMD Radeon 610M /
/// Ryzen "AMD Radeon(TM) Graphics" / Intel UHD) so 4K HDR/DV tone-mapping stays single-pass and drop-free.
/// </summary>
internal static class WindowsGpuProbe
{
    public sealed record GpuInfo(
        string AdapterName,
        uint VendorId,
        ulong DedicatedVramMb,
        bool IsLowPowerIntegrated, bool SelectAdapter = false);

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidDxgiFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    private const uint HighPerformance = 2;
    private const uint DxgiAdapterFlagSoftware = 2;

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapter, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 desc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumByPreferenceDelegate(IntPtr factory, uint index, uint preference, ref Guid iid, out IntPtr adapter);

    private static DxgiAdapterDesc1? Describe(IntPtr adapter)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(adapter);
        var getDesc = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(Marshal.ReadIntPtr(vtbl, 10 * IntPtr.Size));
        return getDesc(adapter, out var desc) >= 0 ? desc : null;
    }

    // Let Windows rank real hardware. Reported VRAM alone is misleading on UMA.
    private static string? HighPerformanceName(IntPtr factory)
    {
        Guid iid = IidDxgiFactory6;
        if (Marshal.QueryInterface(factory, ref iid, out var factory6) < 0) return null;
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(factory6);
            var enumerate = Marshal.GetDelegateForFunctionPointer<EnumByPreferenceDelegate>(
                Marshal.ReadIntPtr(vtbl, 29 * IntPtr.Size)); // IDXGIFactory6::EnumAdapterByGpuPreference
            iid = IidDxgiAdapter1;
            if (enumerate(factory6, 0, HighPerformance, ref iid, out var adapter) < 0 || adapter == IntPtr.Zero) return null;
            try { return Describe(adapter)?.Description?.Trim(); }
            finally { Marshal.Release(adapter); }
        }
        finally { Marshal.Release(factory6); }
    }

    internal static GpuInfo SelectHardware(List<GpuInfo> hardware, string? preferred)
    {
        if (hardware.Count == 0) return new GpuInfo("Unknown GPU", 0, 0, false);
        if (hardware.Count > 1 && !string.IsNullOrWhiteSpace(preferred))
        {
            var selected = hardware.Find(g => g.AdapterName.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (selected != null) return selected with { SelectAdapter = true };
        }
        return hardware[0];
    }

    public static GpuInfo ProbePreferred()
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            Guid iid = IidDxgiFactory1;
            if (CreateDXGIFactory1(ref iid, out factory) < 0 || factory == IntPtr.Zero)
                return new GpuInfo("Unknown GPU", 0, 0, false);

            IntPtr vtbl = Marshal.ReadIntPtr(factory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                Marshal.ReadIntPtr(vtbl, 12 * IntPtr.Size));

            var hardware = new List<GpuInfo>();
            for (uint i = 0; i < 8; i++)
            {
                if (enumAdapters1(factory, i, out IntPtr adapter) < 0 || adapter == IntPtr.Zero)
                    break;
                try
                {
                    if (Describe(adapter) is { } desc && (desc.Flags & DxgiAdapterFlagSoftware) == 0)
                    {
                        string name = (desc.Description ?? "").Trim();
                        ulong vramMb = desc.DedicatedVideoMemory.ToUInt64() / (1024UL * 1024UL);
                        hardware.Add(new GpuInfo(name, desc.VendorId, vramMb, ClassifyLowPowerIntegrated(name, vramMb)));
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
            return SelectHardware(hardware, HighPerformanceName(factory));
        }
        catch
        {
            return new GpuInfo("Unknown GPU", 0, 0, false);
        }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
        }
    }

    internal static bool ClassifyLowPowerIntegrated(string? adapterName, ulong dedicatedVramMb, bool isSoftware = false)
    {
        if (isSoftware) return true;
        string n = (adapterName ?? "").Trim();
        if (string.IsNullOrEmpty(n)) return false;

        // Explicitly low-CU / entry integrated GPUs (e.g. 2-CU Ryzen 7945HX Radeon 610M, Intel UHD/HD, WARP)
        if (n.Contains("610M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("UHD Graphics", StringComparison.OrdinalIgnoreCase)
            || n.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Vega 3", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Vega 6", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)
            || n.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
            || n.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // High-CU iGPUs and discrete GPUs
        if (n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || n.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Quadro", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase)
            || n.Contains("780M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("880M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("890M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("680M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("760M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("860M", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Arc", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Iris", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return dedicatedVramMb > 0 && dedicatedVramMb < 1536;
    }
}
