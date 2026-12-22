using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

/// <summary>A stand-in for the adb server: the same wire protocol, with a device list the test controls.</summary>
internal sealed class FakeAdb : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Channel<string>> _trackers = [];
    private string _devices = "";
    public readonly List<string> Forwards = [];
    public bool RefuseForward;
    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public FakeAdb(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    public void Devices(string list)
    {
        lock (_trackers)
        {
            _devices = list;
            foreach (var t in _trackers) t.Writer.TryWrite(list);
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var request = await ReadAsync(stream);
            if (request == "host:track-devices")
            {
                var updates = Channel.CreateUnbounded<string>();
                lock (_trackers) { _trackers.Add(updates); updates.Writer.TryWrite(_devices); }
                await Send(stream, "OKAY");
                await foreach (var list in updates.Reader.ReadAllAsync(_stop.Token))
                    await Send(stream, $"{list.Length:x4}{list}");
            }
            else if (request.StartsWith("host:transport:"))
            {
                var serial = request["host:transport:".Length..];
                await Send(stream, "OKAY");
                var forward = await ReadAsync(stream);
                if (RefuseForward) { await Send(stream, "FAIL0006denied"); return; }
                lock (Forwards) Forwards.Add($"{serial} {forward}");
                await Send(stream, "OKAYOKAY");
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { }
    }

    private async Task<string> ReadAsync(Stream stream)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, _stop.Token);
        var body = new byte[Convert.ToInt32(Encoding.ASCII.GetString(header), 16)];
        await stream.ReadExactlyAsync(body, _stop.Token);
        return Encoding.UTF8.GetString(body);
    }

    private Task Send(Stream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text), _stop.Token).AsTask();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
    }
}

public sealed class UsbTests
{
    private static UsbBridge Bridge(IPEndPoint server, Func<bool>? enabled = null, Func<bool>? start = null) =>
        new(() => 8765, enabled ?? (() => true), start, server, TimeSpan.FromMilliseconds(50));

    private static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 200; i++, await Task.Delay(50))
            if (done()) return;
        Assert.Fail("timed out waiting for " + what);
    }

    [Fact]
    public async Task No_device_unauthorized_plugged_unplugged_and_replugged()
    {
        await using var adb = new FakeAdb();
        await using var usb = Bridge(adb.EndPoint);
        usb.Start();
        await Until(() => usb.State == "nodevice", "no device");
        adb.Devices("ABC123\tunauthorized\n");
        await Until(() => usb.State == "unauthorized", "unauthorized");
        Assert.Empty(adb.Forwards);
        adb.Devices("ABC123\tdevice\n");
        await Until(() => usb.State == "ready", "ready");
        Assert.Equal(["ABC123 reverse:forward:tcp:8765;tcp:8765"], adb.Forwards);
        adb.Devices("");
        await Until(() => usb.State == "nodevice", "unplugged");
        adb.Devices("ABC123\tdevice\n");
        await Until(() => usb.State == "ready" && adb.Forwards.Count == 2, "forwarded again after plugging back in");
        adb.Devices("ABC123\toffline\n");
        await Until(() => usb.State == "offline", "offline");
    }

    [Fact]
    public async Task A_refused_forwarding_is_an_error_and_not_ready()
    {
        await using var adb = new FakeAdb { RefuseForward = true };
        await using var usb = Bridge(adb.EndPoint);
        usb.Start();
        adb.Devices("ABC123\tdevice\n");
        await Until(() => usb.State == "error", "error");
    }

    [Fact]
    public async Task A_refused_forwarding_is_tried_again_without_a_replug()
    {
        await using var adb = new FakeAdb { RefuseForward = true };
        await using var usb = Bridge(adb.EndPoint);
        usb.Start();
        adb.Devices("ABC123\tdevice\n");
        await Until(() => usb.State == "error", "error");
        adb.RefuseForward = false;
        await Until(() => usb.State == "ready", "ready after the retry");
    }

    [Fact]
    public async Task Without_adb_it_says_so_and_it_finds_a_server_that_appears_later()
    {
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var starts = 0;
        await using var usb = Bridge(new IPEndPoint(IPAddress.Loopback, port), start: () => { starts++; return false; });
        usb.Start();
        await Until(() => usb.State == "noadb", "no adb");
        await using var adb = new FakeAdb(port);
        adb.Devices("X\tdevice\n");
        await Until(() => usb.State == "ready", "ready once adb runs");
        Assert.True(starts >= 1);
    }

    [Fact]
    public async Task A_start_that_throws_and_a_switch_to_off_are_harmless()
    {
        var on = true;
        await using var adb = new FakeAdb();
        await using var usb = Bridge(adb.EndPoint, () => on);
        usb.Start();
        adb.Devices("X\tdevice\n");
        await Until(() => usb.State == "ready", "ready");
        on = false;
        usb.Refresh();
        await Until(() => usb.State == "off", "off");

        await using var broken = Bridge(new IPEndPoint(IPAddress.Loopback, 1), start: () => throw new InvalidOperationException("nope"));
        broken.Start();
        await Until(() => broken.State is "error" or "noadb", "survived");
    }

    [Fact]
    public async Task A_phone_over_the_cable_is_shown_as_usb_and_others_are_told_to_change_over()
    {
        using var dir = new TempDir();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var store = new ConfigStore(dir.Path);
        store.LoadOrCreate();
        await using var server = new DeckServer(store, new ActionExecutor(new FakeSystem()), null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0 });
        await using var adb = new FakeAdb();
        await using var usb = Bridge(adb.EndPoint);
        server.Usb = usb;
        await server.StartAsync();
        usb.Start();
        var url = new Uri($"ws://127.0.0.1:{server.Port}/ws");

        using var before = new DeckClient();
        await before.ConnectAsync(url, timeout.Token);
        Assert.True(await before.AuthenticateAsync(store.Current.Token, timeout.Token));
        await before.WaitForAsync("config", timeout.Token);
        Assert.Equal(["wlan"], server.PhonePaths);

        adb.Devices("X\tdevice\n");
        await before.WaitForAsync("usb", timeout.Token);

        using var after = new DeckClient();
        await after.ConnectAsync(url, timeout.Token);
        Assert.True(await after.AuthenticateAsync(store.Current.Token, timeout.Token));
        Assert.Equal("usb", (await after.WaitForAsync("path", timeout.Token)).GetProperty("path").GetString());
        Assert.Contains("usb", server.PhonePaths);
    }
}
