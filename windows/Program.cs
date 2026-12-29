using System.Windows.Forms;

namespace AuraTV;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var shell = new AuraShell();
        Application.Run(shell.MainForm);
    }
}
