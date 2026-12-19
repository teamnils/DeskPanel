using System.Text.Json;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Plugins;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

public sealed class PluginTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
    private ConfigStore _store = null!;
    private PluginManager _plugins = null!;

    private CancellationToken Ct => _timeout.Token;
    private string Root => Path.Combine(_dir.Path, "plugins");

    private static string Repo()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "DeskPanel.slnx"))) folder = folder.Parent;
        return folder.FullName;
    }

    public Task InitializeAsync()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        Directory.CreateDirectory(Path.Combine(Root, "beispiel"));
        foreach (var file in Directory.GetFiles(Path.Combine(Repo(), "plugins", "beispiel")))
            File.Copy(file, Path.Combine(Root, "beispiel", Path.GetFileName(file)));
        _plugins = new PluginManager(Root, _store, new DirectLauncher(),
            new PluginTimeouts(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(200)));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _plugins.DisposeAsync();
        for (var i = 0; i < 20; i++)
        {
            try { _dir.Dispose(); return; }
            catch (IOException) { await Task.Delay(200); } // the killed process may still hold its folder
        }
    }

    private void Script(string id, string body, string? manifestExtra = null)
    {
        var folder = Path.Combine(Root, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plugin.json"),
            $$"""{"schema":1,"id":"{{id}}","name":"{{id}}","version":"1","icon":"puzzle","run":{"file":"p.ps1"},"actions":[{"id":"go","name":"Go"}]{{manifestExtra}}}""");
        File.WriteAllText(Path.Combine(folder, "p.ps1"), body);
    }

    private void Enable(string id, Dictionary<string, string>? values = null, ActionDef? button = null)
    {
        var next = ConfigStore.Clone(_store.Current);
        next.Plugins[id] = new PluginConfig { Enabled = true, Values = values ?? [] };
        if (button is not null) next.Pages[0].Buttons[0].Action = button;
        _store.Save(next);
    }

    private JsonObject Describe(string id) => _plugins.Describe(_store.Current)
        .Select(p => JsonSerializer.SerializeToNode(p, ConfigStore.Json)!.AsObject()).Single(p => (string)p["id"]! == id);

    private async Task WaitUntil(Func<bool> done, string what)
    {
        for (var i = 0; i < 300; i++)
        {
            if (done()) return;
            await Task.Delay(100, Ct);
        }
        Assert.Fail("timed out waiting for " + what);
    }

    private static ActionDef Greet => new() { Type = ActionTypes.Plugin, Plugin = "beispiel", PluginAction = "gruss", Params = new() { ["text"] = "Grüß dich" } };

    [Fact]
    public async Task The_example_runs_reports_state_and_pushes_page_data()
    {
        JsonNode? data = null;
        _plugins.PageData += (page, d) => { if (page == "plugin:beispiel:main") data = d; };
        Enable("beispiel", new() { ["name"] = "Jörg" }, Greet);
        await _plugins.ReloadAsync();
        var button = _store.Current.Pages[0].Buttons[0].Id;

        await _plugins.RunActionAsync("beispiel", "gruss", Greet.Params, Ct);
        await WaitUntil(() => _plugins.States().GetValueOrDefault(button)?.Active == true, "button state");
        Assert.Contains("DeskPlugin", _plugins.PageHtml("plugin:beispiel:main"));
        _plugins.PageOpen("plugin:beispiel:main", true);
        await WaitUntil(() => (int?)data?["count"] == 1, "page data");
        Assert.Equal("Grüß dich, Jörg!", (string)data!["last"]!); // umlauts survive both directions
        // Data keeps coming without any request.
        var first = data;
        await WaitUntil(() => !ReferenceEquals(first, data), "pushed data");

        await _plugins.RunPageActionAsync("plugin:beispiel:main", "gruss", Ct);
        await WaitUntil(() => _plugins.States().GetValueOrDefault(button)?.Active == false, "toggled back");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.RunPageActionAsync("plugin:beispiel:main", "other", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.RunActionAsync("beispiel", "nope", null, Ct));
    }

    [Fact]
    public async Task Broken_plugins_are_reported_and_leave_the_others_alone()
    {
        Directory.CreateDirectory(Path.Combine(Root, "no-manifest"));
        Script("typo", "", ",\"setings\":[]");
        Script("widgetbad", "", ",\"widgets\":[{\"id\":\"go\",\"name\":\"W\",\"file\":\"missing.html\",\"w\":9,\"h\":1,\"actions\":[\"nope\"]}]");
        Directory.CreateDirectory(Path.Combine(Root, "escape"));
        File.WriteAllText(Path.Combine(Root, "escape", "plugin.json"),
            """{"schema":1,"id":"escape","name":"x","version":"1","icon":"nope","run":{"file":"..\\typo\\p.ps1"}}""");
        Script("dies", "[Console]::Out.WriteLine('{\"type\":\"ready\"}'); exit 1");
        Script("silent", "$null = [Console]::In.ReadLine(); [Console]::Out.WriteLine('{\"type\":\"ready\"}'); while ($null -ne [Console]::In.ReadLine()) { }");
        Enable("dies");
        Enable("silent");
        Enable("beispiel");
        await _plugins.ReloadAsync();

        Assert.NotEmpty((JsonArray)Describe("no-manifest")["errors"]!);
        Assert.Contains("setings", Describe("typo")["errors"]![0]!.GetValue<string>());
        Assert.Equal(3, ((JsonArray)Describe("widgetbad")["errors"]!).Count); // size, missing file, unknown action
        Assert.Equal(2, ((JsonArray)Describe("escape")["errors"]!).Count); // unknown icon and a file outside the folder
        await WaitUntil(() => ((string)Describe("dies")["status"]!).StartsWith("Fehler"), "crash status");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.RunActionAsync("silent", "go", null, Ct));
        Assert.Contains("antwortet nicht", error.Message);
        await _plugins.RunActionAsync("beispiel", "gruss", null, Ct);
    }

    [Fact]
    public async Task Touch_input_reaches_only_pages_that_declare_it_and_only_valid_values()
    {
        Script("touchy", """
            [Console]::Out.WriteLine('{"type":"ready"}')
            while ($null -ne ($l = [Console]::In.ReadLine())) {
              $m = $l | ConvertFrom-Json
              if ($m.type -eq 'input') { [Console]::Out.WriteLine((@{ type='status'; ok=$true; message="got $($m.kind) $($m.x) $($m.y)" } | ConvertTo-Json -Compress)) }
            }
            """, ",\"pages\":[{\"id\":\"in\",\"name\":\"In\",\"file\":\"p.ps1\",\"input\":true},{\"id\":\"no\",\"name\":\"No\",\"file\":\"p.ps1\"}]");
        Enable("touchy");
        await _plugins.ReloadAsync();
        await WaitUntil(() => (string)Describe("touchy")["status"]! == "Läuft", "ready");

        Assert.False(_plugins.RunPageInput("plugin:touchy:no", "tap", 0.5, 0.5, 0));
        Assert.False(_plugins.RunPageInput("plugin:touchy:in", "format", 0.5, 0.5, 0));
        Assert.False(_plugins.RunPageInput("plugin:touchy:in", "tap", 1.5, 0.5, 0));
        Assert.False(_plugins.RunPageInput("plugin:touchy:in", "tap", double.NaN, 0.5, 0));
        Assert.False(_plugins.RunPageInput("plugin:touchy:in", "scroll", 0.5, 0.5, 99));
        Assert.True(_plugins.RunPageInput("plugin:touchy:in", "tap", 0.25, 0.75, 0));
        await WaitUntil(() => ((string)Describe("touchy")["status"]!).StartsWith("got tap"), "input");
    }

    [Fact]
    public async Task A_widget_is_validated_placed_fed_and_may_only_trigger_its_actions()
    {
        await using var server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0 });
        server.Plugins = _plugins;
        await server.StartAsync();
        // A 4 x 2 widget on top, ordinary buttons below.
        var next = ConfigStore.Clone(_store.Current);
        next.Pin = "1234";
        next.Pages[0].Buttons.RemoveAll(b => b.Pos < 8);
        next.Pages[0].Buttons.Add(new ButtonDef { Id = "w1", Pos = 0, Widget = "plugin:beispiel:status", W = 4, H = 2 });
        next.Plugins["beispiel"] = new PluginConfig { Enabled = true };
        var icons = new IconStore(_dir.Path);
        Assert.Empty(ConfigValidator.Validate(next, icons.Exists));
        _store.Save(next);
        await _plugins.ReloadAsync();

        List<string> Problems(Action<DeckConfig> change)
        {
            var copy = ConfigStore.Clone(_store.Current);
            change(copy);
            return ConfigValidator.Validate(copy, icons.Exists);
        }
        Assert.NotEmpty(Problems(c => c.Pages[0].Buttons[0].Pos = 5));                       // covered by the widget
        Assert.NotEmpty(Problems(c => c.Pages[0].Buttons.Single(b => b.Id == "w1").Pos = 8)); // would leave the grid
        Assert.NotEmpty(Problems(c => c.Pages[0].Buttons.Single(b => b.Id == "w1").W = 5));
        Assert.NotEmpty(Problems(c => c.Pages[0].Buttons.Single(b => b.Id == "w1").Widget = "plugin:x:../y"));

        using var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
        Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct));
        var config = await phone.WaitForAsync("config", Ct);
        var placed = config.GetProperty("pages")[0].GetProperty("buttons").EnumerateArray().Single(b => b.GetProperty("id").GetString() == "w1");
        Assert.Equal((4, 2, "plugin:beispiel:status"), (placed.GetProperty("w").GetInt32(), placed.GetProperty("h").GetInt32(), placed.GetProperty("widget").GetString()));
        Assert.Equal("plugin:beispiel:status", config.GetProperty("pluginWidgets")[0].GetProperty("id").GetString());

        await phone.SendAsync(new { type = "screen", on = true }, Ct);
        await phone.SendAsync(new { type = "widgetHtml", widget = "plugin:beispiel:status" }, Ct);
        Assert.Contains("DeskPlugin", (await phone.WaitForAsync("widget", Ct)).GetProperty("html").GetString());

        // Not visible yet: the action is ignored.
        await phone.SendAsync(new { type = "widgetAction", widget = "plugin:beispiel:status", action = "gruss" }, Ct);
        await phone.SendAsync(new { type = "widgetsVisible", widgets = new[] { "plugin:beispiel:status" } }, Ct);
        var data = await phone.WaitForAsync("pluginData", Ct);
        Assert.Equal("plugin:beispiel:status", data.GetProperty("page").GetString());
        Assert.Equal(0, data.GetProperty("data").GetProperty("count").GetInt32());
        await phone.SendAsync(new { type = "widgetAction", widget = "plugin:beispiel:status", action = "gruss" }, Ct);
        while ((await phone.WaitForAsync("pluginData", Ct)).GetProperty("data").GetProperty("count").GetInt32() != 1) { }
        await phone.SendAsync(new { type = "widgetAction", widget = "plugin:beispiel:status", action = "format" }, Ct);
        Assert.Contains("nicht auslösen", (await phone.WaitForAsync("pageError", Ct)).GetProperty("error").GetString());

        // Hidden: nothing more arrives; shown again: the plugin sends everything again.
        await phone.SendAsync(new { type = "widgetsVisible", widgets = Array.Empty<string>() }, Ct);
        await Task.Delay(1500, Ct);
        await phone.SendAsync(new { type = "widgetsVisible", widgets = new[] { "plugin:beispiel:status" } }, Ct);
        while ((await phone.WaitForAsync("pluginData", Ct)).GetProperty("data").GetProperty("count").GetInt32() != 1) { }
    }

    [Fact]
    public async Task A_widget_gets_page_open_and_data_even_if_the_phone_was_there_first_and_again_after_a_reconnect()
    {
        await using var server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0 });
        server.Plugins = _plugins;
        await server.StartAsync();
        // Sends data only when told that its widget is open: what arrives on the phone proves the message got there.
        Script("echo", """
            [Console]::Out.WriteLine('{"type":"ready"}')
            while ($null -ne ($l = [Console]::In.ReadLine())) {
              $m = $l | ConvertFrom-Json
              if ($m.type -eq 'page') {
                $seen = "$($m.page) open=$($m.open)"
                [Console]::Out.WriteLine((@{ type='log'; message=$seen } | ConvertTo-Json -Compress))
                [Console]::Out.WriteLine((@{ type='status'; ok=$true; message=$seen } | ConvertTo-Json -Compress))
                if ($m.open) { [Console]::Out.WriteLine((@{ type='data'; page=$m.page; data=@{ got=$seen } } | ConvertTo-Json -Compress)) }
              }
            }
            """, ",\"widgets\":[{\"id\":\"now\",\"name\":\"W\",\"file\":\"w.html\",\"w\":4,\"h\":2}]");
        File.WriteAllText(Path.Combine(Root, "echo", "w.html"), "<p>w</p>");
        Enable("echo");
        const string view = "plugin:echo:now";

        async Task<DeckClient> Phone()
        {
            var phone = new DeckClient();
            await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
            Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct, "phone-1"));
            await phone.SendAsync(new { type = "screen", on = true }, Ct);
            await phone.SendAsync(new { type = "widgetsVisible", widgets = new[] { view } }, Ct);
            return phone;
        }
        async Task<string?> Got(DeckClient phone)
        {
            var message = await phone.WaitForAsync("pluginData", Ct);
            Assert.Equal(view, message.GetProperty("page").GetString());
            return message.GetProperty("data").GetProperty("got").GetString();
        }

        // The phone reconnects faster than the plugins start (agent restart).
        using var first = await Phone();
        await first.SendAsync(new { type = "ping" }, Ct);
        await first.WaitForAsync("pong", Ct);
        await _plugins.ReloadAsync();
        Assert.Equal("now open=True", await Got(first));

        // A new connection of the same phone, as after a short Wi-Fi drop.
        using var second = await Phone();
        Assert.Equal("now open=True", await Got(second));

        await second.SendAsync(new { type = "widgetsVisible", widgets = Array.Empty<string>() }, Ct);
        await WaitUntil(() => (string)Describe("echo")["status"]! == "now open=False", "widget closed");
    }

    [Fact]
    public async Task Plugin_commands_need_a_permission_and_events_reach_the_plugin()
    {
        await using var server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0 });
        server.Plugins = _plugins;
        await server.StartAsync();
        Script("pushy", """
            [Console]::Out.WriteLine('{"type":"ready"}')
            $seen = @()
            while ($null -ne ($l = [Console]::In.ReadLine())) {
              $m = $l | ConvertFrom-Json
              if ($m.type -eq 'action') {
                [Console]::Out.WriteLine('{"type":"toast","text":"hi"}')
                [Console]::Out.WriteLine('{"type":"toast","text":"again"}')
                [Console]::Out.WriteLine('{"type":"slot","icon":"bell","text":"neu"}')
                [Console]::Out.WriteLine('{"type":"look","button":"not-mine","color":"#ff0000"}')
                [Console]::Out.WriteLine((@{ type='result'; id=$m.id; ok=$true } | ConvertTo-Json -Compress))
              }
              elseif ($m.type -eq 'denied') { $seen += "$($m.command):$($m.reason)" }
              elseif ($m.type -eq 'event') { $seen += "$($m.event)=$($m.page)$($m.level)" }
              else { continue }
              [Console]::Out.WriteLine((@{ type='status'; ok=$true; message=($seen -join ' ') } | ConvertTo-Json -Compress))
            }
            """);
        Enable("pushy");
        await _plugins.ReloadAsync();
        var commands = new List<string>();
        _plugins.Command += c => commands.Add(JsonSerializer.Serialize(c));
        string Status() => (string)Describe("pushy")["status"]!;

        // Nothing is allowed by default.
        await _plugins.RunActionAsync("pushy", "go", null, Ct);
        await WaitUntil(() => Status().Contains("slot:permission"), "denied");
        Assert.Empty(commands);
        Assert.Null(_plugins.Slot());

        var next = ConfigStore.Clone(_store.Current);
        next.Plugins["pushy"].Allow = ["toast", "statusbar", "buttons", "events"];
        _store.Save(next);
        using var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
        Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct));
        await phone.SendAsync(new { type = "shown", page = "nonsense" }, Ct);
        await phone.SendAsync(new { type = "shown", page = "main" }, Ct);
        await phone.SendAsync(new { type = "battery", level = 55, charging = true }, Ct);
        await WaitUntil(() => Status().Contains("page=main") && Status().Contains("battery=55"), "events");
        Assert.DoesNotContain("nonsense", Status());
        Assert.DoesNotContain("app=", Status()); // needs its own permission

        await _plugins.RunActionAsync("pushy", "go", null, Ct);
        await WaitUntil(() => Status().Contains("look:invalid"), "answers");
        Assert.Contains("toast:rate", Status());
        Assert.Equal("hi", (await phone.WaitForAsync("command", Ct)).GetProperty("text").GetString());
        System.Text.Json.JsonElement state;
        do state = await phone.WaitForAsync("state", Ct);
        while (!state.TryGetProperty("slot", out _));
        Assert.Equal("neu", state.GetProperty("slot").GetProperty("text").GetString());

        // Taking the permission away removes what is shown.
        var off = ConfigStore.Clone(_store.Current);
        off.Plugins["pushy"].Allow = [];
        _store.Save(off);
        Assert.Null(_plugins.Slot());
    }

    [Fact]
    public async Task A_crashed_plugin_is_restarted()
    {
        var marker = Path.Combine(_dir.Path, "starts.txt");
        Script("again", $"Add-Content -Path '{marker}' -Value x; [Console]::Out.WriteLine('{{\"type\":\"ready\"}}'); exit 1");
        Enable("again");
        await _plugins.ReloadAsync();
        await WaitUntil(() => File.Exists(marker) && new FileInfo(marker).Length >= 6, "second start");
    }

    [Fact]
    public async Task A_listener_that_throws_neither_stops_the_restart_nor_reaches_the_agent()
    {
        Log.Init(_dir.Path);
        _plugins.StatesChanged += () => throw new InvalidOperationException("listener broke");
        _plugins.Changed += () => throw new InvalidOperationException("listener broke too");
        var marker = Path.Combine(_dir.Path, "starts.txt");
        Script("again", $"Add-Content -Path '{marker}' -Value x; [Console]::Out.WriteLine('{{\"type\":\"ready\"}}'); exit 1");
        Enable("again");
        await _plugins.ReloadAsync(); // raises both events: must not throw
        await WaitUntil(() => File.Exists(marker) && new FileInfo(marker).Length >= 9, "third start despite the failing listener");
        Assert.Contains("listener broke", string.Concat(Directory.GetFiles(Path.Combine(_dir.Path, "logs")).Select(File.ReadAllText)));
    }

    [Fact]
    public async Task Secrets_reach_the_plugin_but_neither_phone_editor_nor_log()
    {
        Log.Init(_dir.Path);
        Script("keeper", """
            $init = [Console]::In.ReadLine() | ConvertFrom-Json
            [Console]::Out.WriteLine('{"type":"ready"}')
            [Console]::Out.WriteLine((@{ type='log'; message="got $($init.settings.password)" } | ConvertTo-Json -Compress))
            [Console]::Out.WriteLine((@{ type='status'; ok=$true; message="pw $($init.settings.password)" } | ConvertTo-Json -Compress))
            while ($null -ne [Console]::In.ReadLine()) { }
            """, ",\"settings\":[{\"key\":\"password\",\"type\":\"secret\",\"label\":\"P\"}]");
        Enable("keeper", new() { ["password"] = "hunter2-secret" });
        await _plugins.ReloadAsync();
        await WaitUntil(() => (string)Describe("keeper")["status"]! == "pw ***", "scrubbed status");

        Assert.DoesNotContain("hunter2", Describe("keeper").ToJsonString());
        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(_store.Current.PublicView(_plugins.HasState), ConfigStore.Wire));
        var log = Directory.GetFiles(Path.Combine(_dir.Path, "logs")).Select(File.ReadAllText);
        Assert.DoesNotContain("hunter2", string.Concat(log));
    }

    [Fact]
    public async Task The_phone_gets_the_page_and_may_only_trigger_listed_actions()
    {
        await using var server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0 });
        server.Plugins = _plugins;
        await server.StartAsync();
        Enable("beispiel", button: Greet);
        await _plugins.ReloadAsync();

        using var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
        Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct));
        var config = await phone.WaitForAsync("config", Ct);
        Assert.Equal("plugin:beispiel:main", config.GetProperty("pluginPages")[0].GetProperty("id").GetString());
        Assert.True(config.GetProperty("pages")[0].GetProperty("buttons")[0].GetProperty("hasState").GetBoolean());
        Assert.DoesNotContain("Grüß dich", config.GetRawText()); // action values stay on the PC

        await phone.SendAsync(new { type = "screen", on = true }, Ct);
        await phone.SendAsync(new { type = "pluginPage", page = "plugin:beispiel:main" }, Ct);
        Assert.Contains("DeskPlugin", (await phone.WaitForAsync("pluginPage", Ct)).GetProperty("html").GetString());
        await phone.SendAsync(new { type = "pageAction", action = "format-disk" }, Ct);
        Assert.Contains("nicht auslösen", (await phone.WaitForAsync("pageError", Ct)).GetProperty("error").GetString());
        await phone.SendAsync(new { type = "pageAction", action = "gruss" }, Ct);
        while ((await phone.WaitForAsync("pluginData", Ct)).GetProperty("data").GetProperty("count").GetInt32() != 1) { }
    }
}
