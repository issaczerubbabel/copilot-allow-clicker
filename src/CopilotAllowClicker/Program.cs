namespace CopilotAllowClicker;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\CopilotAllowClicker", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("Copilot Allow Clicker is already running. Look for its shield icon in the system tray.",
                "Copilot Allow Clicker", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        var startPaused = args.Any(a => a.Equals("--paused", StringComparison.OrdinalIgnoreCase));
        var alertOnly = args.Any(a => a.Equals("--alert-only", StringComparison.OrdinalIgnoreCase));
        Application.Run(new TrayApp(startPaused, alertOnly));
    }
}
