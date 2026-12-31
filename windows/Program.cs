using System.Windows.Forms;

namespace AuraTV;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            return SelfTests.Run();
        }

        if (args.Length == 2 && args[0] == "--self-test-atmos") return SelfTests.TestAtmos(args[1]);

        ApplicationConfiguration.Initialize();
        using var shell = new AuraShell();
        Application.Run(shell.MainForm);
        return 0;
    }
}
