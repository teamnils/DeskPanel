using System.Diagnostics;
using System.Globalization;
using System.Text;
using DeckAgent.Core.Actions;

namespace DeckAgent.Core.Platform;

/// <summary>Shown wherever a feature only exists on Windows so far. It reaches the phone as an ordinary action error.</summary>
public static class Unsupported
{
    public static string Message => Lang.T("Vorerst nur unter Windows");

    public static NotSupportedException Feature(string name) => new($"{name}: {Message}");
}

/// <summary>OS aware folders. Windows keeps %ProgramData%\DeskPanel, Linux uses the XDG config folder.</summary>
public static class PlatformPaths
{
    /// <param name="xdgConfigHome">for tests; default is the environment.</param>
    public static string DataDir(string? xdgConfigHome = null, string? home = null)
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeskPanel");
        return LinuxDataDir(xdgConfigHome, home);
    }

    /// <summary>$XDG_CONFIG_HOME/deskpanel, default ~/.config/deskpanel.</summary>
    public static string LinuxDataDir(string? xdgConfigHome = null, string? home = null) =>
        Path.Combine(ConfigHome(xdgConfigHome, home), "deskpanel");

    /// <summary>Plugins live next to the configuration on every OS, so the plugin.json schema needs no path changes.</summary>
    public static string PluginsDir(string dataDir) => Path.Combine(dataDir, "plugins");

    public static string AutostartFile(string? xdgConfigHome = null, string? home = null) =>
        Path.Combine(ConfigHome(xdgConfigHome, home), "autostart", "deskpanel.desktop");

    private static string ConfigHome(string? xdgConfigHome, string? home)
    {
        var config = xdgConfigHome ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(config) || !Path.IsPathRooted(config))
            config = Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return config;
    }
}

/// <summary>Pure text and command helpers, so they can be unit tested on any OS.</summary>
public static class LinuxParsers
{
    /// <summary>Volume in percent from <c>pactl get-sink-volume</c>: "Volume: front-left: 32768 /  50% / -18.06 dB, ...".</summary>
    public static int? PactlVolume(string output)
    {
        foreach (var part in output.Split('/', '\n'))
        {
            var t = part.Trim();
            if (t.EndsWith('%') && int.TryParse(t[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return Math.Clamp(v, 0, 100);
        }
        return null;
    }

    /// <summary>id and name of the real microphones in <c>pactl list short sources</c> (monitors of outputs are skipped).</summary>
    public static IReadOnlyList<(string Id, string Name)> PactlSources(string output) =>
        output.Split('\n').Select(l => l.Split('\t')).Where(f => f.Length >= 2 && !f[1].EndsWith(".monitor", StringComparison.Ordinal))
            .Select(f => (f[1].Trim(), f[1].Trim())).ToList();

    /// <summary>"Mute: yes" / "Mute: no" (also the German "Stumm: ja" of a localized pactl).</summary>
    public static bool? PactlMute(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var i = line.IndexOf(':');
            if (i < 0) continue;
            var value = line[(i + 1)..].Trim().ToLowerInvariant();
            if (value is "yes" or "ja") return true;
            if (value is "no" or "nein") return false;
        }
        return null;
    }

    /// <summary>xdotool key names, joined for one chord: "ctrl+shift+Escape".</summary>
    public static string XdotoolChord(IReadOnlyList<Key> keys) => string.Join('+', keys.Select(XdotoolKey));

    public static string XdotoolKey(Key key) => key.Vk switch
    {
        0x11 => "ctrl", 0x10 => "shift", 0x12 => "alt", 0xA5 => "ISO_Level3_Shift", 0x5B => "super",
        0x0D => "Return", 0x1B => "Escape", 0x09 => "Tab", 0x20 => "space", 0x08 => "BackSpace",
        0x14 => "Caps_Lock", 0x13 => "Pause", 0x2C => "Print", 0x5D => "Menu",
        0x2D => "Insert", 0x2E => "Delete", 0x24 => "Home", 0x23 => "End", 0x21 => "Prior", 0x22 => "Next",
        0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
        0xBB => "plus", 0xBC => "comma", 0xBD => "minus", 0xBE => "period",
        0xB0 => "XF86AudioNext", 0xB1 => "XF86AudioPrev", 0xB3 => "XF86AudioPlay",
        0xAD => "XF86AudioMute", 0xAE => "XF86AudioLowerVolume", 0xAF => "XF86AudioRaiseVolume",
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => char.ToLowerInvariant((char)key.Vk).ToString(),
        >= 0x70 and <= 0x87 => "F" + (key.Vk - 0x70 + 1),
        _ => throw new FormatException($"key 0x{key.Vk:X2} has no Linux name"),
    };

    /// <summary>Share of non-idle time between two first lines of /proc/stat.</summary>
    public static float? CpuLoad(string before, string after)
    {
        static (long total, long idle)? Read(string line)
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 5 || f[0] != "cpu") return null;
            var v = f.Skip(1).Select(x => long.TryParse(x, out var n) ? n : 0).ToArray();
            var idle = v[3] + (v.Length > 4 ? v[4] : 0);
            return (v.Take(8).Sum(), idle);
        }
        if (Read(before) is not { } a || Read(after) is not { } b || b.total <= a.total) return null;
        return 100f * (1f - (float)(b.idle - a.idle) / (b.total - a.total));
    }

    /// <summary>Used and total RAM in GB from /proc/meminfo.</summary>
    public static (float Used, float Total)? Meminfo(string text)
    {
        long? total = null, available = null;
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2 || !long.TryParse(f[1], out var kb)) continue;
            if (f[0] == "MemTotal:") total = kb;
            else if (f[0] == "MemAvailable:") available = kb;
        }
        if (total is null || available is null) return null;
        const float gb = 1024f * 1024f;
        return ((total.Value - available.Value) / gb, total.Value / gb);
    }

    /// <summary>The autostart entry.</summary>
    public static string DesktopEntry(string exec, string name = "DeskPanel") =>
        $"[Desktop Entry]\nType=Application\nName={name}\nComment=DeskPanel agent\nExec={exec}\nTerminal=false\nX-GNOME-Autostart-enabled=true\n";

    /// <summary>First program of the list that exists on PATH; used for the default "Editor" button.</summary>
    public static string DefaultTextEditor(Func<string, bool> exists) =>
        new[] { "gnome-text-editor", "gedit", "kate", "mousepad", "xed", "pluma" }.FirstOrDefault(exists) ?? "xdg-open";
}

/// <summary>Runs small helper programs (pactl, xdotool, wmctrl, xdg-open) without a shell.</summary>
public static class Tools
{
    public static bool OnPath(string program)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
            if (File.Exists(Path.Combine(dir, program))) return true;
        return false;
    }

    public static (int Exit, string Output) Run(string program, IEnumerable<string> args, int timeoutMs = 5000)
    {
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        // an English pactl output is easier to read than a translated one
        info.Environment["LC_ALL"] = "C";
        foreach (var a in args) info.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(info) ?? throw new InvalidOperationException(Lang.F($"{program} startet nicht")); }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException(Lang.F($"{program} fehlt")); }
        using (process)
        {
            var output = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) output.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            if (!process.WaitForExit(timeoutMs)) { try { process.Kill(true); } catch (InvalidOperationException) { } throw new TimeoutException(Lang.F($"{program} antwortet nicht")); }
            process.WaitForExit();
            return (process.ExitCode, output.ToString());
        }
    }

    /// <summary>Starts a program and does not wait for it.</summary>
    public static void Start(string program, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        try { Process.Start(info)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException(Lang.F($"{program} fehlt")); }
    }
}

/// <summary>Desktop actions on Linux: pactl (PulseAudio / PipeWire), xdotool and wmctrl (X11), xdg-open.</summary>
public sealed class LinuxActions : ISystemActions
{
    private static bool Wayland => string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    private static void NeedX11(string what)
    {
        if (Wayland) throw Unsupported.Feature(Lang.F($"{what} unter Wayland"));
        if (!Tools.OnPath("xdotool")) throw new InvalidOperationException(Lang.T("xdotool fehlt (sudo apt install xdotool)"));
    }

    public void Chord(IReadOnlyList<Key> keys)
    {
        NeedX11(Lang.T("Tastenkürzel"));
        Tools.Run("xdotool", ["key", "--clearmodifiers", LinuxParsers.XdotoolChord(keys)]);
    }

    public void TypeText(string text)
    {
        NeedX11(Lang.T("Text tippen"));
        Tools.Run("xdotool", ["type", "--delay", "8", "--", text], 30_000);
    }

    public void ShellOpen(string file, string? args) =>
        Tools.Start("xdg-open", [file]);

    public void ToggleProgram(string file, string? args)
    {
        // raise a running window of that program (X11 with wmctrl), otherwise start it
        if (!Wayland && Tools.OnPath("wmctrl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (Tools.Run("wmctrl", ["-x", "-a", name]).Exit == 0) return;
        }
        var parts = string.IsNullOrWhiteSpace(args) ? [] : args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Tools.Start(file, parts);
    }

    // "command" buttons run in the shell of this OS (the name of the action method is historic)
    public void RunPowerShell(string command) => Tools.Start("/bin/sh", ["-c", command]);

    public void SetVolume(int percent) =>
        Tools.Run("pactl", ["set-sink-volume", "@DEFAULT_SINK@", $"{Math.Clamp(percent, 0, 100)}%"]);

    public void ToggleMicMute(string? device) =>
        Tools.Run("pactl", ["set-source-mute", string.IsNullOrEmpty(device) ? "@DEFAULT_SOURCE@" : device, "toggle"]);

    public void Lock()
    {
        if (Tools.Run("loginctl", ["lock-session"]).Exit != 0) throw new InvalidOperationException(Lang.T("Sperren fehlgeschlagen (loginctl lock-session)"));
    }

    public static IReadOnlyList<(string Id, string Name)> Microphones()
    {
        try
        {
            var r = Tools.Run("pactl", ["list", "short", "sources"]);
            return r.Exit == 0 ? LinuxParsers.PactlSources(r.Output) : [];
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException) { return []; }
    }

    /// <summary>null when pactl or the microphone is missing.</summary>
    public static bool? IsMicMuted(string? device)
    {
        try
        {
            var r = Tools.Run("pactl", ["get-source-mute", string.IsNullOrEmpty(device) ? "@DEFAULT_SOURCE@" : device]);
            return r.Exit == 0 ? LinuxParsers.PactlMute(r.Output) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException) { return null; }
    }
}

/// <summary>CPU load, RAM, disk from /proc. No GPU and no temperatures yet.</summary>
public sealed class LinuxStatsSource : IStatsSource
{
    private string? _lastCpu;

    public PcStats Read()
    {
        float? load = null;
        try
        {
            var now = File.ReadLines("/proc/stat").First();
            if (_lastCpu is not null) load = LinuxParsers.CpuLoad(_lastCpu, now);
            _lastCpu = now;
        }
        catch (IOException) { }

        RamStats? ram = null;
        try { if (LinuxParsers.Meminfo(File.ReadAllText("/proc/meminfo")) is { } m) ram = new RamStats(m.Used, m.Total); }
        catch (IOException) { }

        DiskStats? disk = null;
        try
        {
            var root = new DriveInfo("/");
            const float gb = 1024f * 1024f * 1024f;
            disk = new DiskStats((root.TotalSize - root.AvailableFreeSpace) / gb, root.TotalSize / gb);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        var stats = new PcStats(new CpuStats(load, null, null), null, ram, disk);
        var why = PcStats.Reasons(stats, "wait", "unsupported", "unsupported", null, null);
        return stats with { Why = why };
    }

    public void Dispose() { }
}

/// <summary>~/.config/autostart/deskpanel.desktop</summary>
public static class Autostart
{
    public static void Enable(string exec, string? file = null)
    {
        file ??= PlatformPaths.AutostartFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, LinuxParsers.DesktopEntry(exec));
    }

    public static void Disable(string? file = null)
    {
        file ??= PlatformPaths.AutostartFile();
        if (File.Exists(file)) File.Delete(file);
    }
}
