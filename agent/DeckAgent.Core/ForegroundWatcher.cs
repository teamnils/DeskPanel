using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DeckAgent.Core;

/// <summary>
/// Reports which program is in front, driven by the Windows foreground event (no polling).
/// Shell surfaces and DeskPanel's own windows are not "an app" and leave the last one in place.
/// </summary>
public sealed class ForegroundWatcher : IDisposable
{
    private const int SettleMs = 300; // fast Alt+Tab must not flicker through the pages

    private static readonly HashSet<string> IgnoredPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "DeckAgent.exe", "LockApp.exe", "LogonUI.exe", "StartMenuExperienceHost.exe", "SearchHost.exe",
        "SearchApp.exe", "ShellExperienceHost.exe", "ShellHost.exe", "TextInputHost.exe",
    };

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "MultitaskingViewFrame", "XamlExplorerHostIslandWindow",
        "TaskSwitcherWnd", "ForegroundStaging",
    };

    /// <summary>The exe name that counts, or null if this window should change nothing.</summary>
    public static string? App(string? exe, string windowClass, string title) =>
        string.IsNullOrEmpty(exe) || IgnoredPrograms.Contains(exe) || IgnoredClasses.Contains(windowClass) ||
        title.StartsWith("DeskPanel Editor", StringComparison.Ordinal) ? null : exe;

    private readonly Action<string> _changed;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private System.Windows.Forms.Timer? _timer;
    private SynchronizationContext? _context;
    private string? _last;
    private Delegate? _keepAlive;

    /// <param name="changed">Called with the exe name when another app has been in front for a moment.</param>
    public ForegroundWatcher(Action<string> changed)
    {
        _changed = changed;
        _thread = new Thread(Run) { IsBackground = true, Name = "foreground" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    private void Run()
    {
        // The hook delivers its events through this thread's message loop.
        _context = new System.Windows.Forms.WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(_context);
        using var timer = new System.Windows.Forms.Timer { Interval = SettleMs };
        _timer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Look();
        };
        WinEventProc proc = (_, _, _, _, _, _, _) =>
        {
            timer.Stop();
            timer.Start();
        };
        _keepAlive = proc;
        var hook = SetWinEventHook(3 /* EVENT_SYSTEM_FOREGROUND */, 3, IntPtr.Zero, proc, 0, 0, 0 /* out of context */);
        if (hook == IntPtr.Zero) Log.Write("foreground watcher: hook failed, automatic pages are off");
        timer.Start(); // report what is in front right now
        _ready.Set();
        System.Windows.Forms.Application.Run();
        if (hook != IntPtr.Zero) UnhookWinEvent(hook);
    }

    private void Look()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == IntPtr.Zero) return;
            GetWindowThreadProcessId(window, out var pid);
            using var process = Process.GetProcessById((int)pid);
            var text = new StringBuilder(256);
            GetClassNameW(window, text, text.Capacity);
            var windowClass = text.ToString();
            text.Clear();
            GetWindowTextW(window, text, text.Capacity);
            if (App(process.ProcessName + ".exe", windowClass, text.ToString()) is not { } app) return;
            if (string.Equals(app, _last, StringComparison.OrdinalIgnoreCase)) return;
            _last = app;
            _changed(app);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // the window or its process is already gone
        }
    }

    public void Dispose()
    {
        _context?.Post(_ =>
        {
            _timer?.Stop();
            System.Windows.Forms.Application.ExitThread();
        }, null);
        _thread.Join(TimeSpan.FromSeconds(3));
        GC.KeepAlive(_keepAlive);
    }

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr window, StringBuilder text, int max);
}
