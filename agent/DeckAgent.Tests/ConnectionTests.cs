using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

public sealed class ConnectionTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private readonly ConfigStore _store;

    private CancellationToken Ct => _timeout.Token;

    public ConnectionTests()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        Log.Init(_dir.Path);
    }

    public void Dispose() => _dir.Dispose();

    private string LogText()
    {
        using var stream = new FileStream(Path.Combine(_dir.Path, "logs", "agent.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(stream).ReadToEnd();
    }

    private async Task WaitForLog(string text)
    {
        while (!LogText().Contains(text)) await Task.Delay(100, Ct);
    }

    private async Task<DeckServer> Server(TimeSpan? silence = null)
    {
        var server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0, SilenceLimit = silence ?? TimeSpan.FromSeconds(6) });
        await server.StartAsync();
        return server;
    }

    private async Task<DeckClient> Phone(DeckServer server)
    {
        var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
        Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct));
        await phone.WaitForAsync("config", Ct);
        return phone;
    }

    [Fact]
    public async Task One_address_cannot_use_up_all_places_with_unfinished_logins()
    {
        await using var server = await Server();
        var idle = new List<System.Net.WebSockets.ClientWebSocket>();
        try
        {
            // The server waits for the login; these never send it.
            for (var i = 0; i < 3; i++)
            {
                var socket = new System.Net.WebSockets.ClientWebSocket();
                idle.Add(socket);
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
            }
            using var rejected = new System.Net.WebSockets.ClientWebSocket();
            await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(
                () => rejected.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct));
        }
        finally { foreach (var socket in idle) socket.Dispose(); }
        // Once they are gone, a phone gets in again.
        await Task.Delay(500, Ct);
        using var phone = await Phone(server);
    }

    [Fact]
    public async Task A_phone_that_stops_reading_is_cut_off_and_holds_up_nobody()
    {
        await using var server = await Server();
        using var stuck = await Phone(server);
        var page = new string('x', 32 * 1024);
        var waiting = new List<Task>();
        // More than the network buffers and the queue hold together.
        for (var i = 0; i < 1500; i++) waiting.Add(server.NavigateAsync(page));
        using var other = await Phone(server);
        await server.NavigateAsync("main");
        Assert.Equal("main", (await other.WaitForAsync("navigate", Ct)).GetProperty("page").GetString());
        await WaitForLog("the phone does not take messages");
        await Task.WhenAll(waiting).WaitAsync(Ct);
    }

    [Fact]
    public async Task A_phone_that_pinged_and_falls_silent_is_cut_off_with_the_reason_in_the_log()
    {
        await using var server = await Server(TimeSpan.FromSeconds(1));
        using var phone = await Phone(server);
        await phone.SendAsync(new { type = "screen", on = true }, Ct);
        await phone.SendAsync(new { type = "ping" }, Ct);
        await WaitForLog("silent for more than 1 s (no ping)");
        await WaitForLog("client disconnected");
    }

    [Fact]
    public async Task A_phone_with_its_screen_off_may_stay_silent_and_a_close_is_logged_with_its_code()
    {
        await using var server = await Server(TimeSpan.FromSeconds(1));
        using var phone = await Phone(server);
        await phone.SendAsync(new { type = "ping" }, Ct);
        await phone.SendAsync(new { type = "screen", on = false }, Ct);
        await Task.Delay(2500, Ct);
        Assert.DoesNotContain("client disconnected", LogText());
        await phone.CloseAsync(Ct);
        await WaitForLog("closed by the phone (1000");
    }
}
