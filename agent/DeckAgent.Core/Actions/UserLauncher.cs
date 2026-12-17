using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DeckAgent.Core.Actions;

/// <summary>
/// Starts everything with the normal (non-elevated) user token, even though the agent itself runs as admin.
/// Fails closed: if the user token cannot be obtained, nothing is started.
/// </summary>
public static class UserLauncher
{
    public const string ShellExecSwitch = "--shell-exec";

    private sealed record ShellRequest(string File, string? Args);

    /// <summary>Open a program, document or URL the way Explorer would.</summary>
    public static void ShellOpen(string file, string? args)
    {
        file = Environment.ExpandEnvironmentVariables(file);
        if (!Environment.IsPrivilegedProcess)
        {
            StartShell(file, args);
            return;
        }
        // Elevated: re-run ourselves with the user token and let that child do the ShellExecute.
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new ShellRequest(file, args)));
        // Long URLs or arguments do not fit on that command line: hand them over in a file.
        if (payload.Length > 600)
        {
            var handover = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"deskpanel-open-{Guid.NewGuid():N}.txt");
            File.WriteAllText(handover, payload);
            payload = "@" + handover;
        }
        StartSelf(ShellExecSwitch, payload);
    }

    /// <summary>Runs this program again without admin rights, for the helper modes.</summary>
    public static void StartSelf(string helperSwitch, params string[] arguments)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
        if (Environment.IsPrivilegedProcess)
        {
            // Paths cannot contain quotes, and none of the arguments ends in a backslash.
            var quoted = string.Join(' ', arguments.Select(a => $"\"{a}\""));
            StartWithShellToken(self, $"\"{self}\" {helperSwitch} {quoted}");
            return;
        }
        var info = new ProcessStartInfo(self) { UseShellExecute = false };
        info.ArgumentList.Add(helperSwitch);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var _ = Process.Start(info);
    }

    /// <summary>Handles the helper invocation. Returns the process exit code.</summary>
    public static int RunShellExecHelper(string payload)
    {
        // The helper must never run elevated: it executes whatever it is given.
        if (Environment.IsPrivilegedProcess) return 2;
        if (payload.StartsWith('@'))
        {
            var handover = payload[1..];
            payload = File.ReadAllText(handover);
            File.Delete(handover);
        }
        var req = JsonSerializer.Deserialize<ShellRequest>(Convert.FromBase64String(payload))!;
        // A program that cannot be started is an exit code, not an unhandled exception with a Windows error report.
        try { StartShell(req.File, req.Args); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return 3; }
        return 0;
    }

    public static void RunPowerShell(string command)
    {
        var exe = System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var args = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}";
        if (!Environment.IsPrivilegedProcess)
        {
            using var _ = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true });
            return;
        }
        var line = $"\"{exe}\" {args}";
        // CreateProcessWithTokenW takes at most 1024 characters: longer commands go through a script
        // file in the user's temp folder, which removes itself. It runs without admin rights either way.
        if (line.Length > MaxCommandLine)
        {
            var script = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"deskpanel-cmd-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(script, "Remove-Item -LiteralPath $PSCommandPath -Force\r\n" + command, new UTF8Encoding(true));
            line = $"\"{exe}\" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{script}\"";
        }
        StartWithShellToken(exe, line);
    }

    private const int MaxCommandLine = 1000;

    private static void StartShell(string file, string? args)
    {
        var dir = System.IO.Path.IsPathRooted(file) ? System.IO.Path.GetDirectoryName(file) : null;
        using var _ = Process.Start(new ProcessStartInfo(file, args ?? "")
        {
            UseShellExecute = true,
            WorkingDirectory = dir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        });
    }

    private static void StartWithShellToken(string application, string commandLine)
    {
        const uint queryLimited = 0x1000;
        const uint tokenAccess = 0x0001 /*assign*/ | 0x0002 /*duplicate*/ | 0x0008 /*query*/ | 0x0080 | 0x0100;
        const uint createNoWindow = 0x08000000, unicodeEnvironment = 0x00000400;

        var shell = GetShellWindow();
        if (shell == IntPtr.Zero) throw new InvalidOperationException("Explorer is not running; refusing to start elevated");
        GetWindowThreadProcessId(shell, out var pid);

        IntPtr process = IntPtr.Zero, token = IntPtr.Zero, primary = IntPtr.Zero, env = IntPtr.Zero;
        try
        {
            process = OpenProcess(queryLimited, false, pid);
            Check(process != IntPtr.Zero, "OpenProcess");
            Check(OpenProcessToken(process, 0x0002 | 0x0008, out token), "OpenProcessToken");
            Check(DuplicateTokenEx(token, tokenAccess, IntPtr.Zero, 2, 1, out primary), "DuplicateTokenEx");
            Check(CreateEnvironmentBlock(out env, primary, false), "CreateEnvironmentBlock");

            var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
            var cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Check(CreateProcessWithTokenW(primary, 0, application, new StringBuilder(commandLine),
                createNoWindow | unicodeEnvironment, env, cwd, ref si, out var pi), "CreateProcessWithTokenW");
            CloseHandle(pi.Thread);
            CloseHandle(pi.Process);
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            foreach (var h in new[] { primary, token, process })
                if (h != IntPtr.Zero) CloseHandle(h);
        }
    }

    private static void Check(bool ok, string call)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), $"{call} failed");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr result);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, int logonFlags, string application, StringBuilder commandLine,
        uint creationFlags, IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation info);
}
