using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

internal sealed class FakeStats : IStatsSource
{
    public int Reads;
    public PcStats Read()
    {
        Interlocked.Increment(ref Reads);
        return new PcStats(new CpuStats(1, 2, 3), null, null);
    }
    public void Dispose() { }
}

public sealed class ServerTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeSystem _system = new();
    private readonly FakeStats _stats = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private ConfigStore _store = null!;
    private DeckServer _server = null!;

    private CancellationToken Ct => _timeout.Token;
    private Uri Url => new($"ws://127.0.0.1:{_server.Port}/ws");

    public async Task InitializeAsync()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        _server = new DeckServer(_store, new ActionExecutor(_system), _stats, device => device == "broken" ? throw new InvalidOperationException("no audio") : false,
            new ServerOptions { LoopbackOnly = true, Port = 0, AuthTimeout = TimeSpan.FromSeconds(1) });
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _dir.Dispose();
    }

    private async Task<DeckClient> LoginAsync()
    {
        var client = new DeckClient();
        await client.ConnectAsync(Url, Ct);
        Assert.True(await client.AuthenticateAsync(_store.Current.Token, Ct));
        await client.WaitForAsync("config", Ct);
        return client;
    }

    [Fact]
    public async Task The_app_in_front_selects_the_linked_page_and_only_the_page_id_is_sent()
    {
        var next = ConfigStore.Clone(_store.Current);
        next.Pages.Add(new Page { Id = "work", Name = "Arbeit", Apps = ["WinWord.exe"] });
        _store.Save(next);
        using var phone = await LoginAsync();
        await _server.ShowAppAsync("winword.exe");
        var shown = await phone.WaitForAsync("app", Ct);
        Assert.Equal("work", shown.GetProperty("page").GetString());
        Assert.DoesNotContain("winword", shown.GetRawText(), StringComparison.OrdinalIgnoreCase);
        await _server.ShowAppAsync("other.exe");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await phone.WaitForAsync("app", Ct)).TryGetProperty("page", out var p) ? p.ValueKind : System.Text.Json.JsonValueKind.Null);
        Assert.DoesNotContain("WinWord", System.Text.Json.JsonSerializer.Serialize(_store.Current.PublicView(), ConfigStore.Wire));
    }

    [Fact]
    public async Task Press_without_login_is_rejected_and_runs_nothing()
    {
        using var client = new DeckClient();
        await client.ConnectAsync(Url, Ct);
        await client.ReceiveAsync(Ct);
        await client.SendAsync(new { type = "press", id = "lock", seq = 1 }, Ct);
        Assert.Null(await client.ReceiveAsync(Ct));
        Assert.Equal((WebSocketCloseStatus)4001, client.CloseStatus);
        Assert.Empty(_system.Calls);
    }

    [Fact]
    public async Task Wrong_token_is_rejected_and_then_throttled()
    {
        for (var i = 0; i < 5; i++)
        {
            using var client = new DeckClient();
            await client.ConnectAsync(Url, Ct);
            Assert.False(await client.AuthenticateAsync(DeckConfig.NewToken(), Ct));
        }
        using var blocked = new DeckClient();
        var error = await Assert.ThrowsAsync<WebSocketException>(() => blocked.ConnectAsync(Url, Ct));
        Assert.Contains("429", error.Message);
    }

    [Fact]
    public async Task Silent_client_is_dropped_after_the_auth_timeout()
    {
        using var client = new DeckClient();
        await client.ConnectAsync(Url, Ct);
        await client.ReceiveAsync(Ct);
        Assert.Null(await client.ReceiveAsync(Ct));
        // Not 4001 ("unauthorized"): nobody was refused, a slow phone must not be told to pair again.
        Assert.Equal(WebSocketCloseStatus.NormalClosure, client.CloseStatus);
    }

    [Fact]
    public async Task Browser_origin_is_refused()
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "http://evil.example");
        var error = await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(Url, Ct));
        Assert.Contains("403", error.Message);
    }

    [Fact]
    public async Task Press_runs_the_configured_action_and_is_acknowledged()
    {
        using var client = await LoginAsync();
        await client.SendAsync(new { type = "press", id = "taskmgr", seq = 7 }, Ct);
        var ack = await client.WaitForAsync("ack", Ct);
        Assert.True(ack.GetProperty("ok").GetBoolean());
        Assert.Equal(7, ack.GetProperty("seq").GetInt32());
        Assert.Equal(["chord 11+10+1B"], _system.Calls);
    }

    [Fact]
    public async Task Unknown_ids_and_smuggled_commands_run_nothing()
    {
        using var client = await LoginAsync();
        await client.SendAsync(new { type = "press", id = "nope", seq = 1, command = "calc", action = new { type = "command", command = "calc" } }, Ct);
        var ack = await client.WaitForAsync("ack", Ct);
        Assert.False(ack.GetProperty("ok").GetBoolean());
        Assert.Empty(_system.Calls);
    }

    [Fact]
    public async Task Oversized_message_closes_the_connection()
    {
        using var client = await LoginAsync();
        await client.SendAsync(new { type = "press", id = new string('x', 10_000), seq = 1 }, Ct);
        while (await client.ReceiveAsync(Ct) is not null) { }
        Assert.Empty(_system.Calls);
    }

    [Fact]
    public async Task A_broken_microphone_does_not_hold_back_the_pc_values()
    {
        var next = ConfigStore.Clone(_store.Current);
        next.Pages[0].Buttons[0].Action = new() { Type = ActionTypes.Mic, Device = "broken" };
        _store.Save(next);
        using var client = await LoginAsync();
        await client.SendAsync(new { type = "screen", on = true }, Ct);
        var stats = (await client.WaitForAsync("stats", Ct)).ToString()!;
        // Old and new apps read these names.
        Assert.Contains("\"format\":2", stats);
        Assert.Contains("\"cpu\"", stats);
    }

    [Fact]
    public async Task Stats_are_read_only_while_the_screen_is_on()
    {
        using var client = await LoginAsync();
        await Task.Delay(2200, Ct);
        Assert.Equal(0, _stats.Reads);

        await client.SendAsync(new { type = "screen", on = true }, Ct);
        await client.WaitForAsync("stats", Ct);

        await client.SendAsync(new { type = "screen", on = false }, Ct);
        await Task.Delay(1500, Ct);
        var reads = _stats.Reads;
        await Task.Delay(2200, Ct);
        Assert.Equal(reads, _stats.Reads);
    }

    [Fact]
    public async Task Config_changes_are_pushed_live()
    {
        using var client = await LoginAsync();
        var cfg = _store.Current;
        cfg.Accent = "#ff0000";
        _store.Save(cfg);
        var pushed = await client.WaitForAsync("config", Ct);
        Assert.Equal("#ff0000", pushed.GetProperty("accent").GetString());
    }

    [Fact]
    public async Task Multi_action_with_page_switch_navigates_then_acknowledges()
    {
        var cfg = _store.Current;
        cfg.Pages[0].Buttons.Add(new ButtonDef
        {
            Id = "combo",
            Action = new()
            {
                Type = "multi",
                Steps = [new() { Type = "mic" }, new() { Type = "page", Page = "second", DelayMs = 50 }],
            },
        });
        _store.Save(cfg);
        using var client = await LoginAsync();
        await client.SendAsync(new { type = "press", id = "combo", seq = 1 }, Ct);
        Assert.Equal("second", (await client.WaitForAsync("navigate", Ct)).GetProperty("page").GetString());
        Assert.True((await client.WaitForAsync("ack", Ct)).GetProperty("ok").GetBoolean());
        Assert.Equal(["mic"], _system.Calls);
    }

    [Fact]
    public async Task Discovery_answers_with_the_server_port()
    {
        using var discovery = new DiscoveryResponder(0, _server.Port, loopbackOnly: true);
        var found = await DeckClient.DiscoverAsync(IPAddress.Loopback, discovery.Port, TimeSpan.FromSeconds(3));
        Assert.NotNull(found);
        Assert.Equal(_server.Port, JsonDocument.Parse(found.Value.Reply).RootElement.GetProperty("port").GetInt32());
        Assert.DoesNotContain(_store.Current.Token, found.Value.Reply);
    }
}
