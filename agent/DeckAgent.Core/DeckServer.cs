using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DeckAgent.Core;

public sealed class ServerOptions
{
    /// <summary>Listen on 127.0.0.1 only (development: no firewall prompt).</summary>
    public bool LoopbackOnly { get; init; }
    /// <summary>Overrides the configured port; 0 picks a free one (tests).</summary>
    public int? Port { get; init; }
    public TimeSpan AuthTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>The phone app offered for download while pairing is open.</summary>
    public string ApkPath { get; init; } = Path.Combine(AppContext.BaseDirectory, "DeskPanel.apk");
    /// <summary>The PC's address on its own hotspot: a phone that reaches it there came over the hotspot.</summary>
    public Func<IPAddress> HotspotAddress { get; init; } = HotspotService.Address;
    /// <summary>A phone that pings and has its screen on is cut off after this silence; its socket is dead.</summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(6);
}

/// <summary>
/// WebSocket endpoint for the phone. The phone may only name a button id;
/// what that button does is defined in the local config.
/// </summary>
public sealed class DeckServer : IAsyncDisposable
{
    private const int MaxMessageBytes = 4096, MaxConnections = 8, MaxLoginsPerAddress = 3;

    private readonly ConfigStore _store;
    private readonly ActionExecutor _executor;
    private readonly IStatsSource? _stats;
    private readonly Func<string?, bool?> _micMuted;
    private readonly ServerOptions _options;
    private readonly AuthThrottle _throttle = new();
    // Connections of one address that have not logged in yet: one device cannot use up all the places.
    private readonly ConcurrentDictionary<string, int> _logins = new();
    private readonly ConcurrentDictionary<Client, byte> _clients = new();
    private readonly CancellationTokenSource _stop = new();
    private WebApplication? _app;
    private Thread? _statsThread;
    private int _connections;
    private long _apkOpenUntil;

    public int Port { get; private set; }

    /// <summary>
    /// A phone that asked for its update may fetch the APK with its browser for a while: the fallback
    /// if the transfer inside the app does not work. Pairing opens the same download (see ServeApkAsync).
    /// </summary>
    public static readonly TimeSpan ApkWindow = TimeSpan.FromMinutes(10);
    private bool ApkDownloadOpen => Environment.TickCount64 < Interlocked.Read(ref _apkOpenUntil);

    /// <summary>Opened from the editor; while closed nothing can be paired or downloaded.</summary>
    public PairingWindow Pairing { get; } = new();

    public string ApkPath => _options.ApkPath;

    private HotspotService? _hotspot;
    public HotspotService? Hotspot
    {
        get => _hotspot;
        set
        {
            _hotspot = value;
            if (value is null) return;
            // Tells a phone on the home Wi-Fi that the better way has appeared (or gone).
            value.Changed += () => { foreach (var c in _clients.Keys) _ = c.SendAsync(PathMessage(c), "path"); };
        }
    }

    /// <summary>A phone connected or left.</summary>
    public event Action? PathsChanged;

    /// <returns>"usb", "hotspot" and/or "wlan" for the connected phones.</returns>
    public IReadOnlyList<string> PhonePaths => _clients.Keys.Select(c => c.Path).Distinct().Order().ToList();

    private object PathMessage(Client client) => new { type = "path", path = client.Path, hotspot = _hotspot?.Status.Running == true };

    private UsbBridge? _usb;
    public UsbBridge? Usb
    {
        get => _usb;
        set
        {
            _usb = value;
            if (value is null) return;
            value.Changed += () =>
            {
                // Phones on another way are told once, so that they can change over to the cable.
                if (value.State == "ready")
                    foreach (var c in _clients.Keys.Where(c => c.Path != "usb")) _ = c.SendAsync(new { type = "usb" });
                PathsChanged?.Invoke();
            };
        }
    }

    // Over adb reverse the phone arrives from this PC itself.
    private string PathOf(IPAddress? phone) => phone is not null && IPAddress.IsLoopback(phone) && _usb?.State == "ready"
        ? "usb" : HotspotService.PathOf(phone, _options.HotspotAddress());

    private PluginManager? _plugins;
    public PluginManager? Plugins
    {
        get => _plugins;
        set
        {
            _plugins = value;
            if (value is null) return;
            value.Changed += () => OnConfigChanged(_store.Current);
            value.StatesChanged += () => { foreach (var c in _clients.Keys) _ = SendStateAsync(c); };
            value.Command += command => { foreach (var c in _clients.Keys) _ = c.SendAsync(command); };
            value.PageData += (page, data) =>
            {
                // While the phone is still busy only the newest data of each view waits; older data is dropped.
                foreach (var c in _clients.Keys.Where(c => (c.OpenPage == page || c.Widgets.Contains(page)) && c.ScreenOn))
                    c.QueueData(page, new { type = "pluginData", page, data });
            };
        }
    }

    private object ConfigMessage(DeckConfig config) => config.PublicView(
        a => _plugins?.HasState(a) == true,
        _plugins?.Pages().Select(p => new { id = p.Id, name = p.Name, actions = p.Actions, input = _plugins.PageTakesInput(p.Id) }).ToArray(),
        _plugins?.Widgets().Select(w => new { id = w.Id, actions = w.Actions }).ToArray());

    public DeckServer(ConfigStore store, ActionExecutor executor, IStatsSource? stats, Func<string?, bool?> micMuted, ServerOptions? options = null)
    {
        (_store, _executor, _stats, _micMuted) = (store, executor, stats, micMuted);
        _options = options ?? new ServerOptions();
    }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var port = _options.Port ?? _store.Current.Port;
        builder.WebHost.ConfigureKestrel(k => k.Listen(_options.LoopbackOnly ? IPAddress.Loopback : IPAddress.Any, port));
        _app = builder.Build();
        _app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            KeepAliveTimeout = TimeSpan.FromSeconds(20),
        });
        _app.Map("/ws", HandleRequestAsync);
        _app.MapGet("/app", ServeApkAsync);
        await _app.StartAsync();
        Port = new Uri(_app.Urls.First().Replace("0.0.0.0", "127.0.0.1")).Port;

        _store.Changed += OnConfigChanged;
        _statsThread = new Thread(StatsLoop) { IsBackground = true, Name = "stats" };
        _statsThread.Start();
        Log.Write($"server listening on port {Port}{(_options.LoopbackOnly ? " (loopback only)" : "")}");
    }

    private void OnConfigChanged(DeckConfig config)
    {
        foreach (var client in _clients.Keys)
        {
            // A new token ends every session that logged in with the old one, right away.
            if (client.Token != config.Token) _ = client.CloseAsync((WebSocketCloseStatus)4001, "token changed");
            else _ = PushConfigAsync(client, config);
        }
    }

    private async Task PushConfigAsync(Client client, DeckConfig config)
    {
        await client.SendAsync(ConfigMessage(config));
        await SendStateAsync(client); // there may be new microphone buttons
    }

    private volatile string? _frontApp;

    private object AppMessage() => new
    {
        type = "app",
        page = _store.Current.Pages.FirstOrDefault(p => InFront(p.Apps))?.Id
            ?? _store.Current.SwipePages.FirstOrDefault(s => InFront(s.Apps))?.Page,
    };

    private bool InFront(List<string>? apps) => apps?.Any(a => string.Equals(a, _frontApp, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Another program is in front: tells the phones which page belongs to it (or none). Only the page id.</summary>
    public async Task ShowAppAsync(string exe)
    {
        _frontApp = exe;
        _plugins?.Publish("app", new() { ["exe"] = exe });
        var message = AppMessage();
        await Task.WhenAll(_clients.Keys.Select(c => c.SendAsync(message, "app")));
    }

    /// <summary>Switches the page on every connected phone.</summary>
    public async Task NavigateAsync(string page)
    {
        await Task.WhenAll(_clients.Keys.Select(c => c.SendAsync(new { type = "navigate", page })));
    }

    private async Task SendIconAsync(Client client, string reference)
    {
        // Only images that a button actually uses are handed out.
        if (!_store.Current.Pages.SelectMany(p => p.Buttons).Any(b => b.Icon == reference)) return;
        if (new IconStore(_store.DataDir).ImagePath(reference) is not { } path) return;
        var png = Convert.ToBase64String(await File.ReadAllBytesAsync(path));
        await client.SendAsync(new { type = "icon", @ref = reference, png });
    }

    private async Task HandleRequestAsync(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        var key = ip?.ToString() ?? "?";
        if (!IpFilter.IsAllowed(ip)) { Reject(ctx, 403, $"rejected address {key}"); return; }
        // Browsers always send Origin. Our clients never do, so web pages cannot talk to the agent.
        if (ctx.Request.Headers.ContainsKey("Origin")) { Reject(ctx, 403, $"rejected browser request from {key}"); return; }
        if (!ctx.WebSockets.IsWebSocketRequest) { Reject(ctx, 400, $"non-websocket request from {key}"); return; }
        if (_throttle.IsBlocked(key)) { Reject(ctx, 429, $"throttled {key}"); return; }
        if (_logins.AddOrUpdate(key, 1, (_, n) => n + 1) > MaxLoginsPerAddress)
        {
            LoginDone(key);
            Reject(ctx, 429, $"too many unfinished logins from {key}");
            return;
        }
        var loginOpen = true;
        if (Interlocked.Increment(ref _connections) > MaxConnections)
        {
            Interlocked.Decrement(ref _connections);
            LoginDone(key);
            Reject(ctx, 503, "too many connections");
            return;
        }

        try
        {
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _stop.Token);
            var client = new Client(socket) { Path = PathOf(ctx.Connection.RemoteIpAddress) };
            Login result;
            try { result = await AuthenticateAsync(client, key, linked.Token); }
            finally { LoginDone(key); loginOpen = false; }
            if (result == Login.Aborted)
            {
                // Nobody proved or failed anything: a phone that came in a bad moment of its Wi-Fi must not
                // count as a guesser, or its own retries would lock it out.
                Log.Write($"login from {key} not completed");
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "no login");
                return;
            }
            if (result == Login.Failed)
            {
                _throttle.Fail(key);
                Log.Write($"authentication failed from {key}");
                await client.CloseAsync((WebSocketCloseStatus)4001, "unauthorized");
                return;
            }
            if (result == Login.Paired)
            {
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "paired");
                return;
            }
            await ServeAsync(client, key, linked.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
            Log.Write($"connection to {key} lost: {e.GetType().Name}");
        }
        finally
        {
            if (loginOpen) LoginDone(key);
            Interlocked.Decrement(ref _connections);
        }
    }

    private void LoginDone(string key)
    {
        if (_logins.AddOrUpdate(key, 0, (_, n) => Math.Max(0, n - 1)) == 0) _logins.TryRemove(new KeyValuePair<string, int>(key, 0));
    }

    /// <summary>The APK holds no secrets, but is only offered while the user is pairing.</summary>
    private async Task ServeApkAsync(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (!IpFilter.IsAllowed(ip)) { Reject(ctx, 403, $"rejected download from {ip}"); return; }
        if ((Pairing.Current is null && !ApkDownloadOpen) || !File.Exists(_options.ApkPath))
        {
            Reject(ctx, 404, $"download refused for {ip}: pairing closed or no APK");
            return;
        }
        ctx.Response.ContentType = "application/vnd.android.package-archive";
        ctx.Response.Headers.ContentDisposition = "attachment; filename=\"DeskPanel.apk\"";
        ctx.Response.ContentLength = new FileInfo(_options.ApkPath).Length;
        Log.Write($"APK download by {ip}");
        await ctx.Response.SendFileAsync(_options.ApkPath, ctx.RequestAborted);
    }

    private static void Reject(HttpContext ctx, int status, string reason)
    {
        ctx.Response.StatusCode = status;
        Log.Write(reason);
    }

    private enum Login { Failed, Authenticated, Paired, Aborted }

    /// <summary>The next message, or null if none arrives in time.</summary>
    private async Task<JsonDocument?> ReceiveInTimeAsync(Client client, CancellationToken ct)
    {
        // Not a cancellation token: cancelling a receive aborts the socket before we can say 4001.
        var receive = client.ReceiveAsync(MaxMessageBytes, ct);
        if (await Task.WhenAny(receive, Task.Delay(_options.AuthTimeout, ct)) != receive)
        {
            _ = receive.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }
        return await receive;
    }

    private async Task<Login> AuthenticateAsync(Client client, string key, CancellationToken ct)
    {
        var nonce = Auth.NewNonce();
        await client.SendAsync(new { type = "hello", v = 1, nonce });
        try
        {
            using var message = await ReceiveInTimeAsync(client, ct);
            if (message is null) return Login.Aborted;
            var root = message.RootElement;
            if (Str(root, "type") == "pair_start") return await PairAsync(client, key, root, ct);
            if (Str(root, "type") != "auth" || Str(root, "cnonce") is not { Length: >= 16 and <= 64 } cnonce) return Login.Failed;
            var token = _store.Current.Token;
            if (!Auth.Matches(Auth.ClientProof(token, nonce, cnonce), Str(root, "proof"))) return Login.Failed;
            await client.SendAsync(new { type = "auth_ok", proof = Auth.ServerProof(token, nonce, cnonce) });
            client.Token = token;
            // An id of the installation lets a reconnecting phone replace its own half dead connection.
            client.Device = Str(root, "device") is { Length: > 0 and <= 64 } device ? device : "";
            return Login.Authenticated;
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            return Login.Aborted;
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            return Login.Failed;
        }
    }

    /// <summary>Hands the token to a phone that knows the code shown in the editor (see Pairing.cs).</summary>
    private async Task<Login> PairAsync(Client client, string key, JsonElement start, CancellationToken ct)
    {
        async Task<Login> Refuse(string reason)
        {
            Log.Write($"pairing refused for {key}: {reason}");
            await client.SendAsync(new { type = "pair_error", error = reason });
            return Login.Failed;
        }

        if (_store.Current.Pin.Length == 0) return await Refuse("no_pin");
        if (Pairing.Current is not { } window) return await Refuse("closed");
        var a = Convert.FromBase64String(Str(start, "a") ?? "");
        var attempt = new Srp.Server(window.Code);
        await client.SendAsync(new { type = "pair_challenge", salt = Convert.ToBase64String(attempt.Salt), b = Convert.ToBase64String(attempt.B) });

        using var proof = await ReceiveInTimeAsync(client, ct);
        if (proof is null || Str(proof.RootElement, "type") != "pair_proof") return await Refuse("no_proof");
        var m1 = Convert.FromBase64String(Str(proof.RootElement, "m1") ?? "");
        if (Pairing.Verify(attempt, window.Code, a, m1) is not { } session) return await Refuse("wrong_code");

        var config = _store.Current;
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { token = config.Token, chefUrl = config.ChefUrl, chefToken = config.ChefToken }, ConfigStore.Wire);
        var (iv, data) = Srp.Encrypt(session.Key, payload);
        await client.SendAsync(new
        {
            type = "pair_ok",
            m2 = Convert.ToBase64String(session.M2),
            iv = Convert.ToBase64String(iv),
            data = Convert.ToBase64String(data),
        });
        Log.Write($"phone paired from {key}");
        return Login.Paired;
    }

    private async Task ServeAsync(Client client, string key, CancellationToken ct)
    {
        _clients[client] = 0;
        Log.Write($"client connected {key} via {client.Path}");
        ReplaceEarlier(client);
        PublishPhones();
        PathsChanged?.Invoke();
        try
        {
            await client.SendAsync(ConfigMessage(_store.Current));
            await client.SendAsync(PathMessage(client), "path");
            await SendStateAsync(client);
            if (_frontApp is not null) await client.SendAsync(AppMessage(), "app");
            while (!ct.IsCancellationRequested)
            {
                using var message = await client.ReceiveAsync(MaxMessageBytes, ct);
                if (message is null)
                {
                    client.Ends(client.ClosedByPhone());
                    break;
                }
                client.LastReceived = Environment.TickCount64;
                // A regenerated token drops sessions that logged in with the old one.
                if (client.Token != _store.Current.Token)
                {
                    client.Ends("the token was renewed");
                    break;
                }
                try { Handle(client, message.RootElement, ct); }
                // One odd message must not end the connection (and with it the phone's page).
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Log.Write($"message of type '{Str(message.RootElement, "type")}' from {key} failed: {e.GetType().Name}: {e.Message}");
                }
            }
        }
        catch (JsonException)
        {
            client.Ends("invalid message");
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException)
        {
            client.Ends(ct.IsCancellationRequested ? "the agent stops or the request was aborted" : $"connection lost: {e.Message}");
        }
        finally
        {
            if (client.OpenPage is { } open) _plugins?.PageOpen(open, false);
            foreach (var widget in client.Widgets) _plugins?.PageOpen(widget, false);
            _clients.TryRemove(client, out _);
            PublishPhones();
            PathsChanged?.Invoke();
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye");
            Log.Write($"client disconnected {key}: {client.EndReason ?? "unknown"}");
        }
    }

    /// <summary>The same installation connects again: the old connection may be half dead, and is gone for good now.</summary>
    private void ReplaceEarlier(Client current)
    {
        if (current.Device.Length == 0) return;
        foreach (var other in _clients.Keys.Where(c => c != current && c.Device == current.Device))
        {
            Log.Write("earlier connection of the same phone replaced");
            _clients.TryRemove(other, out _);
            other.Ends("replaced by a new connection of the same phone");
            other.Abort();
        }
    }

    private void PublishPhones()
    {
        var count = _clients.Count;
        if (count == 0) _plugins?.ForgetPhone();
        _plugins?.Publish("phone", new() { ["connected"] = count > 0, ["count"] = count });
    }

    private void Handle(Client client, JsonElement m, CancellationToken ct)
    {
        switch (Str(m, "type"))
        {
            case "press" when Str(m, "id") is { } id && Num(m, "seq") is { } seq:
                // Not awaited: a multi action with delays must not block the next button.
                _ = PressAsync(client, id, seq, ct);
                break;
            // The panel shows the PC values only on one tab; without this message every phone gets them.
            case "watch" when m.TryGetProperty("stats", out var wanted) && wanted.ValueKind is JsonValueKind.True or JsonValueKind.False:
                client.WantsStats = wanted.GetBoolean();
                break;
            case "screen" when m.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False:
                client.ScreenOn = on.GetBoolean();
                Log.Write($"phone screen {(client.ScreenOn ? "on" : "off")}");
                if (client.ScreenOn) _ = SendStateAsync(client);
                _plugins?.Publish("screen", new() { ["on"] = client.ScreenOn });
                break;
            case "battery" when Num(m, "level") is { } level and >= 0 and <= 100:
                var charging = m.TryGetProperty("charging", out var c) && c.ValueKind == JsonValueKind.True;
                if (client.Battery != (level, charging))
                {
                    client.Battery = (level, charging);
                    Log.Write($"phone battery {level}%{(charging ? " charging" : "")}");
                    _plugins?.Publish("battery", new() { ["level"] = level, ["charging"] = charging });
                }
                break;
            // The page now on the phone: only ids that exist are passed on.
            case "shown" when Str(m, "page") is { } onScreen:
                var macro = _store.Current.Pages.FirstOrDefault(p => p.Id == onScreen);
                var view = macro is null ? _plugins?.Pages().FirstOrDefault(p => p.Id == onScreen) : null;
                if (macro is not null || view?.Id is not null)
                    _plugins?.Publish("page", new() { ["page"] = onScreen, ["name"] = macro?.Name ?? view!.Value.Name });
                break;
            // The phone's heartbeat: it notices a vanished PC by missing answers.
            case "ping":
                client.Pings = true;
                _ = client.SendAsync(new { type = "pong" }, "pong");
                break;
            case "report" when Str(m, "kind") is { } kind && Str(m, "text") is { } text:
                if (client.AllowReport()) WritePhoneReport(client, kind, text, Num(m, "at"));
                break;
            case "update" when !client.Updating:
                client.Updating = true;
                Interlocked.Exchange(ref _apkOpenUntil, Environment.TickCount64 + (long)ApkWindow.TotalMilliseconds);
                _ = SendUpdateAsync(client);
                break;
            case "pluginPage" when Str(m, "page") is { } page:
                if (client.OpenPage is { } previous) _plugins?.PageOpen(previous, false);
                client.OpenPage = page;
                _ = SendPageAsync(client, page);
                break;
            case "pageClose" when client.OpenPage is { } closing:
                client.OpenPage = null;
                _plugins?.PageOpen(closing, false);
                break;
            // Only the id of an action the manifest lists for this page: never parameters or commands.
            case "pageAction" when Str(m, "action") is { } action && client.OpenPage is { } current:
                _ = PageActionAsync(client, current, action, ct);
                break;
            case "pageInput" when client.OpenPage is { } shown && Str(m, "kind") is { } kind
                && m.TryGetProperty("x", out var px) && px.ValueKind == JsonValueKind.Number
                && m.TryGetProperty("y", out var py) && py.ValueKind == JsonValueKind.Number:
                // Not logged: positions are private, and there are many. Moves are limited per second.
                if (kind != "move" || client.AllowMove())
                    _plugins?.RunPageInput(shown, kind, px.GetDouble(), py.GetDouble(), (int)(Num(m, "dy") ?? 0));
                break;
            case "device" when m.TryGetProperty("admin", out var admin) && admin.ValueKind is JsonValueKind.True or JsonValueKind.False:
                _appVersion = (long)(Num(m, "version") ?? 0);
                Log.Write($"phone device admin: {(admin.GetBoolean() ? "yes" : "no")}, app version {_appVersion}");
                break;
            case "widgetHtml" when Str(m, "widget") is { } wanted:
                _ = client.SendAsync(new { type = "widget", widget = wanted, html = _plugins?.PageHtml(wanted) });
                break;
            // Which widgets are on the screen now.
            case "widgetsVisible" when m.TryGetProperty("widgets", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() <= 8:
                // Kept even while the plugin is still starting: it is told about open views once it is ready.
                var visible = list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                    .Where(PluginManager.IsViewId).ToHashSet();
                var before = client.Widgets;
                client.Widgets = visible;
                if (!visible.SetEquals(before)) Log.Write($"phone widgets on screen: {(visible.Count == 0 ? "none" : string.Join(' ', visible))}");
                foreach (var id in before.Except(visible)) _plugins?.PageOpen(id, false);
                foreach (var id in visible.Except(before))
                {
                    Replay(client, id);
                    _plugins?.PageOpen(id, true);
                }
                break;
            // Only an action the manifest lists for this widget, and only while it is shown.
            case "widgetAction" when Str(m, "widget") is { } from && Str(m, "action") is { } what && client.Widgets.Contains(from):
                _ = PageActionAsync(client, from, what, ct);
                break;
            case "memory" when Num(m, "appKb") is { } appKb && Num(m, "freeMb") is { } freeMb:
                Log.Write($"phone memory after plugin page: app {appKb / 1024} MB, free {freeMb} MB");
                break;
            case "icon" when Str(m, "ref") is { } reference:
                _ = SendIconAsync(client, reference);
                break;
            case "latency" when Num(m, "seq") is { } s && m.TryGetProperty("ms", out var ms) && ms.TryGetDouble(out var value):
                Log.Write($"latency seq={s} roundtrip={value:F1}ms");
                break;
            default:
                Log.Write("ignored unknown message");
                break;
        }
    }

    /// <summary>What the app tells about itself: crashes, restarts, a dying WebView. Nothing else is written.</summary>
    private static void WritePhoneReport(Client client, string kind, string text, long? at)
    {
        static string Clean(string value, int max)
        {
            var clipped = value.Length > max ? value[..max] : value;
            return new string(clipped.Select(c => c is '\n' or '\t' || !char.IsControl(c) ? c : ' ').ToArray()).Trim();
        }
        var when = at is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(at.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") : "?";
        var body = Clean(text, 3000).Replace("\n", Environment.NewLine + "    ");
        Log.WriteTo("phone.log", $"[{Clean(kind, 24)}] phone time {when}: {body}");
        Log.Write($"phone reported: {Clean(kind, 24)} (details in phone.log)");
    }

    /// <summary>The new app, only if it is intact and signed with the release key.</summary>
    private async Task SendUpdateAsync(Client client)
    {
        const int chunk = 32 * 1024;
        try
        {
            var apk = File.Exists(_options.ApkPath) && new FileInfo(_options.ApkPath).Length <= 20_000_000
                ? await File.ReadAllBytesAsync(_options.ApkPath) : null;
            if (apk is null || !ApkSignature.IsSignedWith(apk, ApkSignature.TrustedCertificate(AppContext.BaseDirectory)))
            {
                Log.Write("update refused: no APK or not signed with the release key");
                await client.SendAsync(new { type = "updateInfo", error = Lang.T("Kein gültiges Update auf dem PC.") });
                return;
            }
            var chunks = (apk.Length + chunk - 1) / chunk;
            await client.SendAsync(new { type = "updateInfo", size = apk.Length, chunks, sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(apk)) });
            for (var i = 0; i < chunks; i++)
                await client.SendAsync(new { type = "updateChunk", index = i, data = Convert.ToBase64String(apk, i * chunk, Math.Min(chunk, apk.Length - i * chunk)) });
            Log.Write($"update sent to the phone ({apk.Length} bytes)");
        }
        catch (Exception e)
        {
            // The phone must hear about it, or it waits for a file that never comes.
            Log.Write($"sending the update failed: {e.Message}");
            try { await client.SendAsync(new { type = "updateInfo", error = Lang.T("Kein gültiges Update auf dem PC.") }); } catch (Exception) { /* connection is gone */ }
        }
        finally { client.Updating = false; }
    }

    private async Task SendPageAsync(Client client, string page)
    {
        var html = _plugins?.PageHtml(page);
        await client.SendAsync(new { type = "pluginPage", page, html, error = html is null ? Lang.T("Plugin-Seite nicht verfügbar.") : null });
        if (html is null) return;
        Replay(client, page);
        _plugins!.PageOpen(page, true);
    }

    /// <summary>A view starts empty: it gets the last data of its plugin at once, then the fresh one.</summary>
    private void Replay(Client client, string page)
    {
        if (_plugins?.LastData(page) is { } data) client.QueueData(page, new { type = "pluginData", page, data });
    }

    private async Task PageActionAsync(Client client, string page, string action, CancellationToken ct)
    {
        string? error = null;
        try { await Task.Run(() => _plugins!.RunPageActionAsync(page, action, ct), ct); }
        catch (Exception e)
        {
            error = e.Message;
            Log.Write($"page action on {page} failed: {e.Message}");
        }
        if (error is not null) await client.SendAsync(new { type = "pageError", error });
    }

    private async Task PressAsync(Client client, string id, long seq, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        var button = _store.Current.FindButton(id);
        if (button is null)
        {
            error = "unknown button";
            Log.Write($"press rejected: unknown button (seq={seq})");
        }
        else
        {
            try
            {
                // Off the receive loop, so a slow action cannot delay other messages.
                await Task.Run(() => _executor.ExecuteAsync(button.Action,
                    page => client.SendAsync(new { type = "navigate", page }), ct), ct);
            }
            catch (Exception e)
            {
                error = e.Message;
                Log.Write($"button '{button.Id}' ({button.Action.Type}) failed: {e.Message}");
            }
        }
        var execMs = watch.Elapsed.TotalMilliseconds;
        await client.SendAsync(new { type = "ack", id, seq, ok = error is null, error, execMs = Math.Round(execMs, 2) });
        if (button is not null)
        {
            Log.Write($"press id={button.Id} type={button.Action.Type} seq={seq} ok={error is null} exec={execMs:F1}ms");
            if (button.Action.Type is ActionTypes.Mic or ActionTypes.Multi)
            {
                // Side by side: one slow phone must not hold up the others.
                await Task.WhenAll(_clients.Keys.Select(SendStateAsync));
            }
        }
    }

    /// <summary>For every microphone button the state of exactly its device.</summary>
    private Dictionary<string, bool?> MicStates()
    {
        var cache = new Dictionary<string, bool?>();
        return _store.Current.Pages.SelectMany(p => p.Buttons)
            .Where(b => b.Action.Type == ActionTypes.Mic)
            .ToDictionary(b => b.Id, b =>
            {
                var device = b.Action.Device ?? "";
                if (!cache.TryGetValue(device, out var muted)) cache[device] = muted = MicMuted(device);
                return muted;
            });
    }

    private bool _micFailed;

    // A broken audio driver or a missing microphone must not stop anything else, above all not the PC values.
    private bool? MicMuted(string device)
    {
        try { return _micMuted(device); }
        catch (Exception e)
        {
            if (!_micFailed) Log.Write($"reading the microphone failed: {e.GetType().Name}: {e.Message}");
            _micFailed = true;
            return null;
        }
    }

    private readonly Lock _statsLock = new();
    private long _appVersion;

    private PcStats? ReadStats()
    {
        lock (_statsLock) return _stats?.Read();
    }

    /// <summary>Text for a bug report. No names, paths or addresses in it.</summary>
    private PcStats? ReadForDiagnosis()
    {
        PcStats? stats;
#if WINDOWS
        // Without a phone on the PC tab nothing has been read yet.
        lock (_statsLock) stats = (_stats as LhmStatsSource)?.ReadSettled(TimeSpan.FromSeconds(8)) ?? _stats?.Read();
#else
        stats = ReadStats();
#endif
        return stats;
    }

    public IReadOnlyList<SensorRow> SensorReport() => Diagnostics.Sensors(ReadForDiagnosis());

    public string DiagnosticsText()
    {
        var stats = ReadForDiagnosis();
        IReadOnlyList<SensorState> states;
        lock (_statsLock) states = _stats?.States ?? [];
        return Diagnostics.Text(stats, states, Interlocked.Read(ref _appVersion));
    }

    private static string Fingerprint(Dictionary<string, bool?> states) =>
        string.Join(';', states.Select(s => $"{s.Key}={s.Value}"));

    private async Task SendStateAsync(Client client)
    {
        var buttons = MicStates();
        client.LastMic = Fingerprint(buttons);
        var plugins = _plugins?.States();
        await client.SendAsync(new
        {
            type = "state", buttons, plugins,
            looks = _plugins?.Looks(), slot = _plugins?.Slot(), brightness = _plugins?.Brightness(),
        }, "state");
    }

    /// <summary>~1 Hz, and only while a phone reports its screen as on.</summary>
    private void StatsLoop()
    {
        var statsFailed = false;
        while (!_stop.Token.WaitHandle.WaitOne(1000))
        {
            foreach (var c in _clients.Keys)
            {
                if (!c.Pings || !c.ScreenOn || Environment.TickCount64 - c.LastReceived <= _options.SilenceLimit.TotalMilliseconds) continue;
                c.Ends($"silent for more than {_options.SilenceLimit.TotalSeconds:0.#} s (no ping)");
                c.Abort();
            }
            var watching = _clients.Keys.Where(c => c.ScreenOn).ToList();
            if (watching.Count == 0) continue;
            try
            {
                // Picks up changes made elsewhere, e.g. in the Windows settings.
                var mic = Fingerprint(MicStates());
                foreach (var c in watching.Where(c => c.LastMic != mic)) _ = SendStateAsync(c);
                var wanting = watching.Where(c => c.WantsStats).ToList();
                if (_stats is not null && wanting.Count > 0)
                {
                    var stats = ReadStats()!;
                    foreach (var c in wanting) _ = c.SendAsync(stats, "stats");
                }
                statsFailed = false;
            }
            catch (Exception e)
            {
                if (!statsFailed) Log.Write($"reading stats failed: {e.Message}");
                statsFailed = true;
            }
        }
        _stats?.Dispose();
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;

    private static long? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number
        && p.TryGetInt64(out var v) ? v : null;

    public async ValueTask DisposeAsync()
    {
        _store.Changed -= OnConfigChanged;
        await _stop.CancelAsync();
        _statsThread?.Join(TimeSpan.FromSeconds(3));
        if (_app is not null) await _app.DisposeAsync();
    }

    private sealed class Client(WebSocket socket)
    {
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        public string Token { get; set; } = "";
        public string Path { get; init; } = "wlan";
        public string Device { get; set; } = "";
        public volatile bool ScreenOn;
        /// <summary>Whether the phone shows the PC values right now; true until it says otherwise (older apps never do).</summary>
        public volatile bool WantsStats = true;
        /// <summary>The plugin page this phone is showing.</summary>
        public volatile string? OpenPage;
        /// <summary>The widgets this phone is showing. Replaced as a whole, never changed in place.</summary>
        public volatile HashSet<string> Widgets = [];
        public volatile bool Updating;

        /// <summary>Live data: one message per view waits at most, a newer one takes its place.</summary>
        public void QueueData(string page, object message) => _ = SendAsync(message, "data:" + page);

        private long _moveSecond;
        private int _moves;
        public bool AllowMove()
        {
            var second = Environment.TickCount64 / 1000;
            if (second != _moveSecond) (_moveSecond, _moves) = (second, 0);
            return ++_moves <= 40;
        }
        private long _reportMinute;
        private int _reports;
        /// <summary>At most 40 reports a minute: a crash loop must not fill the disk.</summary>
        public bool AllowReport()
        {
            var minute = Environment.TickCount64 / 60_000;
            if (minute != _reportMinute) (_reportMinute, _reports) = (minute, 0);
            return ++_reports <= 40;
        }

        /// <summary>Ends the connection without waiting for the other side (it may not answer).</summary>
        public void Abort() => socket.Abort();

        public string LastMic { get; set; } = "";
        public (long, bool)? Battery { get; set; }

        private const int MaxQueued = 128;

        private sealed class Outgoing(byte[] bytes, string? key)
        {
            public byte[] Bytes = bytes;
            public readonly string? Key = key;
            public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly LinkedList<Outgoing> _queue = new();
        private bool _pumping;
        private int _dropped;
        private long _droppedLogged;

        public volatile bool Pings;
        public long LastReceived = Environment.TickCount64;
        public string? EndReason { get; private set; }

        /// <summary>The first reason counts; what follows is its consequence.</summary>
        public void Ends(string reason) => EndReason ??= reason;

        public string ClosedByPhone() => socket.CloseStatus is { } status
            ? $"closed by the phone ({(int)status} {socket.CloseStatusDescription})".Replace(" )", ")")
            : "closed by the phone";

        /// <summary>
        /// Hands a message to this phone's queue; one writer sends it, so a slow phone holds up nobody else.
        /// </summary>
        /// <param name="key">
        /// For snapshots (state, stats, live data): a newer one takes the place of a waiting older one, and they
        /// may be dropped. Without a key the message is kept; if those alone fill the queue the phone is cut off.
        /// </param>
        /// <returns>Done when the message is sent or given up.</returns>
        public Task SendAsync(object message, string? key = null)
        {
            var next = new Outgoing(JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), ConfigStore.Wire), key);
            var stuck = false;
            lock (_queue)
            {
                if (key is not null)
                {
                    for (var node = _queue.First; node is not null; node = node.Next)
                    {
                        if (node.Value.Key != key) continue;
                        node.Value.Bytes = next.Bytes;
                        Dropped();
                        return node.Value.Done.Task;
                    }
                }
                if (_queue.Count >= MaxQueued)
                {
                    var oldest = _queue.First;
                    while (oldest is not null && oldest.Value.Key is null) oldest = oldest.Next;
                    if (oldest is null) stuck = true;
                    else
                    {
                        _queue.Remove(oldest);
                        oldest.Value.Done.TrySetResult();
                        Dropped();
                    }
                }
                if (!stuck)
                {
                    _queue.AddLast(next);
                    if (!_pumping)
                    {
                        _pumping = true;
                        _ = PumpAsync();
                    }
                }
            }
            if (stuck)
            {
                Ends($"the phone does not take messages ({MaxQueued} waiting)");
                Abort();
                next.Done.TrySetResult();
            }
            return next.Done.Task;
        }

        private void Dropped()
        {
            _dropped++;
            var now = Environment.TickCount64;
            if (now - _droppedLogged < 10_000 && _droppedLogged != 0) return;
            _droppedLogged = now;
            Log.Write($"slow phone: {_dropped} older message(s) dropped in favour of newer ones");
            _dropped = 0;
        }

        private async Task PumpAsync()
        {
            await Task.Yield();
            while (true)
            {
                Outgoing next;
                lock (_queue)
                {
                    if (_queue.First is not { } first) { _pumping = false; return; }
                    next = first.Value;
                    _queue.RemoveFirst();
                }
                await _sendGate.WaitAsync();
                try
                {
                    if (socket.State != WebSocketState.Open) continue;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await socket.SendAsync(next.Bytes, WebSocketMessageType.Text, true, timeout.Token);
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
                {
                    Ends(e is OperationCanceledException ? "sending took longer than 5 s" : $"sending failed: {e.Message}");
                }
                finally
                {
                    _sendGate.Release();
                    next.Done.TrySetResult();
                }
            }
        }

        public async Task<JsonDocument?> ReceiveAsync(int maxBytes, CancellationToken ct)
        {
            var buffer = new byte[maxBytes];
            var length = 0;
            while (true)
            {
                if (length == buffer.Length) throw new JsonException("message too large");
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                if (result.MessageType != WebSocketMessageType.Text) return null;
                length += result.Count;
                if (result.EndOfMessage) return JsonDocument.Parse(buffer.AsMemory(0, length));
            }
        }

        public async Task CloseAsync(WebSocketCloseStatus status, string reason)
        {
            await _sendGate.WaitAsync();
            try
            {
                if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(status, reason, timeout.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
            finally { _sendGate.Release(); }
        }
    }
}
