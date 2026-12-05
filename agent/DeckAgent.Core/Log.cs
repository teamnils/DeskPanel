namespace DeckAgent.Core;

/// <summary>Tiny file log. Never write tokens, typed text or command contents here.</summary>
public static class Log
{
    private const long MaxBytes = 1_000_000;
    private static readonly Lock Gate = new();
    private static string? _path;

    public static void Init(string dataDir)
    {
        var dir = System.IO.Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(dir);
        _path = System.IO.Path.Combine(dir, "agent.log");
    }

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";
        lock (Gate)
        {
            if (_path is null) return;
            try
            {
                if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                    File.Move(_path, _path + ".1", overwrite: true);
                File.AppendAllText(_path, line);
            }
            catch (IOException) { /* a locked log file must never stop the agent */ }
        }
    }
}
