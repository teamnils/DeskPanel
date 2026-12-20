using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeckAgent.Core;

public sealed class DeckConfig
{
    public string Token { get; set; } = "";
    public string Pin { get; set; } = "";
    public int Port { get; set; } = 8765;
    public int DiscoveryPort { get; set; } = 8766;
    public int EditorPort { get; set; } = 8767;
    /// <summary>Closing the window of the desktop app only hides it.</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>Ask GitHub once a day whether a newer version exists. Nothing is downloaded.</summary>
    public bool UpdateCheck { get; set; } = true;
    /// <summary>Counts saves, so a stale editor tab cannot overwrite newer changes.</summary>
    public int Revision { get; set; }
    public string Accent { get; set; } = "#3ddc97";
    /// <summary>Where the phone gets its status data. Handed over during pairing, never part of PublicView.</summary>
    public string ChefUrl { get; set; } = "";
    public string ChefToken { get; set; } = "";
    public string StartPage { get; set; } = "main";
    /// <summary>The PC's own Wi-Fi for the phone. Like the other secrets never part of PublicView.</summary>
    public HotspotConfig Hotspot { get; set; } = new();
    /// <summary>Use a cable if the phone is plugged in and allows USB debugging.</summary>
    public bool Usb { get; set; } = true;
    public List<Page> Pages { get; set; } = [];
    /// <summary>Per installed plugin: enabled and its settings. Secrets stay in this admin-only file.</summary>
    public Dictionary<string, PluginConfig> Plugins { get; set; } = [];

    /// <summary>Plugin pages that are part of swiping; all others open by button only.</summary>
    public List<SwipePage> SwipePages { get; set; } = [];

    public ButtonDef? FindButton(string id) =>
        Pages.SelectMany(p => p.Buttons).FirstOrDefault(b => b.Id == id);

    /// <summary>What the phone gets: layout and looks only. Actions never leave the PC.</summary>
    /// <param name="hasState">Which plugin actions report a live state.</param>
    public object PublicView(Func<ActionDef, bool>? hasState = null, object? pluginPages = null, object? pluginWidgets = null) => new
    {
        type = "config",
        revision = Revision,
        accent = Accent,
        // Needed on the phone: the hidden exit has to work while the PC is off.
        pin = Pin,
        // Follows the editor without pairing again. The token stays here: this link is not encrypted.
        chefUrl = ChefUrl,
        startPage = StartPage,
        pluginPages,
        pluginWidgets,
        swipePages = SwipePages.Select(s => new { page = s.Page, position = s.Position }),
        pages = Pages.Select(p => new
        {
            id = p.Id,
            name = p.Name,
            folder = p.Folder,
            cols = p.Cols,
            rows = p.Rows,
            buttons = p.Buttons.Select(b => new
            {
                id = b.Id,
                pos = b.Pos,
                label = b.Label,
                color = b.Color,
                icon = b.Icon,
                hasState = b.Action.Type == ActionTypes.Mic || hasState?.Invoke(b.Action) == true,
                // A pure page switch: the phone can do it by itself, without waiting for the PC.
                target = b.Action.Type == ActionTypes.Page ? b.Action.Page : null,
                widget = b.Widget,
                w = b.Widget is null ? (int?)null : b.W ?? 1,
                h = b.Widget is null ? (int?)null : b.H ?? 1,
            }),
        }),
    };

    public static DeckConfig CreateDefault()
    {
        static ButtonDef B(string id, int pos, string label, string icon, ActionDef a) =>
            new() { Id = id, Pos = pos, Label = label, Icon = icon, Action = a };

        return new DeckConfig
        {
            Token = NewToken(),
            Pages =
            [
                new Page
                {
                    Id = "main", Name = Lang.T("Start"), Cols = 4, Rows = 3,
                    Buttons =
                    [
                        B("mic", 0, Lang.T("Mikro"), "set:mic", new() { Type = ActionTypes.Mic }),
                        B("prev", 1, Lang.T("Zurück"), "set:skip-back", new() { Type = ActionTypes.Media, Op = "prev" }),
                        B("play", 2, Lang.T("Play/Pause"), "set:play", new() { Type = ActionTypes.Media, Op = "playpause" }),
                        B("next", 3, Lang.T("Weiter"), "set:skip-forward", new() { Type = ActionTypes.Media, Op = "next" }),
                        B("voldown", 4, Lang.T("Leiser"), "set:volume-1", new() { Type = ActionTypes.Volume, Op = "down" }),
                        B("volup", 5, Lang.T("Lauter"), "set:volume-2", new() { Type = ActionTypes.Volume, Op = "up" }),
                        B("mute", 6, Lang.T("Stumm"), "set:volume-x", new() { Type = ActionTypes.Volume, Op = "mute" }),
                        B("lock", 7, Lang.T("Sperren"), "set:lock", new() { Type = ActionTypes.Lock }),
                        B("taskmgr", 8, Lang.T("Taskmanager"), "set:activity", new() { Type = ActionTypes.Hotkey, Keys = "ctrl+shift+esc" }),
                        B("browser", 9, Lang.T("Browser"), "set:globe", new() { Type = ActionTypes.Url, Url = "https://www.google.com" }),
                        B("notepad", 10, Lang.T("Editor"), "set:file-text", new() { Type = ActionTypes.Launch, Path = OperatingSystem.IsWindows() ? "notepad.exe" : Platform.LinuxParsers.DefaultTextEditor(Platform.Tools.OnPath) }),
                        B("test", 11, Lang.T("Test"), "set:check", new()
                        {
                            Type = ActionTypes.Command,
                            Command = OperatingSystem.IsWindows()
                                ? "Add-Content -Path \"$env:TEMP\\deskpanel-test.txt\" -Value (Get-Date -Format o)"
                                : "date -Iseconds >> \"${TMPDIR:-/tmp}/deskpanel-test.txt\"",
                        }),
                    ],
                },
            ],
        };
    }

    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
}

public sealed class Page
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>A folder is opened by a button and is not part of swiping.</summary>
    public bool Folder { get; set; }
    /// <summary>Exe names; the panel shows this page while one of them is in front.</summary>
    public List<string>? Apps { get; set; }
    public int Cols { get; set; } = 4;
    public int Rows { get; set; } = 3;
    public List<ButtonDef> Buttons { get; set; } = [];
}

public sealed class SwipePage
{
    /// <summary>"plugin:&lt;id&gt;:&lt;page&gt;".</summary>
    public string Page { get; set; } = "";
    /// <summary>Place in the swipe order, from 1; null: at the end.</summary>
    public int? Position { get; set; }
    /// <summary>Like Page.Apps.</summary>
    public List<string>? Apps { get; set; }
}

public sealed class ButtonDef
{
    public string Id { get; set; } = "";
    public int Pos { get; set; }
    public string Label { get; set; } = "";
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public ActionDef Action { get; set; } = new();
    /// <summary>"plugin:&lt;id&gt;:&lt;widget&gt;": this entry is a widget spanning W x H cells, not a button.</summary>
    public string? Widget { get; set; }
    public int? W { get; set; }
    public int? H { get; set; }
}

public static class ActionTypes
{
    public const string Hotkey = "hotkey", Launch = "launch", Url = "url", Media = "media",
        Volume = "volume", Mic = "mic", Text = "text", Command = "command", Multi = "multi",
        Page = "page", Lock = "lock", Plugin = "plugin";
}

public sealed class HotspotConfig
{
    public const int MinPassword = 8;

    /// <summary>Start it with the agent and keep it on.</summary>
    public bool Enabled { get; set; }
    public string Ssid { get; set; } = "DeskPanel";
    public string Password { get; set; } = "";
}

public sealed class PluginConfig
{
    public bool Enabled { get; set; }
    public Dictionary<string, string> Values { get; set; } = [];
    /// <summary>Permissions ticked in the editor (see Plugins.Permissions); nothing by default.</summary>
    public List<string> Allow { get; set; } = [];
}

public sealed class ActionDef
{
    public string Type { get; set; } = "";
    public string? Keys { get; set; }
    public string? Path { get; set; }
    public string? Args { get; set; }
    public string? Url { get; set; }
    public string? Op { get; set; }
    public int? Level { get; set; }
    public string? Text { get; set; }
    public string? Command { get; set; }
    public string? Page { get; set; }
    /// <summary>Microphone id; empty means the Windows default device.</summary>
    public string? Device { get; set; }
    public string? Plugin { get; set; }
    public string? PluginAction { get; set; }
    public Dictionary<string, string>? Params { get; set; }
    /// <summary>Pause before this step inside a multi action.</summary>
    public int DelayMs { get; set; }
    public List<ActionDef>? Steps { get; set; }
}

/// <summary>config.json with atomic writes and rolling backups.</summary>
public sealed class ConfigStore
{
    private const int BackupsToKeep = 10;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Compact JSON for the network.</summary>
    public static readonly JsonSerializerOptions Wire = new(Json) { WriteIndented = false };

    private readonly Lock _gate = new();

    public string DataDir { get; }
    public string FilePath => System.IO.Path.Combine(DataDir, "config.json");
    public DeckConfig Current { get; private set; } = new();
    public event Action<DeckConfig>? Changed;

    public ConfigStore(string dataDir)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(dataDir);
    }

    public DeckConfig LoadOrCreate()
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath))
            {
                Write(DeckConfig.CreateDefault());
                return Current;
            }
            // A broken file must not be overwritten silently: let the caller report it.
            var cfg = JsonSerializer.Deserialize<DeckConfig>(File.ReadAllText(FilePath), Json)
                      ?? throw new InvalidDataException("config.json is empty");
            if (cfg.Token.Length < 32) throw new InvalidDataException("token in config.json is missing or too short");
            UpgradeIconNames(cfg);
            return Current = cfg;
        }
    }

    // Configs written by the first version named icons without a "set:" prefix.
    private static void UpgradeIconNames(DeckConfig cfg)
    {
        var renamed = new Dictionary<string, string>
        {
            ["prev"] = "skip-back", ["next"] = "skip-forward", ["volume-down"] = "volume-1",
            ["volume-up"] = "volume-2", ["volume-off"] = "volume-x", ["file"] = "file-text",
        };
        foreach (var button in cfg.Pages.SelectMany(p => p.Buttons))
            if (button.Icon is { Length: > 0 } icon && !icon.Contains(':'))
                button.Icon = "set:" + renamed.GetValueOrDefault(icon, icon);
    }

    /// <summary>A deep copy: the live config is read by other threads and is never edited in place.</summary>
    public static DeckConfig Clone(DeckConfig cfg) =>
        JsonSerializer.Deserialize<DeckConfig>(JsonSerializer.SerializeToUtf8Bytes(cfg, Json), Json)!;

    public void Save(DeckConfig cfg)
    {
        lock (_gate)
        {
            cfg.Revision = Current.Revision + 1;
            Write(cfg);
        }
        Changed?.Invoke(cfg);
    }

    /// <summary>Saves only if nobody else saved since the given revision was read.</summary>
    public bool TrySave(DeckConfig cfg, int expectedRevision)
    {
        lock (_gate)
        {
            if (Current.Revision != expectedRevision) return false;
            cfg.Revision = expectedRevision + 1;
            Write(cfg);
        }
        Changed?.Invoke(cfg);
        return true;
    }

    private void Write(DeckConfig cfg)
    {
        var tmp = FilePath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, cfg, Json);
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(FilePath))
        {
            var backups = System.IO.Path.Combine(DataDir, "backups");
            Directory.CreateDirectory(backups);
            var backup = System.IO.Path.Combine(backups, $"config-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}.json");
            File.Replace(tmp, FilePath, backup);
            foreach (var old in Directory.GetFiles(backups, "config-*.json").OrderDescending().Skip(BackupsToKeep))
                File.Delete(old);
        }
        else
        {
            File.Move(tmp, FilePath);
        }
        Current = cfg;
    }
}
