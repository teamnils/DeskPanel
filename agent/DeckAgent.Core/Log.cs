namespace DeckAgent.Core;

/// <summary>Tiny file log. Never write tokens, typed text or command contents here.</summary>
public static class Log
{
    private const long MaxBytes = 1_000_000;
    private static readonly Lock Gate = new();
    private static string? _dir;

    public static void Init(string dataDir)
    {
        var dir = System.IO.Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(dir);
        _dir = dir;
    }

    public static void Write(string message) => WriteTo("agent.log", message);

    /// <summary>
    /// A line in another file of the log folder: "phone.log" holds what the phone app reports
    /// (crashes, restart reasons), "crash.log" what ended or nearly ended this agent.
    /// </summary>
    public static void WriteTo(string file, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";
        lock (Gate)
        {
            if (_dir is null) return;
            try
            {
                var path = System.IO.Path.Combine(_dir, file);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, line);
            }
            // A locked or full log file must never stop the agent.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
