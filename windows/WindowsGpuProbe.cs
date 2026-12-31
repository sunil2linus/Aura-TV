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
        bool IsLowPowerIntegrated);

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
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

    public static GpuInfo ProbePrimary()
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

            GpuInfo? fallback = null;
            for (uint i = 0; i < 8; i++)
            {
                if (enumAdapters1(factory, i, out IntPtr adapter) < 0 || adapter == IntPtr.Zero)
                    break;
                try
                {
                    IntPtr avtbl = Marshal.ReadIntPtr(adapter);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                        Marshal.ReadIntPtr(avtbl, 10 * IntPtr.Size));
                    if (getDesc1(adapter, out var desc) >= 0)
                    {
                        string name = (desc.Description ?? "").Trim();
                        ulong vramMb = desc.DedicatedVideoMemory.ToUInt64() / (1024UL * 1024UL);
                        bool isSw = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                        var info = new GpuInfo(name, desc.VendorId, vramMb, ClassifyLowPowerIntegrated(name, vramMb, isSw));
                        if (!isSw) return info;
                        fallback ??= info;
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
            return fallback ?? new GpuInfo("Unknown GPU", 0, 0, false);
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
