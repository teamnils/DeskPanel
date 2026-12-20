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
        if (args is [AdbServerSwitch, var adbPath]) return RunAdbServer(adbPath);

        // Runs one plugin without admin rights (see HostLauncher).
        if (args is [HostLauncher.Switch, var pipe]) return HostLauncher.RunHost(pipe);

        ApplicationConfiguration.Initialize();
        if (args is [FilePicker.Switch, var resultFile]) return FilePicker.RunHelper(resultFile);
        if (args is [IconStore.ExtractSwitch, var program, var image]) return IconStore.RunExtractHelper(program, image);

        var dataDir = Option(args, "--data-dir")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeskPanel");

        Lang.Init(dataDir);
        if (Option(args, "--selftest") is { } report) return SelfTest.Run(report);
        // Called by the setup: puts the plugins that come with the program into the data folder.
        if (args.Contains("--install-plugins"))
        {
            Log.Init(dataDir);
            // A broken config only holds back updates that would need it; missing plugins are still installed.
            BundledPlugins.Install(Path.Combine(AppContext.BaseDirectory, "plugins"), Path.Combine(dataDir, "plugins"), () =>
            {
                var store = new ConfigStore(dataDir);
                store.LoadOrCreate();
                return store;
            });
            return 0;
        }

        // An agent that was started by a crashed one (see CrashGuard) waits for the dead one's lock.
        var restarts = CrashGuard.Restarts(ref args);
        Log.Init(dataDir);
        CrashGuard.Install(args, restarts);

        // For tests: an instance of its own never meets the installed agent. No UI at all with --headless.
        var instance = Option(args, "--instance") ?? "";
        if (!AppChannel.ValidInstance(instance)) return 2;
        var headless = args.Contains("--headless");
        // The desktop app next to this program. Only a test instance without admin rights may name another one.
        var appPath = Path.Combine(AppContext.BaseDirectory, "DeskPanel.exe");
        if (instance.Length > 0 && !Environment.IsPrivilegedProcess && Option(args, "--app-path") is { } testApp) appPath = testApp;

        // Only one agent per desktop session, development copies included: two tray icons look alike.
        Mutex single;
        bool first;
        try { single = new Mutex(true, @"Local\DeskPanel.DeckAgent" + AppChannel.Suffix(instance), out first); }
        // The running agent is elevated and this one is not: its lock cannot even be opened.
        catch (UnauthorizedAccessException) { return 0; }
        using var held = single;
        if (!first && restarts > 0) first = CrashGuard.TakeOver(single);
        if (!first)
        {
            if (args.Contains("--setup-browser"))
                MessageBox.Show(Lang.T("DeskPanel läuft schon. Öffne die Einrichtung über das Symbol im Infobereich („Einrichtung erneut starten“)."), "DeskPanel");
            return 0;
        }

        try
        {
            Log.Init(dataDir);
            var store = new ConfigStore(dataDir);
            // No settings yet means a first installation: only then the assistant shows up by itself.
            var fresh = !File.Exists(store.FilePath);
            var config = store.LoadOrCreate();
            if (fresh) SetupMarker.Set(dataDir);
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
            // A development run on this PC only leaves the adb server alone.
            var adb = Path.Combine(AppContext.BaseDirectory, "adb", "adb.exe");
            var usb = new UsbBridge(() => server.Port, () => store.Current.Usb, () => StartAdb(adb));
            server.Usb = usb;
            store.Changed += _ => usb.Refresh();
            if (!loopback) usb.Start();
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
                () => FilePicker.PickAsync(), server)
            {
                SetupHost = new SetupHost(dataDir),
                Updates = new NewerVersion(typeof(Program).Assembly.GetName().Version!),
            };
            // A random port: the app gets its link over the pipe, a browser from the tray.
            Task.Run(() => editor.StartAsync(0)).GetAwaiter().GetResult();
            // For automated tests only. An elevated agent never writes a login link to disk.
            if (args.Contains("--write-editor-url") && !Environment.IsPrivilegedProcess)
                File.WriteAllText(Path.Combine(dataDir, "editor-url.txt"), editor.CreateLoginUrl());

            using (new ForegroundWatcher(exe => _ = server.ShowAppAsync(exe)))
            {
                // Quit requests arrive on other threads: they are handed to this one.
                using var ui = new Control();
                _ = ui.Handle;
                var channel = new AppChannel(AppChannel.PipeName(instance), appPath, command => command switch
                {
                    "status" => new
                    {
                        version = typeof(Program).Assembly.GetName().Version?.ToString(3),
                        // Changes when the agent restarts: the app then logs its window in again.
                        port = editor.Port,
                        phones = server.PhonePaths,
                        language = Lang.Current,
                        closeToTray = store.Current.CloseToTray,
                        setupPending = SetupMarker.Pending(dataDir),
                    },
                    "link" => new { url = editor.CreateLoginUrl() },
                    "setup" => new { url = editor.CreateLoginUrl(setup: true) },
                    "quit" => Quit(ui),
                    _ => null,
                });
                var browserOnly = args.Contains("--setup-browser");
                var pending = !loopback && SetupMarker.Pending(dataDir);
                // Windows starts the agent; the agent starts the app, never with admin rights.
                var startApp = !headless && !loopback && !browserOnly && File.Exists(appPath);
                if (startApp) channel.ExpectApp();
                if (headless) Application.Run(new ApplicationContext());
                else
                {
                    if (startApp) _ = OpenAppAsync(channel, appPath, pending ? "--setup" : "--minimized");
                    Application.Run(new TrayContext(dataDir, editor, server, channel, appPath, browserOnly,
                        showSetup: browserOnly || (pending && !startApp)));
                }
                Task.Run(async () => await channel.DisposeAsync()).GetAwaiter().GetResult();
            }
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

    private static object Quit(Control ui)
    {
        // Shortly after the answer has gone out.
        _ = Task.Delay(200).ContinueWith(_ => ui.BeginInvoke(Application.ExitThread));
        return new { quitting = true };
    }

    private static Task<bool> OpenAppAsync(AppChannel channel, string appPath, string argument) =>
        AppChannel.StartWhenExplorerIsThereAsync(() =>
        {
            UserLauncher.ShellOpen(appPath, argument);
            channel.ExpectApp();
        }, tries: 30, TimeSpan.FromSeconds(2));

    private const string AdbServerSwitch = "--adb-server";

    // Only the adb the setup put next to the program (a protected folder), and never with admin rights.
    private static bool StartAdb(string adb)
    {
        if (!File.Exists(adb)) return false;
        UserLauncher.StartSelf(AdbServerSwitch, adb);
        return true;
    }

    private static int RunAdbServer(string adb)
    {
        if (Environment.IsPrivilegedProcess) return 1;
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(adb, "start-server")
        { UseShellExecute = false, CreateNoWindow = true });
        return 0;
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

    public TrayContext(string dataDir, EditorServer editor, DeckServer server, AppChannel channel, string appPath, bool browserOnly, bool showSetup)
    {
        var menu = new ContextMenuStrip();
        // The browser runs without admin rights; the link logs in once.
        void Open(bool setup)
        {
            try
            {
                // In the desktop app; in the browser if that is not there (or not wanted).
                if (!browserOnly && File.Exists(appPath))
                {
                    UserLauncher.ShellOpen(appPath, setup ? "--setup" : null);
                    BrowserIfTheAppStaysSilent(setup);
                }
                else UserLauncher.ShellOpen(editor.CreateLoginUrl(setup), null);
            }
            catch (Exception e)
            {
                Log.Write($"could not open the editor: {e.Message}");
                MessageBox.Show(Lang.F($"Editor konnte nicht geöffnet werden:\n{e.Message}"), "DeskPanel");
            }
        }
        // This menu is only there while the app does not talk to the agent. If starting it does not change
        // that, the pages open in the browser: nobody is locked out of the editor.
        void BrowserIfTheAppStaysSilent(bool setup)
        {
            var wait = new System.Windows.Forms.Timer { Interval = 8000 };
            wait.Tick += (_, _) =>
            {
                wait.Dispose();
                if (channel.AppPresent) return;
                Log.Write("the app did not answer: opening in the browser");
                try { UserLauncher.ShellOpen(editor.CreateLoginUrl(setup), null); }
                catch (Exception e) { Log.Write($"could not open the editor: {e.Message}"); }
            };
            wait.Start();
        }
        void OpenEditor() => Open(false);
        var openItem = menu.Items.Add("", null, (_, _) => OpenEditor());
        var setupItem = menu.Items.Add("", null, (_, _) => Open(true));
        // Opened through UserLauncher so the Explorer window is not elevated.
        var logItem = menu.Items.Add("", null, (_, _) => UserLauncher.ShellOpen(Path.Combine(dataDir, "logs"), null));
        var exitItem = menu.Items.Add("", null, (_, _) => ExitThread());
        // While the app runs, its icon is the only one.
        var presence = new System.Windows.Forms.Timer { Interval = 2000 };
        presence.Tick += (_, _) => _icon!.Visible = !channel.AppPresent;
        presence.Start();
        _presence = presence;
        // The language can change while the agent runs (editor settings): the menu follows at once.
        void Texts()
        {
            openItem.Text = Lang.T("Editor öffnen");
            setupItem.Text = Lang.T("Einrichtung erneut starten");
            logItem.Text = Lang.T("Log-Ordner öffnen");
            exitItem.Text = Lang.T("Beenden");
        }
        Texts();
        _onLanguage = () => { if (menu.IsHandleCreated) menu.BeginInvoke(Texts); else Texts(); };
        Lang.Changed += _onLanguage;
        _icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "DeskPanel DeckAgent", ContextMenuStrip = menu, Visible = !channel.AppPresent };
        _icon.DoubleClick += (_, _) => OpenEditor();
        // The tooltip says how the phone is connected. Events come from server threads.
        _ = menu.Handle;
        if (showSetup) menu.BeginInvoke(() => Open(true));
        server.PathsChanged += () =>
        {
            if (menu.IsDisposed) return;
            menu.BeginInvoke(() =>
            {
                var paths = server.PhonePaths.Select(p => p switch { "hotspot" => "Hotspot", "usb" => "USB", _ => "WLAN" }).ToList();
                if (server.Usb?.State == "unauthorized") paths.Add(Lang.T("USB: am Handy erlauben"));
                var text = paths.Count == 0 ? "DeskPanel DeckAgent" : "DeskPanel: " + string.Join(", ", paths);
                _icon.Text = text.Length > 63 ? text[..63] : text;
            });
        };
    }

    private readonly Action _onLanguage;
    private readonly System.Windows.Forms.Timer _presence;

    protected override void ExitThreadCore()
    {
        Lang.Changed -= _onLanguage;
        _presence.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
