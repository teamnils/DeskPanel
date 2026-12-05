using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DeckAgent.Core.Actions;

/// <summary>
/// "Start program" as a switch: not running -> start, in the background -> bring to front,
/// already in front -> minimize. Only window calls; starting still goes through UserLauncher.
/// </summary>
public static class ProgramToggle
{
    public enum Step { Start, Activate, Minimize }

    /// <param name="windows">The program's windows, topmost first.</param>
    /// <param name="programInFront">The foreground window belongs to the program (may be a dialog).</param>
    public static Step Decide(IReadOnlyList<IntPtr> windows, bool programInFront) =>
        windows.Count == 0 ? Step.Start : programInFront ? Step.Minimize : Step.Activate;

    public static void Run(string file, string? args)
    {
        var path = Resolve(file);
        // Documents, shortcuts and scripts have no process of their own to look for: just open them.
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            UserLauncher.ShellOpen(file, args);
            return;
        }
        var pids = ProcessIds(path);
        var windows = pids.Count == 0 ? [] : Windows(pids);
        GetWindowThreadProcessId(GetForegroundWindow(), out var front);
        switch (Decide(windows, pids.Contains((int)front)))
        {
            // Also for a program without any window (tray): starting it again usually shows it.
            case Step.Start:
                UserLauncher.ShellOpen(file, args);
                _ = BringUpAsync(path);
                break;
            case Step.Activate: Activate(windows[0]); break;
            // All of them, otherwise the next window of the same program would just take its place.
            case Step.Minimize: Minimize(windows); break;
        }
    }

    /// <summary>Windows often opens a program started in the background behind the others.</summary>
    private static async Task BringUpAsync(string path)
    {
        for (var i = 0; i < 32; i++)
        {
            await Task.Delay(250);
            var pids = ProcessIds(path);
            var windows = pids.Count == 0 ? [] : Windows(pids);
            if (windows.Count == 0) continue;
            await Task.Delay(300); // give the program the chance to do it itself
            GetWindowThreadProcessId(GetForegroundWindow(), out var front);
            if (!pids.Contains((int)front)) Activate(windows[0]);
            return;
        }
    }

    internal static string Resolve(string file)
    {
        var path = Environment.ExpandEnvironmentVariables(file.Trim().Trim('"'));
        if (Path.IsPathRooted(path)) return path;
        foreach (var folder in new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) })
            if (File.Exists(Path.Combine(folder, path))) return Path.Combine(folder, path);
        return path;
    }

    /// <summary>Processes of exactly this file; if there are none, processes with the same name.</summary>
    private static HashSet<int> ProcessIds(string path)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var byName = new HashSet<int>();
        var byPath = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (process)
            {
                if (process.SessionId != session) continue;
                byName.Add(process.Id);
                try
                {
                    if (string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) byPath.Add(process.Id);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        // Store apps and updating programs run from another folder than the configured one.
        return byPath.Count > 0 ? byPath : byName;
    }

    /// <summary>The windows a user would see in the taskbar, topmost first.</summary>
    internal static List<IntPtr> Windows(IReadOnlySet<int> pids)
    {
        const int owner = 4, extendedStyle = -20, toolWindow = 0x80, cloaked = 14;
        var found = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var pid);
            if (!pids.Contains((int)pid) || !IsWindowVisible(window) || GetWindow(window, owner) != IntPtr.Zero) return true;
            if ((GetWindowLongW(window, extendedStyle) & toolWindow) != 0) return true;
            if (DwmGetWindowAttribute(window, cloaked, out var hidden, sizeof(int)) == 0 && hidden != 0) return true;
            if (GetWindowTextW(window, new StringBuilder(2), 2) == 0) return true;
            found.Add(window);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    internal static void Minimize(IEnumerable<IntPtr> windows)
    {
        foreach (var window in windows) ShowWindow(window, 6 /* SW_MINIMIZE */);
    }

    internal static void Activate(IntPtr window)
    {
        if (IsIconic(window)) ShowWindow(window, 9 /* SW_RESTORE */);
        // Windows only lets the foreground thread hand over focus, so borrow its input queue briefly.
        var other = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var own = GetCurrentThreadId();
        var attached = other != own && AttachThreadInput(own, other, true);
        BringWindowToTop(window);
        SetForegroundWindow(window);
        if (attached) AttachThreadInput(own, other, false);
        if (GetForegroundWindow() == window) return;
        // Windows refused. A background process may take the foreground after it has "sent input":
        // a lone Alt release does nothing else.
        keybd_event(0x12, 0, 0x0002 /* key up */, UIntPtr.Zero);
        SetForegroundWindow(window);
        if (GetForegroundWindow() != window) SwitchToThisWindow(window, true);
    }

    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr window, bool altTab);

    internal static bool IsMinimized(IntPtr window) => IsIconic(window);

    private delegate bool EnumProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint relation);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool value);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
