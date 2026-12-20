using System.Diagnostics;
using DeckAgent.Core;
using DeckAgent.Core.Editor;
using Microsoft.Win32;

namespace DeckAgent;

/// <summary>
/// Autostart and firewall as the setup created them: an elevated agent has the scheduled task and the firewall
/// rules, a per-user installation has an entry in the Run key and no firewall rule.
/// </summary>
internal sealed class SetupHost(string dataDir) : ISetupHost
{
    private const string Task = "DeskPanel DeckAgent", RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", RunName = "DeskPanel";

    public bool? Autostart()
    {
        if (!Environment.IsPrivilegedProcess)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunName) is not null;
        }
        return Ask($"$t = Get-ScheduledTask -TaskName '{Task}'; [bool]($t.Triggers | Where-Object Enabled)");
    }

    public bool SetAutostart(bool on)
    {
        try
        {
            if (!Environment.IsPrivilegedProcess)
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (on) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --data-dir \"{dataDir}\"");
                else key.DeleteValue(RunName, throwOnMissingValue: false);
                return true;
            }
            // The task stays (the start menu entry runs it); only its logon trigger is switched.
            return Ask("$u = [Security.Principal.WindowsIdentity]::GetCurrent().Name; "
                + "$tr = New-ScheduledTaskTrigger -AtLogOn -User $u; "
                + $"$tr.Enabled = ${(on ? "true" : "false")}; "
                + $"Set-ScheduledTask -TaskName '{Task}' -Trigger $tr | Out-Null; $true") == true;
        }
        catch (Exception e)
        {
            Log.Write($"setup: autostart could not be changed: {e.Message}");
            return false;
        }
    }

    public bool? Firewall() => Ask("[bool](Get-NetFirewallRule -Group 'DeskPanel' -ErrorAction SilentlyContinue)");

    // Fixed scripts only, nothing from outside goes into them.
    private static bool? Ask(string script)
    {
        try
        {
            var exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; " + script })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(15_000)) { process.Kill(); return null; }
            return bool.TryParse(output.Result.Trim(), out var value) ? value : null;
        }
        catch (Exception e)
        {
            Log.Write($"setup: {e.Message}");
            return null;
        }
    }
}
