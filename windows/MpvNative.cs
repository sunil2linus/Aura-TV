using System.Runtime.InteropServices;
using System.Text;

namespace AuraTV;

/// <summary>Per-engine bindings for the libmpv client API.</summary>
internal sealed class MpvNative
{
    // Keep each player bound to the same module for the entire lifetime of
    // its handle, including event consumption and freeing native strings.
    internal static readonly Lazy<MpvNative> Default = new(() =>
        new MpvNative(Path.Combine(AppContext.BaseDirectory, "mpv-2.dll")));

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);


    public const int FormatNone = 0;
    public const int FormatString = 1;
    public const int FormatFlag = 3;
    public const int FormatInt64 = 4;
    public const int FormatDouble = 5;

    public const int EventNone = 0;
    public const int EventShutdown = 1;
    public const int EventLogMessage = 2;
    public const int EventStartFile = 6;
    public const int EventEndFile = 7;
    public const int EventFileLoaded = 8;
    public const int EventIdle = 11;
    public const int EventSeek = 20;
    public const int EventAudioReconfig = 18;
    public const int EventPlaybackRestart = 21;
    public const int EventPropertyChange = 22;

    public const int EndFileReasonEof = 0;
    public const int EndFileReasonStop = 2;
    public const int EndFileReasonQuit = 3;
    public const int EndFileReasonError = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserdata;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventProperty
    {
        public IntPtr Name;
        public int Format;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventEndFile
    {
        public int Reason;
        public int Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MpvEventLogMessage
    {
        public IntPtr Prefix;
        public IntPtr Level;
        public IntPtr Text;
        public int LogLevel;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr mpv_create_fn();
    internal readonly mpv_create_fn mpv_create;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_initialize_fn(IntPtr ctx);
    internal readonly mpv_initialize_fn mpv_initialize;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void mpv_terminate_destroy_fn(IntPtr ctx);
    internal readonly mpv_terminate_destroy_fn mpv_terminate_destroy;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_set_option_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, ref long data);
    internal readonly mpv_set_option_fn mpv_set_option;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_set_option_string_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    internal readonly mpv_set_option_string_fn mpv_set_option_string;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_set_property_string_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);
    internal readonly mpv_set_property_string_fn mpv_set_property_string;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_set_property_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, ref double data);
    internal readonly mpv_set_property_fn mpv_set_property;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr mpv_get_property_string_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    internal readonly mpv_get_property_string_fn mpv_get_property_string;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int getDouble_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out double data);
    internal readonly getDouble_fn getDouble;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int getInt64_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out long data);
    internal readonly getInt64_fn getInt64;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_observe_property_fn(IntPtr ctx, ulong replyUserdata, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);
    internal readonly mpv_observe_property_fn mpv_observe_property;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_request_log_messages_fn(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string minLevel);
    internal readonly mpv_request_log_messages_fn mpv_request_log_messages;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int mpv_command_fn(IntPtr ctx, IntPtr[] args);
    internal readonly mpv_command_fn mpv_command;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr mpv_wait_event_fn(IntPtr ctx, double timeout);
    internal readonly mpv_wait_event_fn mpv_wait_event;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void mpv_wakeup_fn(IntPtr ctx);
    internal readonly mpv_wakeup_fn mpv_wakeup;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void mpv_free_fn(IntPtr data);
    internal readonly mpv_free_fn mpv_free;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr mpv_error_string_fn(int error);
    internal readonly mpv_error_string_fn mpv_error_string;

    internal MpvNative(string path)
    {
        // Windows x64. Resolve only adjacent dependencies and System32.
        const uint dllLoadDir = 0x100, system32 = 0x800;
        IntPtr module = LoadLibraryExW(path, IntPtr.Zero, dllLoadDir | system32);
        if (module == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            T Bind<T>(string symbol) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, symbol));
            mpv_create = Bind<mpv_create_fn>("mpv_create");
            mpv_initialize = Bind<mpv_initialize_fn>("mpv_initialize");
            mpv_terminate_destroy = Bind<mpv_terminate_destroy_fn>("mpv_terminate_destroy");
            mpv_set_option = Bind<mpv_set_option_fn>("mpv_set_option");
            mpv_set_option_string = Bind<mpv_set_option_string_fn>("mpv_set_option_string");
            mpv_set_property_string = Bind<mpv_set_property_string_fn>("mpv_set_property_string");
            mpv_set_property = Bind<mpv_set_property_fn>("mpv_set_property");
            mpv_get_property_string = Bind<mpv_get_property_string_fn>("mpv_get_property_string");
            getDouble = Bind<getDouble_fn>("mpv_get_property");
            getInt64 = Bind<getInt64_fn>("mpv_get_property");
            mpv_observe_property = Bind<mpv_observe_property_fn>("mpv_observe_property");
            mpv_request_log_messages = Bind<mpv_request_log_messages_fn>("mpv_request_log_messages");
            mpv_command = Bind<mpv_command_fn>("mpv_command");
            mpv_wait_event = Bind<mpv_wait_event_fn>("mpv_wait_event");
            mpv_wakeup = Bind<mpv_wakeup_fn>("mpv_wakeup");
            mpv_free = Bind<mpv_free_fn>("mpv_free");
            mpv_error_string = Bind<mpv_error_string_fn>("mpv_error_string");
        }
        catch
        {
            NativeLibrary.Free(module);
            throw;
        }
    }

    public string? GetString(IntPtr ctx, string prop)
    {
        IntPtr ptr = mpv_get_property_string(ctx, prop);
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(ptr); }
        finally { mpv_free(ptr); }
    }

    public double GetDouble(IntPtr ctx, string prop, double fallback = 0)
    {
        return getDouble(ctx, prop, FormatDouble, out double val) >= 0 ? val : fallback;
    }

    public long GetInt64(IntPtr ctx, string prop, long fallback = 0)
    {
        return getInt64(ctx, prop, FormatInt64, out long val) >= 0 ? val : fallback;
    }

    public int Command(IntPtr ctx, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(args[i] + "\0");
                ptrs[i] = Marshal.AllocHGlobal(utf8.Length);
                Marshal.Copy(utf8, 0, ptrs[i], utf8.Length);
            }
            ptrs[args.Length] = IntPtr.Zero;
            return mpv_command(ctx, ptrs);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(ptrs[i]);
            }
        }
    }

    public string ErrorString(int err)
    {
        IntPtr p = mpv_error_string(err);
        return p == IntPtr.Zero ? $"mpv error {err}" : (Marshal.PtrToStringUTF8(p) ?? $"mpv error {err}");
    }
}
