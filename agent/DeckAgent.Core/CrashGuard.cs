using System.Diagnostics;

namespace DeckAgent.Core;

/// <summary>
/// An exception nobody caught would end the agent, and Task Scheduler only starts it again after a minute:
/// that minute is the phone showing "PC offline". So the cause is written down (crash.log), the survivable
/// cases keep the agent running, and a real crash starts the next agent at once.
/// </summary>
public static class CrashGuard
{
    public const string Switch = "--restarted";
    public const int MaxChain = 3;
    private static readonly DateTime Started = DateTime.UtcNow;

    /// <summary>How the next agent is started; replaced by tests.</summary>
    internal static Action<ProcessStartInfo> Launch { get; set; } = info => Process.Start(info)?.Dispose();

    /// <returns>how often in a row this agent was started by a crashed one; removes the switch from the arguments.</returns>
    public static int Restarts(ref string[] args)
    {
        var at = Array.IndexOf(args, Switch);
        if (at < 0) return 0;
        var count = at + 1 < args.Length && int.TryParse(args[at + 1], out var n) ? n : 1;
        var drop = at + 1 < args.Length && int.TryParse(args[at + 1], out _) ? 2 : 1;
        var rest = args.ToList();
        rest.RemoveRange(at, drop);
        args = rest.ToArray();
        return Math.Clamp(count, 1, MaxChain);
    }

    /// <summary>The crashed agent's lock is released when its process is gone; wait for that.</summary>
    public static bool TakeOver(Mutex single, TimeSpan? wait = null)
    {
        try { return single.WaitOne(wait ?? TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { return true; } // the crashed agent died holding it: now it is ours
    }

    /// <summary>Call once at startup, after the log is set up.</summary>
    public static void Install(string[] args, int restarts)
    {
#if WINDOWS
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
        // The tray or foreground thread: log it and keep going instead of showing a dialog nobody sees.
        System.Windows.Forms.Application.ThreadException += (_, e) => Record("ui thread", e.Exception, ending: false);
#endif
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Record("unobserved task", e.Exception.GetBaseException(), ending: false);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Record("fatal", e.ExceptionObject as Exception, ending: e.IsTerminating);
            if (e.IsTerminating) StartNext(args, restarts, DateTime.UtcNow - Started);
        };
        if (restarts > 0) Log.WriteTo("crash.log", $"this agent was started by a crashed one (restart {restarts} of {MaxChain})");
    }

    private static void Record(string where, Exception? e, bool ending)
    {
        Log.WriteTo("crash.log", $"{(ending ? "FATAL" : "survived")} in {where}: {e?.ToString() ?? "unknown exception object"}");
        Log.Write($"{(ending ? "fatal" : "error")} in {where}: {e?.GetType().Name}: {e?.Message}");
    }

    /// <returns>true if a next agent was started.</returns>
    internal static bool StartNext(string[] args, int restarts, TimeSpan uptime)
    {
        try
        {
            // An agent that ran for a while was healthy: its crash starts a new chain.
            var next = uptime > TimeSpan.FromMinutes(5) ? 1 : restarts + 1;
            if (next > MaxChain || Environment.ProcessPath is not { } self) return false; // Task Scheduler is the fallback
            var info = new ProcessStartInfo(self) { UseShellExecute = false };
            foreach (var argument in args) info.ArgumentList.Add(argument);
            info.ArgumentList.Add(Switch);
            info.ArgumentList.Add(next.ToString());
            Launch(info);
            Log.WriteTo("crash.log", $"next agent started (restart {next} of {MaxChain})");
            return true;
        }
        catch (Exception e)
        {
            Log.WriteTo("crash.log", $"could not start the next agent: {e.Message}");
            return false;
        }
    }
}
