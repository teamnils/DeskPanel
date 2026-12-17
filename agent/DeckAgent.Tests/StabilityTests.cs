using System.Net;
using System.Net.WebSockets;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

/// <summary>What keeps the dock reachable: the heartbeat, phone reports, logins that must not lock the phone out.</summary>
public sealed class StabilityTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private ConfigStore _store = null!;
    private DeckServer _server = null!;
    private string _apk = "";

    private CancellationToken Ct => _timeout.Token;
    private Uri Url => new($"ws://127.0.0.1:{_server.Port}/ws");

    public async Task InitializeAsync()
    {
        Log.Init(_dir.Path);
        _apk = Path.Combine(_dir.Path, "DeskPanel.apk");
        await File.WriteAllBytesAsync(_apk, [1, 2, 3, 4, 5]);
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        _server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0, AuthTimeout = TimeSpan.FromMilliseconds(500), ApkPath = _apk });
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _dir.Dispose();
    }

    private async Task<DeckClient> LoginAsync(string? device = null)
    {
        var client = new DeckClient();
        await client.ConnectAsync(Url, Ct);
        Assert.True(await client.AuthenticateAsync(_store.Current.Token, Ct, device));
        await client.WaitForAsync("config", Ct);
        return client;
    }

    private string LogFile(string name) => Path.Combine(_dir.Path, "logs", name);

    /// <summary>The agent may be writing the log right now.</summary>
    private string Read(string name)
    {
        using var stream = new FileStream(LogFile(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    private async Task<string> WaitForLogAsync(string name, string text)
    {
        for (var i = 0; i < 100; i++)
        {
            if (File.Exists(LogFile(name)) && Read(name) is var content && content.Contains(text)) return content;
            await Task.Delay(50, Ct);
        }
        throw new Xunit.Sdk.XunitException($"'{text}' did not appear in {name}");
    }

    [Fact]
    public async Task The_heartbeat_is_answered_at_once()
    {
        using var phone = await LoginAsync();
        await phone.SendAsync(new { type = "ping" }, Ct);
        await phone.WaitForAsync("pong", Ct);
    }

    [Fact]
    public async Task What_the_phone_reports_ends_up_in_the_phone_log_cleaned_up()
    {
        using var phone = await LoginAsync();
        await phone.SendAsync(new
        {
            type = "report", kind = "crash 1/2", at = 1_765_980_000_000L,
            text = "thread main: java.lang.IllegalStateException: boom\n\tat local.deskpanel.Panel.start(Panel.kt:1)\u0007\u001b[31m",
        }, Ct);
        var log = await WaitForLogAsync("phone.log", "IllegalStateException");
        Assert.Contains("[crash 1/2]", log);
        Assert.Contains("Panel.start(Panel.kt:1)", log);
        Assert.DoesNotContain('\u0007', log);
        Assert.DoesNotContain('\u001b', log);
        // the agent's own log only mentions that something was reported
        Assert.DoesNotContain("IllegalStateException", Read("agent.log"));
    }

    [Fact]
    public async Task A_flood_of_reports_is_limited()
    {
        using var phone = await LoginAsync();
        for (var i = 0; i < 100; i++) await phone.SendAsync(new { type = "report", kind = "event", text = $"flood-{i}" }, Ct);
        await phone.SendAsync(new { type = "ping" }, Ct);
        await phone.WaitForAsync("pong", Ct);
        var written = Read("phone.log").Split("flood-").Length - 1;
        Assert.InRange(written, 1, 40);
    }

    [Fact]
    public async Task Phones_that_hang_up_during_the_login_are_never_locked_out()
    {
        // A phone with a bad moment of its Wi-Fi opens and drops connections without ever answering.
        for (var i = 0; i < 8; i++)
        {
            using var half = new DeckClient();
            await half.ConnectAsync(Url, Ct);
            await half.ReceiveAsync(Ct);
            await half.CloseAsync(Ct);
        }
        for (var i = 0; i < 3; i++)
        {
            using var silent = new DeckClient();
            await silent.ConnectAsync(Url, Ct);
            await silent.ReceiveAsync(Ct);
            await Task.Delay(700, Ct); // beyond the auth timeout
        }
        using var phone = await LoginAsync(); // still welcome: no 429
        Assert.Contains("not completed", Read("agent.log"));
    }

    [Fact]
    public async Task A_wrong_token_still_counts_as_a_failed_login()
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
    public async Task A_phone_that_connects_again_replaces_its_old_connection()
    {
        using var first = await LoginAsync("install-a");
        using var other = await LoginAsync("install-b"); // another phone is left alone
        using var second = await LoginAsync("install-a");

        // The old connection of the same installation is over; the others still work.
        Task<bool> Ends(DeckClient c) => Task.Run(async () =>
        {
            try { while (await c.ReceiveAsync(Ct) is not null) { } return true; }
            catch (WebSocketException) { return true; }
        });
        Assert.True(await Ends(first).WaitAsync(TimeSpan.FromSeconds(5), Ct));
        await other.SendAsync(new { type = "ping" }, Ct);
        await other.WaitForAsync("pong", Ct);
        await second.SendAsync(new { type = "ping" }, Ct);
        await second.WaitForAsync("pong", Ct);
        Assert.Contains("replaced", Read("agent.log"));
    }

    [Fact]
    public async Task A_message_that_makes_the_agent_stumble_does_not_end_the_connection()
    {
        using var phone = await LoginAsync();
        await phone.SendAsync(new { type = "pluginPage", page = 12 }, Ct);      // wrong type
        await phone.SendAsync(new { type = "widgetsVisible", widgets = new object[] { 1, null!, "x" } }, Ct);
        await phone.SendAsync(new { type = "press", id = "x", seq = "not a number" }, Ct);
        await phone.SendAsync(new { type = "ping" }, Ct);
        await phone.WaitForAsync("pong", Ct);
    }

    [Fact]
    public async Task The_app_may_be_downloaded_with_the_browser_for_a_while_after_the_phone_asked_for_its_update()
    {
        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{_server.Port}/app";
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url, Ct)).StatusCode);

        using var phone = await LoginAsync();
        await phone.SendAsync(new { type = "update" }, Ct);
        await phone.WaitForAsync("updateInfo", Ct); // refused (not a signed app), but the download is open now

        var download = await http.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal([1, 2, 3, 4, 5], await download.Content.ReadAsByteArrayAsync(Ct));
    }
}

public sealed class CrashGuardTests
{
    [Fact]
    public void The_restart_switch_is_read_and_removed_from_the_arguments()
    {
        string[] args = ["--loopback", "--data-dir", "x", "--restarted", "2"];
        Assert.Equal(2, CrashGuard.Restarts(ref args));
        Assert.Equal(["--loopback", "--data-dir", "x"], args);

        args = ["--restarted"];
        Assert.Equal(1, CrashGuard.Restarts(ref args));
        Assert.Empty(args);

        args = ["--loopback"];
        Assert.Equal(0, CrashGuard.Restarts(ref args));
        Assert.Equal(["--loopback"], args);

        args = ["--restarted", "99"];
        Assert.Equal(CrashGuard.MaxChain, CrashGuard.Restarts(ref args));
    }

    [Fact]
    public void A_crash_starts_the_next_agent_with_the_same_arguments_but_only_a_few_times_in_a_row()
    {
        var started = new List<System.Diagnostics.ProcessStartInfo>();
        var before = CrashGuard.Launch;
        CrashGuard.Launch = started.Add;
        try
        {
            string[] args = ["--loopback", "--data-dir", "d"];
            Assert.True(CrashGuard.StartNext(args, 0, TimeSpan.FromSeconds(30)));
            Assert.Equal(["--loopback", "--data-dir", "d", "--restarted", "1"], started[0].ArgumentList);
            Assert.True(CrashGuard.StartNext(args, 2, TimeSpan.FromSeconds(3)));
            Assert.Equal("3", started[1].ArgumentList[^1]);
            // a crash loop ends: Task Scheduler is the fallback
            Assert.False(CrashGuard.StartNext(args, 3, TimeSpan.FromSeconds(3)));
            // an agent that ran for a while was healthy: the chain starts over
            Assert.True(CrashGuard.StartNext(args, 3, TimeSpan.FromMinutes(20)));
            Assert.Equal("1", started[2].ArgumentList[^1]);
            Assert.Equal(3, started.Count);
        }
        finally { CrashGuard.Launch = before; }
    }

    [Fact]
    public void The_new_agent_takes_over_the_lock_of_the_crashed_one()
    {
        var name = @"Local\DeskPanel.Test." + Guid.NewGuid().ToString("N");
        var holding = new ManualResetEventSlim();
        // The "crashed agent": takes the lock and ends without releasing it.
        var thread = new Thread(() => { _ = new Mutex(true, name); holding.Set(); });
        thread.Start();
        holding.Wait();
        thread.Join();
        using var mine = new Mutex(false, name);
        Assert.True(CrashGuard.TakeOver(mine, TimeSpan.FromSeconds(5)));

        // Another agent that is alive and keeps the lock: no takeover.
        var name2 = @"Local\DeskPanel.Test." + Guid.NewGuid().ToString("N");
        var held = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var alive = new Mutex(true, name2);
            held.Set();
            release.Wait();
            alive.ReleaseMutex();
        });
        owner.Start();
        held.Wait();
        using var second = new Mutex(false, name2);
        Assert.False(CrashGuard.TakeOver(second, TimeSpan.FromMilliseconds(300)));
        release.Set();
        owner.Join();
    }
}

public sealed class StatsPollingTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeStats _stats = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private ConfigStore _store = null!;
    private DeckServer _server = null!;
    private CancellationToken Ct => _timeout.Token;

    public async Task InitializeAsync()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        _server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), _stats, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0 });
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _dir.Dispose();
    }

    [Fact]
    public async Task The_pc_values_are_read_and_sent_only_while_the_phone_shows_them()
    {
        using var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{_server.Port}/ws"), Ct);
        Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct));
        await phone.WaitForAsync("config", Ct);
        await phone.SendAsync(new { type = "screen", on = true }, Ct);

        // An app that never says anything (older versions) keeps getting them.
        await phone.WaitForAsync("stats", Ct);

        await phone.SendAsync(new { type = "watch", stats = false }, Ct);
        await Task.Delay(300, Ct);
        var reads = _stats.Reads;
        await Task.Delay(2500, Ct);
        Assert.Equal(reads, _stats.Reads); // nothing read while nobody looks

        await phone.SendAsync(new { type = "watch", stats = true }, Ct);
        await phone.WaitForAsync("stats", Ct);
        Assert.True(_stats.Reads > reads);
    }
}
