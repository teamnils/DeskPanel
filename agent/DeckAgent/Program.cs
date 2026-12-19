using System.Diagnostics;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;
using DeckAgent.Core.Plugins;

namespace DeckAgent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Helper mode used to start things without admin rights (see UserLauncher).
        if (args is [UserLauncher.ShellExecSwitch, var payload]) return UserLauncher.RunShellExecHelper(payload);

        // Runs one plugin without admin rights (see HostLauncher).
        if (args is [HostLauncher.Switch, var pipe]) return HostLauncher.RunHost(pipe);

        ApplicationConfiguration.Initialize();
        if (args is [FilePicker.Switch, var resultFile]) return FilePicker.RunHelper(resultFile);
        if (args is [IconStore.ExtractSwitch, var program, var image]) return IconStore.RunExtractHelper(program, image);

        var dataDir = Option(args, "--data-dir")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeskPanel");

        Lang.Init(dataDir);
        if (Option(args, "--selftest") is { } report) return SelfTest.Run(report);

        // An agent that was started by a crashed one (see CrashGuard) waits for the dead one's lock.
        var restarts = CrashGuard.Restarts(ref args);
        Log.Init(dataDir);
        CrashGuard.Install(args, restarts);

        // Only one agent per desktop session, development copies included: two tray icons look alike.
        Mutex single;
        bool first;
        try { single = new Mutex(true, @"Local\DeskPanel.DeckAgent", out first); }
        // The running agent is elevated and this one is not: its lock cannot even be opened.
        catch (UnauthorizedAccessException) { return 0; }
        using var held = single;
        if (!first && restarts > 0) first = CrashGuard.TakeOver(single);
        if (!first) return 0;

        try
        {
            Log.Init(dataDir);
            var store = new ConfigStore(dataDir);
            var config = store.LoadOrCreate();
            var loopback = args.Contains("--loopback");
            Log.Write($"agent starting, elevated={Environment.IsPrivilegedProcess}");

            // Only for checking the restart after a crash by hand: a development run (--loopback) can be told to fail.
            if (loopback && Option(args, "--crash-after") is { } crashAfter && int.TryParse(crashAfter, out var seconds))
                _ = Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ => new Thread(() => throw new InvalidOperationException("test crash")).Start());

            var executor = new ActionExecutor(new WindowsActions());
            var server = new DeckServer(store, executor, new LhmStatsSource(),
                Audio.IsMicMuted, new ServerOptions { LoopbackOnly = loopback });
            Task.Run(server.StartAsync).GetAwaiter().GetResult();

            var hotspot = new HotspotService(store, new PowerShellHotspot(Path.Combine(AppContext.BaseDirectory, "hotspot.ps1")));
            server.Hotspot = hotspot;
            // A development run on this PC only must not switch the Wi-Fi on.
            if (!loopback) hotspot.Start();

            // Plugin code never runs elevated: the elevated agent goes through the host process.
            IPluginLauncher launcher = Environment.IsPrivilegedProcess ? new HostLauncher() : new DirectLauncher();
            var plugins = new PluginManager(Path.Combine(dataDir, "plugins"), store, launcher);
            executor.RunPlugin = (a, ct) => plugins.RunActionAsync(a.Plugin ?? "", a.PluginAction ?? "", a.Params, ct);
            server.Plugins = plugins;
            _ = Task.Run(plugins.ReloadAsync).ContinueWith(
                t => Log.WriteTo("crash.log", $"plugins could not be loaded: {t.Exception!.GetBaseException()}"),
                TaskContinuationOptions.OnlyOnFaulted);
            using var discovery = new DiscoveryResponder(config.DiscoveryPort, server.Port, loopback);

            var editor = new EditorServer(store, new IconStore(dataDir), executor, server.NavigateAsync,
                () => FilePicker.PickAsync(), server);
            Task.Run(() => editor.StartAsync(config.EditorPort)).GetAwaiter().GetResult();
            // For automated tests only. An elevated agent never writes a login link to disk.
            if (args.Contains("--write-editor-url") && !Environment.IsPrivilegedProcess)
                File.WriteAllText(Path.Combine(dataDir, "editor-url.txt"), editor.CreateLoginUrl());

            using (new ForegroundWatcher(exe => _ = server.ShowAppAsync(exe)))
                Application.Run(new TrayContext(dataDir, editor, server));
            Task.Run(async () =>
            {
                await editor.DisposeAsync();
                await hotspot.DisposeAsync();
                await plugins.DisposeAsync();
                await server.DisposeAsync();
            }).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e)
        {
            Log.Write($"fatal: {e}");
            Log.WriteTo("crash.log", $"fatal while starting: {e}");
            MessageBox.Show(Lang.F($"DeckAgent konnte nicht starten:\n{e.Message}"), "DeskPanel", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static string? Option(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;

    public TrayContext(string dataDir, EditorServer editor, DeckServer server)
    {
        var menu = new ContextMenuStrip();
        // The browser runs without admin rights; the link logs in once.
        void OpenEditor()
        {
            try { UserLauncher.ShellOpen(editor.CreateLoginUrl(), null); }
            catch (Exception e)
            {
                Log.Write($"could not open the editor: {e.Message}");
                MessageBox.Show(Lang.F($"Editor konnte nicht geöffnet werden:\n{e.Message}"), "DeskPanel");
            }
        }
        var openItem = menu.Items.Add("", null, (_, _) => OpenEditor());
        // Opened through UserLauncher so the Explorer window is not elevated.
        var logItem = menu.Items.Add("", null, (_, _) => UserLauncher.ShellOpen(Path.Combine(dataDir, "logs"), null));
        var exitItem = menu.Items.Add("", null, (_, _) => ExitThread());
        // The language can change while the agent runs (editor settings): the menu follows at once.
        void Texts()
        {
            openItem.Text = Lang.T("Editor öffnen");
            logItem.Text = Lang.T("Log-Ordner öffnen");
            exitItem.Text = Lang.T("Beenden");
        }
        Texts();
        _onLanguage = () => { if (menu.IsHandleCreated) menu.BeginInvoke(Texts); else Texts(); };
        Lang.Changed += _onLanguage;
        _icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "DeskPanel DeckAgent", ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => OpenEditor();
        // The tooltip says how the phone is connected. Events come from server threads.
        _ = menu.Handle;
        server.PathsChanged += () =>
        {
            if (menu.IsDisposed) return;
            menu.BeginInvoke(() =>
            {
                var paths = server.PhonePaths.Select(p => p == "hotspot" ? "Hotspot" : "WLAN").ToArray();
                _icon.Text = paths.Length == 0 ? "DeskPanel DeckAgent" : "DeskPanel: " + string.Join(", ", paths);
            });
        };
    }

    private readonly Action _onLanguage;

    protected override void ExitThreadCore()
    {
        Lang.Changed -= _onLanguage;
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
