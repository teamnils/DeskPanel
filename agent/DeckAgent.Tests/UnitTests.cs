using System.Net;
using System.Text.Json;
using DeckAgent.Core;
using DeckAgent.Core.Actions;

namespace DeckAgent.Tests;

internal sealed class FakeSystem : ISystemActions
{
    public readonly List<string> Calls = [];
    private void Add(string call) { lock (Calls) Calls.Add(call); }
    public void Chord(IReadOnlyList<Key> keys) => Add("chord " + string.Join("+", keys.Select(k => k.Vk.ToString("X2"))));
    public void TypeText(string text) => Add("type " + text);
    public void ShellOpen(string file, string? args) => Add($"open {file} {args}".TrimEnd());
    public void ToggleProgram(string file, string? args) => Add($"open {file} {args}".TrimEnd());
    public void RunPowerShell(string command) => Add("ps " + command);
    public void SetVolume(int percent) => Add("volume " + percent);
    public void ToggleMicMute(string? device) => Add(string.IsNullOrEmpty(device) ? "mic" : $"mic {device}");
    public void Lock() => Add("lock");
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("deskpanel-test-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public class ExampleFileTests
{
    [Fact]
    public void The_example_config_is_valid_once_a_pin_is_set_and_carries_no_secrets()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo!.FullName, "DeskPanel.slnx"))) repo = repo.Parent;
        var text = File.ReadAllText(Path.Combine(repo.FullName, "examples", "config.example.json"));
        var config = System.Text.Json.JsonSerializer.Deserialize<DeckConfig>(text, ConfigStore.Json)!;
        Assert.Equal("", config.Token + config.Pin + config.ChefUrl + config.ChefToken);
        config.Pin = "0000";
        Assert.Empty(ConfigValidator.Validate(config, _ => true));
    }
}

public class SecurityTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.0.50", true)]
    [InlineData("192.168.200.1", true)]
    [InlineData("::ffff:192.168.0.50", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.169.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("fe80::1", false)]
    public void Only_localhost_and_private_networks_are_allowed(string ip, bool allowed) =>
        Assert.Equal(allowed, IpFilter.IsAllowed(IPAddress.Parse(ip)));

    [Fact]
    public void Proofs_depend_on_token_and_direction()
    {
        var token = DeckConfig.NewToken();
        var client = Auth.ClientProof(token, "n", "c");
        Assert.True(Auth.Matches(client, client));
        Assert.False(Auth.Matches(client, Auth.ClientProof(DeckConfig.NewToken(), "n", "c")));
        Assert.NotEqual(client, Auth.ServerProof(token, "n", "c"));
        Assert.False(Auth.Matches(client, null));
    }

    [Fact]
    public void Repeated_failures_are_throttled_and_expire()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var throttle = new AuthThrottle(3, 60, () => now);
        for (var i = 0; i < 3; i++) throttle.Fail("a");
        Assert.True(throttle.IsBlocked("a"));
        Assert.False(throttle.IsBlocked("b"));
        now = now.AddSeconds(61);
        Assert.False(throttle.IsBlocked("a"));
    }
}

public class ConfigTests
{
    [Fact]
    public void Public_view_never_contains_actions_or_secrets()
    {
        var cfg = DeckConfig.CreateDefault();
        cfg.Pin = "4711";
        var json = JsonSerializer.Serialize(cfg.PublicView(), ConfigStore.Json);
        foreach (var secret in new[] { cfg.Token, "deskpanel-test.txt", "ctrl+shift+esc", "notepad.exe", "\"action\"" })
            Assert.DoesNotContain(secret, json);
        // The phone needs the PIN for its hidden exit, also while the PC is off.
        Assert.Contains("\"pin\":\"4711\"", JsonSerializer.Serialize(cfg.PublicView(), ConfigStore.Wire));
    }

    [Fact]
    public void Save_keeps_a_limited_number_of_backups_and_reloads()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        var cfg = store.LoadOrCreate();
        for (var i = 0; i < 15; i++)
        {
            cfg.Accent = $"#{i:000000}";
            store.Save(cfg);
        }
        Assert.Equal(10, Directory.GetFiles(Path.Combine(dir.Path, "backups")).Length);
        Assert.False(File.Exists(store.FilePath + ".tmp"));
        Assert.Equal("#000014", new ConfigStore(dir.Path).LoadOrCreate().Accent);
    }

    [Fact]
    public void Broken_config_is_reported_and_not_overwritten()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "config.json");
        File.WriteAllText(file, "{ not json");
        Assert.Throws<JsonException>(() => new ConfigStore(dir.Path).LoadOrCreate());
        Assert.Equal("{ not json", File.ReadAllText(file));
    }
}

public class ActionTests
{
    private static async Task<List<string>> Run(ActionDef action)
    {
        var fake = new FakeSystem();
        await new ActionExecutor(fake).ExecuteAsync(action, page => { fake.Calls.Add("page " + page); return Task.CompletedTask; });
        return fake.Calls;
    }

    [Fact]
    public async Task Every_action_type_reaches_the_system()
    {
        var multi = new ActionDef
        {
            Type = "multi",
            Steps =
            [
                new() { Type = "hotkey", Keys = "ctrl+shift+esc" },
                new() { Type = "launch", Path = "a.exe", Args = "-x", DelayMs = 20 },
                new() { Type = "url", Url = "https://example.org" },
                new() { Type = "media", Op = "playpause" },
                new() { Type = "volume", Op = "up" },
                new() { Type = "volume", Op = "set", Level = 30 },
                new() { Type = "mic" },
                new() { Type = "text", Text = "hi" },
                new() { Type = "command", Command = "Get-Date" },
                new() { Type = "page", Page = "p2" },
                new() { Type = "lock" },
            ],
        };
        Assert.Equal(
            ["chord 11+10+1B", "open a.exe -x", "open https://example.org/", "chord B3", "chord AF", "volume 30", "mic",
             "type hi", "ps Get-Date", "page p2", "lock"],
            await Run(multi));
    }

    [Theory]
    [InlineData("url", "file:///C:/Windows/System32/calc.exe")]
    [InlineData("url", "notaurl")]
    public async Task Url_action_accepts_only_web_links(string type, string url) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ActionDef { Type = type, Url = url }));

    [Theory]
    [InlineData("")]
    [InlineData("ctrl+nope")]
    [InlineData("f25")]
    public void Bad_hotkeys_are_refused(string combo) => Assert.Throws<FormatException>(() => HotkeyParser.Parse(combo));
}

public class ForegroundTests
{
    [Theory]
    [InlineData("notepad.exe", "Notepad", "x", "notepad.exe")]
    [InlineData("explorer.exe", "CabinetWClass", "Downloads", "explorer.exe")]
    [InlineData("explorer.exe", "Shell_TrayWnd", "", null)]
    [InlineData("explorer.exe", "Progman", "Program Manager", null)]
    [InlineData("LockApp.exe", "Windows.UI.Core.CoreWindow", "", null)]
    [InlineData("DeckAgent.exe", "#32770", "Programm wählen", null)]
    [InlineData("firefox.exe", "MozillaWindowClass", "DeskPanel Editor — Mozilla Firefox", null)]
    public void Shell_windows_and_our_own_are_not_an_app(string exe, string windowClass, string title, string? expected) =>
        Assert.Equal(expected, ForegroundWatcher.App(exe, windowClass, title));
}
