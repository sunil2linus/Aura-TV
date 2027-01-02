using System.Diagnostics;
using System.Windows.Forms;

namespace AuraTV;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string target = AppContext.BaseDirectory.TrimEnd('\\', '/');

        // For the release build: an installed copy swaps its own, loaded files and puts them back
        if (args.Length == 2 && args[0] == "--self-test-prepare") { UpdateSwap.Prepare(target, args[1], Bridge.PackageVersion, "test"); return 0; }
        if (args.Length == 1 && args[0] == "--self-test-swap") return UpdateSwap.Swap(target) ? 0 : 1;
        if (args.Length == 1 && args[0] == "--self-test-rollback") return UpdateSwap.Rollback(target, "test") ? 0 : 1;

        if (args.Length > 0 && args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            return SelfTests.Run();
        }

        if (args.Length == 2 && args[0] == "--self-test-atmos") return SelfTests.TestAtmos(args[1]);

        // An update that was cut short, or whose new version never came up, is undone before anything else is loaded
        try
        {
            if (UpdateSwap.Recover(target))
            {
                Launch(target);
                return 0;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        ApplicationConfiguration.Initialize();
        bool swap;
        using (var shell = new AuraShell())
        {
            Application.Run(shell.MainForm);
            swap = shell.SwapRequested;
        }
        if (swap) ApplyUpdate(target);
        return 0;
    }

    private static Process? Launch(string target) =>
        Process.Start(new ProcessStartInfo(Path.Combine(target, "AuraTV.exe")) { WorkingDirectory = target, UseShellExecute = false });

    /// <summary>The windows are closed: swap the files, start the new version and stay until it says it works.</summary>
    private static void ApplyUpdate(string target)
    {
        using (Process.GetCurrentProcess()) { }   // what starting a program needs is loaded before its files move
        bool swapped = UpdateSwap.Swap(target);
        Process? next = null;
        try { next = Launch(target); }
        catch when (swapped)
        {
            if (UpdateSwap.Rollback(target, "start")) Launch(target);
            return;
        }
        using (next)
        {
            if (!swapped || next is null) return;
            for (int i = 0; i < 150; i++)
            {
                if (UpdateSwap.Read(target)?.Phase != "swapped") return;
                if (next.WaitForExit(1000))
                {
                    // closed by the user is no failure; a crash before its page came up is
                    if (next.ExitCode != 0 && UpdateSwap.Read(target)?.Phase == "swapped" && UpdateSwap.Rollback(target, "start")) Launch(target);
                    return;
                }
            }
        }
    }
}
