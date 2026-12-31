using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AuraTV;

/// <summary>
/// Safe Win32 display refresh-rate switcher for fullscreen Windows AFR ("always" mode).
/// Matches the monitor hosting Aura TV to film/TV frame rates (23.976/24/25/50/60 Hz)
/// while preserving current resolution and color depth. Checks Win32 return codes and
/// retains saved state until restoration succeeds, with a registry-default fallback and
/// ProcessExit safety hook so the desktop is never stranded at 23/24 Hz.
/// </summary>
internal sealed class WindowsDisplayRefresh : IDisposable
{
    private const int EnumCurrentSettings = -1;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint CdsFullscreen = 0x00000004;
    private const int DispChangeSuccessful = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string? lpszDeviceName, int iModeNum, ref DevMode lpDevMode, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, ref DevMode lpDevMode, IntPtr hwnd, uint dwFlags, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    private static extern int ResetDisplaySettingsEx(string? lpszDeviceName, IntPtr lpDevModeNull, IntPtr hwnd, uint dwFlags, IntPtr lParam);

    private readonly object _lock = new();
    private bool _switched;
    private string? _switchedDevice;
    private DevMode _savedMode;
    private uint _activeHz;
    private bool _disposed;

    public uint ActiveSwitchedHz => _switched ? _activeHz : 0;
    public bool IsSwitched => _switched;

    public WindowsDisplayRefresh()
    {
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try { Restore(); } catch { }
    }

    /// <summary>Returns ordered candidate Windows refresh frequencies (in integer Hz) for a video fps.</summary>
    internal static uint[] CandidateFrequencies(double fps)
    {
        if (fps <= 0 || double.IsNaN(fps) || double.IsInfinity(fps)) return Array.Empty<uint>();
        // Windows uses 23 Hz to represent 23.976 Hz (24000/1001) and 59 Hz for 59.94 Hz (60000/1001).
        if (fps >= 23.5 && fps < 23.99) return new uint[] { 23, 24, 48, 72, 120 };
        if (fps >= 23.99 && fps <= 24.1) return new uint[] { 24, 23, 48, 72, 120 };
        if (fps >= 24.8 && fps <= 25.2) return new uint[] { 50, 25, 100 };
        if (fps >= 29.5 && fps < 29.99) return new uint[] { 59, 60, 29, 30, 120 };
        if (fps >= 29.99 && fps <= 30.2) return new uint[] { 60, 59, 30, 120 };
        if (fps >= 49.5 && fps <= 50.5) return new uint[] { 50, 100 };
        if (fps >= 59.5 && fps < 59.99) return new uint[] { 59, 60, 119, 120 };
        if (fps >= 59.99 && fps <= 60.5) return new uint[] { 60, 59, 120 };
        return Array.Empty<uint>();
    }

    public bool MatchFrameRate(IntPtr hwnd, double fps)
    {
        uint[] candidates = CandidateFrequencies(fps);
        if (candidates.Length == 0 || hwnd == IntPtr.Zero) return false;

        lock (_lock)
        {
            try
            {
                string deviceName = Screen.FromHandle(hwnd).DeviceName;
                if (string.IsNullOrWhiteSpace(deviceName)) return false;

                // If previously switched on a different monitor, restore the old monitor first.
                if (_switched && !string.Equals(_switchedDevice, deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!RestoreLocked()) return false;
                }

                DevMode cur = CreateDevMode();
                if (!EnumDisplaySettingsEx(deviceName, EnumCurrentSettings, ref cur, 0))
                    return false;

                if (_switched && cur.dmDisplayFrequency == candidates[0])
                    return true;

                var supported = new HashSet<uint>();
                DevMode probe = CreateDevMode();
                for (int i = 0; EnumDisplaySettingsEx(deviceName, i, ref probe, 0); i++)
                {
                    if (probe.dmPelsWidth == cur.dmPelsWidth
                        && probe.dmPelsHeight == cur.dmPelsHeight
                        && probe.dmBitsPerPel == cur.dmBitsPerPel)
                    {
                        supported.Add(probe.dmDisplayFrequency);
                    }
                    probe = CreateDevMode();
                }

                uint targetHz = 0;
                foreach (uint c in candidates)
                {
                    if (supported.Contains(c)) { targetHz = c; break; }
                }
                if (targetHz == 0 || targetHz == cur.dmDisplayFrequency) return false;

                if (!_switched)
                {
                    _savedMode = cur;
                    _switchedDevice = deviceName;
                }

                DevMode next = cur;
                next.dmDisplayFrequency = targetHz;
                next.dmFields = DmDisplayFrequency;
                int rc = ChangeDisplaySettingsEx(deviceName, ref next, IntPtr.Zero, CdsFullscreen, IntPtr.Zero);
                if (rc == DispChangeSuccessful)
                {
                    _switched = true;
                    _activeHz = targetHz;
                    return true;
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// Restores the saved display refresh rate. Only clears saved state when Win32 reports success,
    /// so any transient failure can be retried on subsequent Stop/Close/Exit calls.
    /// </summary>
    public bool Restore()
    {
        lock (_lock) return RestoreLocked();
    }

    private bool RestoreLocked()
    {
        if (!_switched || string.IsNullOrEmpty(_switchedDevice))
        {
            _switched = false;
            _switchedDevice = null;
            _activeHz = 0;
            return true;
        }
        try
        {
            DevMode restore = _savedMode;
            restore.dmFields = DmDisplayFrequency;
            int rc = ChangeDisplaySettingsEx(_switchedDevice, ref restore, IntPtr.Zero, 0, IntPtr.Zero);
            if (rc != DispChangeSuccessful)
            {
                // Fallback: ask Windows to restore the device's registry-default display mode.
                rc = ResetDisplaySettingsEx(_switchedDevice, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            }
            if (rc == DispChangeSuccessful)
            {
                _switched = false;
                _switchedDevice = null;
                _activeHz = 0;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static DevMode CreateDevMode() => new() { dmSize = (ushort)Marshal.SizeOf<DevMode>() };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        Restore();
    }
}
