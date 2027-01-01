using System.Runtime.InteropServices;

namespace AuraTV;

internal static partial class WindowsAudioProbe
{
    // PKEY_AudioEndpoint_FormFactor. USB receivers can also identify as speakers.
    private static uint EndpointForm(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(0, out store) < 0 || store == null) return 10;
            var key = new PropertyKey { FmtId = new("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), Pid = 0 };
            if (store.GetValue(ref key, out var value) < 0) return 10;
            try { return value.Vt == 19 ? value.Number : 10; }
            finally { PropVariantClear(ref value); }
        }
        catch { return 10; }
        finally { if (store != null) Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort Align, Bits, Extra, ValidBits;
        public uint Mask;
        public Guid SubFormat;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long period, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, ref WaveFormat format, IntPtr closest);
    }

    // Query the actual exclusive IEC 61937 carriers. A display or an Atmos
    // spatial preset alone doesn't mean a particular codec can pass through.
    private static string SupportedFormats(IMMDevice device, bool hdmi)
    {
        object? obj = null;
        var supported = new List<string>();
        try
        {
            Guid iid = typeof(IAudioClient).GUID;
            if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out obj) < 0 || obj is not IAudioClient client) return "";
            void Check(string codec, string guid, uint rate, ushort channels)
            {
                ushort align = (ushort)(2 * channels);
                var wave = new WaveFormat { Tag = 0xfffe, Channels = channels, Rate = rate,
                    BytesPerSecond = rate * align, Align = align, Bits = 16, Extra = 22, ValidBits = 16,
                    Mask = channels == 2 ? 3u : 0x63fu, SubFormat = new(guid + "-0010-8000-00aa00389b71") };
                if (client.IsFormatSupported(1, ref wave, IntPtr.Zero) == 0) supported.Add(codec);
            }
            Check("ac3", "00000092-0000", 48000, 2);
            Check("dts", "00000008-0000", 48000, 2);
            if (hdmi)
            {
                Check("eac3", "0000000a-0cea", 192000, 2);
                Check("truehd", "0000000c-0cea", 192000, 8);
                Check("dts-hd", "0000000b-0cea", 192000, 8);
            }
        }
        catch { return ""; }
        finally { if (obj != null) Marshal.ReleaseComObject(obj); }
        return string.Join(",", supported);
    }

    internal static bool IsHeadphone(AudioEndpointInfo ep) => ep.FormFactor is 3 or 5 ||
        ep.FriendlyName.Replace('-', ' ').Contains("RIG 900", StringComparison.OrdinalIgnoreCase) ||
        ep.FriendlyName.Contains("Headphones", StringComparison.OrdinalIgnoreCase) ||
        ep.FriendlyName.Contains("Headset", StringComparison.OrdinalIgnoreCase);

    internal static string AutomaticMode(AudioEndpointInfo ep, bool pack, bool live)
    {
        if (ep.FormFactor is 8 or 9) return ep.Bitstreams.Length > 0 ? "passthrough" : "spatial";
        return IsHeadphone(ep) && pack && !live && ep.SpatialFormat == "Off" ? "objects" : "spatial";
    }
}
