using System.Runtime.InteropServices;
using System.Text.Json;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Plugins;

namespace DeckAgent;

/// <summary>Checks the things that depend on this PC and on admin rights. Writes a JSON report.</summary>
internal static class SelfTest
{
    public static int Run(string reportPath)
    {
        var report = new Dictionary<string, object?> { ["elevated"] = Environment.IsPrivilegedProcess };
        Try(report, "sensors", () =>
        {
            using var source = new LhmStatsSource();
            source.Read();
            Thread.Sleep(1200); // load sensors need two samples
            var stats = source.Read();
            report["sensorDump"] = source.Dump();
            return stats;
        });
        Try(report, "disks", () => new DiskUsage().Read() is var d ? $"ssd {d.Ssd} hdd {d.Hdd}" : null);
        Try(report, "volumePercent", () => Audio.GetVolume());
        Try(report, "micMuted", () => Audio.IsMicMuted());
        Try(report, "volumeRoundTrip", CheckVolume);
        Try(report, "micToggleRoundTrip", CheckMic);
        Try(report, "launchedProcessIsAdmin", CheckDeElevation);
        Try(report, "shellOpenStartedProcess", CheckShellOpen);
        Try(report, "programIcon", () =>
        {
            // Elevated, this goes through the non-elevated helper process.
            var dir = Directory.CreateTempSubdirectory("deskpanel-selftest-");
            try { return new IconStore(dir.FullName).AddFromProgram("notepad.exe")[..12] + "…"; }
            finally { dir.Delete(recursive: true); }
        });
        Try(report, "pluginProcessIsAdmin", CheckPluginHost);
        Try(report, "typedText", CheckTyping);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, ConfigStore.Json));
        return 0;
    }

    private static void Try(Dictionary<string, object?> report, string key, Func<object?> check)
    {
        try { report[key] = check(); }
        catch (Exception e) { report[key] = $"ERROR {e.GetType().Name}: {e.Message}"; }
    }

    /// <summary>Lowers the volume by one step and restores it; skipped while muted.</summary>
    private static string CheckVolume()
    {
        if (Audio.IsMuted()) return "skipped: output is muted";
        var before = Audio.GetVolume();
        var probe = before > 0 ? before - 1 : 1;
        Audio.SetVolume(probe);
        var during = Audio.GetVolume();
        Audio.SetVolume(before);
        return $"{before} -> {during} (wanted {probe}) -> {Audio.GetVolume()}";
    }

    private static string CheckMic()
    {
        if (Audio.IsMicMuted() is not { } before) return "skipped: no microphone";
        var during = Audio.ToggleMicMute();
        var after = Audio.ToggleMicMute();
        return $"muted: {before} -> {during} -> {after}";
    }

    private static string CheckDeElevation()
    {
        var file = TempFile();
        UserLauncher.RunPowerShell(
            "([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent())" +
            $".IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) | Set-Content -Path '{file}'");
        return WaitFor(file);
    }

    private static string CheckShellOpen()
    {
        var file = TempFile();
        UserLauncher.ShellOpen(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c echo ok> \"{file}\"");
        return WaitFor(file);
    }

    // The marker lives in the user's temp folder, which the de-elevated child can write.
    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"deskpanel-selftest-{Guid.NewGuid():N}.txt");

    private static string WaitFor(string file)
    {
        for (var i = 0; i < 100; i++, Thread.Sleep(100))
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } text)
                {
                    File.Delete(file);
                    return text;
                }
            }
            catch (IOException) { }
        }
        return "no result within 10 s";
    }

    /// <summary>What a plugin sees: talks to a small script through the same launcher the agent uses.</summary>
    private static string CheckPluginHost()
    {
        IPluginLauncher launcher = Environment.IsPrivilegedProcess ? new HostLauncher() : new DirectLauncher();
        var script = "$l=[Console]::In.ReadLine(); [Console]::Out.WriteLine(\"$l admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))\")";
        var spec = new LaunchSpec(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))],
            Environment.SystemDirectory);
        return Task.Run(async () =>
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var channel = await launcher.StartAsync(spec, limit.Token);
            await channel.WriteLineAsync("ping", limit.Token);
            return await channel.ReadLineAsync(limit.Token) ?? "no answer";
        }).GetAwaiter().GetResult();
    }

    /// <summary>Types into our own window, and only if it really has the focus.</summary>
    private static string CheckTyping()
    {
        const string sample = "DeskPanel äöü€ 123";
        using var form = new Form { Text = "DeskPanel Selbsttest", Width = 420, Height = 100, TopMost = true, StartPosition = FormStartPosition.CenterScreen };
        var box = new TextBox { Dock = DockStyle.Fill };
        form.Controls.Add(box);
        var result = "window did not get focus (not tested)";
        form.Shown += async (_, _) =>
        {
            // Windows only lets the foreground thread hand over focus, so borrow its input queue briefly.
            var other = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var own = GetCurrentThreadId();
            var attached = other != own && AttachThreadInput(own, other, true);
            SetForegroundWindow(form.Handle);
            form.Activate();
            if (attached) AttachThreadInput(own, other, false);
            box.Focus();
            await Task.Delay(500);
            if (GetForegroundWindow() == form.Handle)
            {
                InputSender.Type(sample);
                await Task.Delay(500);
                InputSender.Chord(HotkeyParser.Parse("ctrl+a"));
                await Task.Delay(200);
                result = box.Text == sample
                    ? $"ok, selection after ctrl+a: {box.SelectionLength}/{sample.Length}"
                    : $"mismatch: '{box.Text}'";
            }
            form.Close();
        };
        Application.Run(form);
        return result;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool value);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
