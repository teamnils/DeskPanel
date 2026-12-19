using System.Diagnostics;
using System.Runtime.InteropServices;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;
using DeckAgent.Core.Platform;
using DeckAgent.Core.Plugins;

namespace DeckAgent.Linux;

/// <summary>Headless Linux agent: the same server, editor and plugins as on Windows, no tray icon.</summary>
internal static class Program
{
    // Both languages sit next to each other here; the choice follows settings.json / the system language (see Lang).
    private static string T(string de, string en) => Lang.Current == "de" ? de : en;

    private static async Task<int> Main(string[] args)
    {
        var dataDir = Option(args, "--data-dir") ?? PlatformPaths.DataDir();
        Lang.Init(dataDir);
        if (Option(args, "--lang") is { } lang) { try { Lang.SetSetting(lang); } catch (ArgumentException) { Console.Error.WriteLine("--lang auto|de|en"); return 2; } }
        if (args.Contains("--help") || args.Contains("-h")) return Help();

        if (Option(args, "--autostart") is { } mode) return SetAutostart(mode == "on");
        if (args.Contains("--uninstall")) return Uninstall(dataDir, args.Contains("--yes"));

        Directory.CreateDirectory(dataDir);
        // Only one agent per user: the lock file stays locked while it runs.
        FileStream lockFile;
        try { lockFile = new FileStream(Path.Combine(dataDir, "agent.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { Console.Error.WriteLine(T("DeskPanel läuft bereits.", "DeskPanel is already running.")); return 0; }
        using var held = lockFile;

        try
        {
            Log.Init(dataDir);
            var store = new ConfigStore(dataDir);
            var config = store.LoadOrCreate();
            var loopback = args.Contains("--loopback");
            var pluginsDir = PlatformPaths.PluginsDir(dataDir);
            CopyBundledPlugins(pluginsDir);
            Log.Write($"agent starting on Linux, session={Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "unknown"}");

            var executor = new ActionExecutor(new LinuxActions());
            var server = new DeckServer(store, executor, new LinuxStatsSource(), LinuxActions.IsMicMuted,
                new ServerOptions { LoopbackOnly = loopback });
            await server.StartAsync();

            // On Linux the plugin process is the same user as the agent: no host process is needed.
            var plugins = new PluginManager(pluginsDir, store, new DirectLauncher());
            executor.RunPlugin = (a, ct) => plugins.RunActionAsync(a.Plugin ?? "", a.PluginAction ?? "", a.Params, ct);
            server.Plugins = plugins;
            _ = Task.Run(plugins.ReloadAsync);
            using var discovery = new DiscoveryResponder(config.DiscoveryPort, server.Port, loopback);

            // No native file dialog yet: the editor falls back to typing the path.
            var editor = new EditorServer(store, new IconStore(dataDir), executor, server.NavigateAsync,
                () => Task.FromResult<string?>(null), server);
            await editor.StartAsync(config.EditorPort);

            var url = editor.CreateLoginUrl();
            Console.WriteLine(T($"DeskPanel läuft. Editor: {url}", $"DeskPanel is running. Editor: {url}"));
            Console.WriteLine(T("Beenden mit Strg+C. Koppeln: im Editor 'Kopplung starten'.", "Quit with Ctrl+C. To pair: 'Start pairing' in the editor."));
            if (!args.Contains("--no-browser") && Tools.OnPath("xdg-open") && Environment.GetEnvironmentVariable("DISPLAY") is not null)
                Tools.Start("xdg-open", [url]);

            var done = new TaskCompletionSource();
            using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; done.TrySetResult(); });
            using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
            await done.Task;

            await editor.DisposeAsync();
            await plugins.DisposeAsync();
            await server.DisposeAsync();
            return 0;
        }
        catch (Exception e)
        {
            Log.Write($"fatal: {e}");
            Console.Error.WriteLine(T($"DeskPanel konnte nicht starten: {e.Message}", $"DeskPanel could not start: {e.Message}"));
            return 1;
        }
    }

    private static int Help()
    {
        Console.WriteLine(T(
            "deskpanel [--data-dir <ordner>] [--loopback] [--no-browser] [--lang auto|de|en]\n  --autostart on|off   Autostart-Eintrag (~/.config/autostart/deskpanel.desktop)\n  --uninstall [--yes]  Autostart und Konfiguration (~/.config/deskpanel) entfernen",
            "deskpanel [--data-dir <folder>] [--loopback] [--no-browser] [--lang auto|de|en]\n  --autostart on|off   autostart entry (~/.config/autostart/deskpanel.desktop)\n  --uninstall [--yes]  remove autostart and configuration (~/.config/deskpanel)"));
        return 0;
    }

    private static int SetAutostart(bool on)
    {
        // inside an AppImage the real file is $APPIMAGE; otherwise this program
        var exec = Environment.GetEnvironmentVariable("APPIMAGE") ?? Environment.ProcessPath ?? "deskpanel";
        if (on) Autostart.Enable($"\"{exec}\" --no-browser"); else Autostart.Disable();
        Console.WriteLine(on ? T("Autostart eingeschaltet.", "Autostart enabled.") : T("Autostart ausgeschaltet.", "Autostart disabled."));
        return 0;
    }

    private static int Uninstall(string dataDir, bool yes)
    {
        Autostart.Disable();
        if (!yes)
        {
            Console.Write(T($"{dataDir} (Konfiguration, Plugins, Logs) löschen? [j/N] ", $"Delete {dataDir} (configuration, plugins, logs)? [y/N] "));
            var answer = Console.ReadLine() ?? "";
            if (!answer.StartsWith('j') && !answer.StartsWith('J') && !answer.StartsWith('y') && !answer.StartsWith('Y'))
            {
                Console.WriteLine(T("Autostart entfernt, Daten bleiben.", "Autostart removed, your data stays."));
                return 0;
            }
        }
        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
        Console.WriteLine(T("Autostart und Konfiguration entfernt.", "Autostart and configuration removed."));
        return 0;
    }

    /// <summary>Bundled plugins are replaced on update, your own folders stay.</summary>
    private static void CopyBundledPlugins(string target)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "plugins");
        if (!Directory.Exists(bundled)) return;
        Directory.CreateDirectory(target);
        // Only these are ours; every other folder in the data folder belongs to the user.
        foreach (var folder in Directory.GetDirectories(bundled).Where(f => Path.GetFileName(f) is "beispiel" or "discord" or "obs" or "spiegel"))
        {
            var dest = Path.Combine(target, Path.GetFileName(folder));
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            CopyDirectory(folder, dest);
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(from)) CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
