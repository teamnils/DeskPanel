using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeckAgent.Core;

/// <summary>
/// The USB way to the phone: "adb reverse" lets the app reach the agent at its own 127.0.0.1. It talks to the
/// adb server on this PC directly (port 5037) and never stops or replaces one that is already running.
/// Everything here is optional: whatever fails, the other connections are not touched.
/// </summary>
/// <param name="port">The agent's port, the same on both ends.</param>
/// <param name="startServer">Starts the adb server; false if there is no adb to start.</param>
public sealed class UsbBridge(Func<int> port, Func<bool> enabled, Func<bool>? startServer = null,
    IPEndPoint? server = null, TimeSpan? retry = null) : IAsyncDisposable
{
    private readonly IPEndPoint _server = server ?? new IPEndPoint(IPAddress.Loopback, 5037);
    private readonly TimeSpan _retry = retry ?? TimeSpan.FromSeconds(3);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private TcpClient? _tracking;
    private string _logged = "";

    /// <summary>"off", "noadb", "nodevice", "unauthorized", "offline", "error" or "ready".</summary>
    public string State { get; private set; } = "off";
    public event Action? Changed;

    public void Start() => _loop = Task.Run(RunAsync);

    /// <summary>Takes over a changed setting at once.</summary>
    public void Refresh()
    {
        if (!enabled()) _tracking?.Close();
    }

    private volatile HashSet<string> _ready = [];

    /// <summary>
    /// Installs the app over the cable, as "adb install" does: the file is streamed to Android's package manager
    /// through the adb server. Nothing is started on the PC.
    /// </summary>
    public async Task<(bool Ok, string Message)> InstallAsync(string apk, CancellationToken ct)
    {
        var serial = State == "ready" ? _ready.FirstOrDefault() : null;
        if (serial is null) return (false, Lang.T("Kein Handy per USB bereit."));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2)); // the phone may ask the user first
            using var client = new TcpClient();
            await client.ConnectAsync(_server, timeout.Token);
            var stream = client.GetStream();
            await using var file = File.OpenRead(apk);
            await RequestAsync(stream, "host:transport:" + serial, timeout.Token);
            await RequestAsync(stream, $"exec:cmd package install -r -S {file.Length}", timeout.Token);
            await file.CopyToAsync(stream, timeout.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var answer = (await reader.ReadToEndAsync(timeout.Token)).Trim();
            if (answer.StartsWith("Success")) return (true, Lang.T("Die App ist installiert."));
            Log.Write($"usb: install refused: {answer}");
            return (false, Lang.F($"Das Handy hat die Installation abgelehnt: {answer}"));
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or UnauthorizedAccessException)
        {
            Log.Write($"usb: install failed: {e.Message}");
            return (false, Lang.T("Die Installation über USB hat nicht geklappt."));
        }
    }

    /// <summary>The adb server's device list: one "serial[tab]state" per line.</summary>
    public static IReadOnlyList<(string Serial, string State)> ParseDevices(string list) =>
        list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t', ' '))
            .Where(parts => parts.Length >= 2)
            .Select(parts => (parts[0], parts[^1]))
            .ToList();

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        var started = false;
        while (!ct.IsCancellationRequested)
        {
            var next = _retry;
            try
            {
                if (!enabled()) Set("off");
                else await TrackAsync(ct);
                started = false;
            }
            catch (SocketException) when (!ct.IsCancellationRequested)
            {
                // Nothing listens on the adb port. Start a server once, then wait for it.
                if (startServer is null) Set("noadb");
                else if (!started)
                {
                    started = true;
                    try { Set(startServer() ? "nodevice" : "noadb"); }
                    catch (Exception e) { Set("error", $"adb could not be started: {e.Message}"); }
                }
                else Set("noadb");
                if (State == "noadb") (next, started) = (_retry * 10, false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Set(enabled() ? "error" : "off", $"usb: {e.GetType().Name}: {e.Message}");
            }
            catch (Exception) { break; }
            try { await Task.Delay(next, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TrackAsync(CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(_server, ct);
        _tracking = client;
        var stream = client.GetStream();
        await RequestAsync(stream, "host:track-devices", ct);
        var reversed = new HashSet<string>();
        var devices = ParseDevices(await ReadBlockAsync(stream, ct));
        while (enabled())
        {
            var ready = devices.Where(d => d.State == "device").Select(d => d.Serial).ToHashSet();
            // A phone that was unplugged loses its forwarding: set it up again when it returns.
            reversed.IntersectWith(ready);
            var failed = false;
            foreach (var serial in ready.Where(s => !reversed.Contains(s)))
            {
                if (await TryReverseAsync(serial, ct)) reversed.Add(serial);
                else failed = true;
            }
            // A copy: the install reads it from another thread while this one goes on.
            _ready = reversed.ToHashSet();
            Set(reversed.Count > 0 ? "ready"
                : failed ? "error"
                : devices.Any(d => d.State == "unauthorized") ? "unauthorized"
                : devices.Count > 0 ? "offline"
                : "nodevice");
            // adb only reports changes. A failed forwarding is tried again after a while, not only after a replug.
            var change = ReadBlockAsync(stream, ct);
            while (failed && await Task.WhenAny(change, Task.Delay(_retry * 2, ct)) != change)
            {
                failed = false;
                foreach (var serial in ready.Where(s => !reversed.Contains(s)))
                {
                    if (await TryReverseAsync(serial, ct)) reversed.Add(serial);
                    else failed = true;
                }
                _ready = reversed.ToHashSet();
                if (reversed.Count > 0) Set("ready");
            }
            devices = ParseDevices(await change);
        }
    }

    private async Task<bool> TryReverseAsync(string serial, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var client = new TcpClient();
                await client.ConnectAsync(_server, timeout.Token);
                var stream = client.GetStream();
                await RequestAsync(stream, "host:transport:" + serial, timeout.Token);
                await RequestAsync(stream, $"reverse:forward:tcp:{port()};tcp:{port()}", timeout.Token);
                await ReadStatusAsync(stream, timeout.Token); // the phone's answer
                return true;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Write($"usb: forwarding failed: {e.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }
        }
        return false;
    }

    private static async Task RequestAsync(Stream stream, string request, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{Encoding.UTF8.GetByteCount(request):x4}{request}"), ct);
        await ReadStatusAsync(stream, ct);
    }

    private static async Task ReadStatusAsync(Stream stream, CancellationToken ct)
    {
        var status = new byte[4];
        await stream.ReadExactlyAsync(status, ct);
        if (Encoding.ASCII.GetString(status) != "OKAY") throw new IOException("adb refused: " + await ReadBlockAsync(stream, ct));
    }

    private static async Task<string> ReadBlockAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var body = new byte[Convert.ToInt32(Encoding.ASCII.GetString(header), 16)];
        await stream.ReadExactlyAsync(body, ct);
        return Encoding.UTF8.GetString(body);
    }

    private void Set(string state, string? log = null)
    {
        if (log is not null && log != _logged) Log.Write(_logged = log);
        if (state == State) return;
        State = state;
        Log.Write($"usb: {state}");
        try { Changed?.Invoke(); }
        catch (Exception e) { Log.Write($"usb: {e.Message}"); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _tracking?.Close();
        if (_loop is not null) await _loop;
        _stop.Dispose();
    }
}
