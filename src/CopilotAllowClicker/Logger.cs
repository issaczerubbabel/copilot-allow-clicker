namespace CopilotAllowClicker;

/// <summary>Appends timestamped lines to %LOCALAPPDATA%\CopilotAllowClicker\log.txt.</summary>
public sealed class Logger
{
    private readonly object _lock = new();
    public string Path { get; }

    public Logger()
    {
        var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopilotAllowClicker");
        Directory.CreateDirectory(dir);
        Path = System.IO.Path.Combine(dir, "log.txt");
    }

    public void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                // Keep the log from growing forever.
                var fi = new FileInfo(Path);
                if (fi.Exists && fi.Length > 5_000_000)
                    File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
            }
            catch
            {
                // Logging must never crash the app.
            }
        }
    }
}
