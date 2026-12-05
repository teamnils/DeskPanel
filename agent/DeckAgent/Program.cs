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

        if (Option(args, "--selftest") is { } report) return SelfTest.Run(report);

        // Only one agent per desktop session, development copies included: two tray icons look alike.
        Mutex single;
        bool first;
        try { single = new Mutex(true, @"Local\DeskPanel.DeckAgent", out first); }
        // The running agent is elevated and this one is not: its lock cannot even be opened.
        catch (UnauthorizedAccessException) { return 0; }
        using var held = single;
        if (!first) return 0;

        try
        {
            Log.Init(dataDir);
            var store = new ConfigStore(dataDir);
            var config = store.LoadOrCreate();
            var loopback = args.Contains("--loopback");
            Log.Write($"agent starting, elevated={Environment.IsPrivilegedProcess}");

            var executor = new ActionExecutor(new WindowsActions());
            var server = new DeckServer(store, executor, new LhmStatsSource(),
                Audio.IsMicMuted, new ServerOptions { LoopbackOnly = loopback });
            Task.Run(server.StartAsync).GetAwaiter().GetResult();

            // Plugin code never runs elevated: the elevated agent goes through the host process.
            IPluginLauncher launcher = Environment.IsPrivilegedProcess ? new HostLauncher() : new DirectLauncher();
            var plugins = new PluginManager(Path.Combine(dataDir, "plugins"), store, launcher);
            executor.RunPlugin = (a, ct) => plugins.RunActionAsync(a.Plugin ?? "", a.PluginAction ?? "", a.Params, ct);
            server.Plugins = plugins;
            Task.Run(plugins.ReloadAsync);
            using var discovery = new DiscoveryResponder(config.DiscoveryPort, server.Port, loopback);

            var editor = new EditorServer(store, new IconStore(dataDir), executor, server.NavigateAsync,
                () => FilePicker.PickAsync(), server);
            Task.Run(() => editor.StartAsync(config.EditorPort)).GetAwaiter().GetResult();
            // For automated tests only. An elevated agent never writes a login link to disk.
            if (args.Contains("--write-editor-url") && !Environment.IsPrivilegedProcess)
                File.WriteAllText(Path.Combine(dataDir, "editor-url.txt"), editor.CreateLoginUrl());

            using (new ForegroundWatcher(exe => _ = server.ShowAppAsync(exe)))
                Application.Run(new TrayContext(dataDir, editor));
            Task.Run(async () =>
            {
                await editor.DisposeAsync();
                await plugins.DisposeAsync();
                await server.DisposeAsync();
            }).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e)
        {
            Log.Write($"fatal: {e}");
            MessageBox.Show($"DeckAgent konnte nicht starten:\n{e.Message}", "DeskPanel", MessageBoxButtons.OK, MessageBoxIcon.Error);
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

    public TrayContext(string dataDir, EditorServer editor)
    {
        var menu = new ContextMenuStrip();
        // The browser runs without admin rights; the link logs in once.
        void OpenEditor()
        {
            try { UserLauncher.ShellOpen(editor.CreateLoginUrl(), null); }
            catch (Exception e)
            {
                Log.Write($"could not open the editor: {e.Message}");
                MessageBox.Show($"Editor konnte nicht geöffnet werden:\n{e.Message}", "DeskPanel");
            }
        }
        menu.Items.Add("Editor öffnen", null, (_, _) => OpenEditor());
        // Opened through UserLauncher so the Explorer window is not elevated.
        menu.Items.Add("Log-Ordner öffnen", null, (_, _) => UserLauncher.ShellOpen(Path.Combine(dataDir, "logs"), null));
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());
        _icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "DeskPanel DeckAgent", ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => OpenEditor();
    }

    protected override void ExitThreadCore()
    {
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
