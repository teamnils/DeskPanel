using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckAgent.Core.Actions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DeckAgent.Core.Editor;

/// <summary>
/// The configuration UI. Its own listener on 127.0.0.1, never reachable from the network.
/// Anyone who gets a session can define actions, so: single-use login code, HttpOnly cookie,
/// exact Host check (DNS rebinding) and exact Origin check on writes (cross-site requests).
/// </summary>
public sealed partial class EditorServer : IAsyncDisposable
{
    private const long MaxBodyBytes = 3_000_000;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(60);

    private readonly ConfigStore _store;
    private static IReadOnlyList<(string Id, string Name)> Microphones() =>
#if WINDOWS
        Actions.Audio.Microphones();
#else
        Platform.LinuxActions.Microphones();
#endif

    private readonly IconStore _icons;
    private readonly ActionExecutor _executor;
    private readonly Func<string, Task> _navigate;
    private readonly Func<Task<string?>> _pickFile;
    private readonly ConcurrentDictionary<string, DateTime> _codes = new();
    private readonly ConcurrentDictionary<string, byte> _sessions = new();
    private WebApplication? _app;

    public int Port { get; private set; }

    private readonly DeckServer? _server;

    public EditorServer(ConfigStore store, IconStore icons, ActionExecutor executor,
        Func<string, Task> navigate, Func<Task<string?>> pickFile, DeckServer? server = null)
    {
        (_store, _icons, _executor, _navigate, _pickFile, _server) = (store, icons, executor, navigate, pickFile, server);
    }

    private object HotspotState()
    {
        var status = _server?.Hotspot?.Status;
        return new
        {
            supported = status?.Supported == true,
            running = status?.Running == true,
            clients = status?.Clients ?? 0,
            error = status?.Error,
            phones = _server?.PhonePaths ?? [],
        };
    }

    private object PairingState()
    {
        var window = _server?.Pairing.Current;
        var addresses = _server is null ? [] : LanAddresses().Select(ip => ip.ToString()).ToArray();
        var downloads = addresses.Select(ip => $"http://{ip}:{_server!.Port}/app").ToArray();
        return new
        {
            pinSet = _store.Current.Pin.Length > 0,
            open = window is not null,
            code = window?.Code,
            secondsLeft = window is null ? 0 : (int)window.Value.Left.TotalSeconds,
            paired = _server?.Pairing.Succeeded ?? false,
            apk = _server is not null && File.Exists(_server.ApkPath),
            urls = downloads,
            qr = window is null || addresses.Length == 0 ? null : QrCodes.Image(QrCodes.PairLink(addresses, _server!.Port, window.Value.Code)),
            appQr = window is null || downloads.Length == 0 || !File.Exists(_server!.ApkPath) ? null : QrCodes.Image(downloads[0]),
        };
    }

    // Adapters with a gateway first: virtual ones usually have none.
    private static IEnumerable<string> LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Count)
            .Where(p => p.GatewayAddresses.Count > 0)
            .SelectMany(p => p.UnicastAddresses)
            .Select(u => u.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IpFilter.IsAllowed(a) && !System.Net.IPAddress.IsLoopback(a))
            .Select(a => a.ToString());

    /// <summary>A URL that logs one browser in, once, within a minute.</summary>
    public string CreateLoginUrl(bool setup = false)
    {
        var code = Secret();
        _codes[code] = DateTime.UtcNow;
        return $"http://127.0.0.1:{Port}/login?code={code}{(setup ? "&page=setup" : "")}";
    }

    public async Task StartAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(System.Net.IPAddress.Loopback, port);
            k.Limits.MaxRequestBodySize = MaxBodyBytes;
        });
        _app = builder.Build();
        _app.Use(GuardAsync);
        Map(_app);
        await _app.StartAsync();
        Port = new Uri(_app.Urls.First()).Port;
        Log.Write($"editor listening on 127.0.0.1:{Port}");
    }

    private string CookieName => $"dp_session_{Port}"; // cookies are shared across ports of one host

    private async Task GuardAsync(HttpContext ctx, RequestDelegate next)
    {
        var request = ctx.Request;
        var headers = ctx.Response.Headers;
        headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cache-Control"] = "no-store";

        var host = request.Host.Value;
        if (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}") { ctx.Response.StatusCode = 403; return; }

        if (request.Path == "/login") { await next(ctx); return; }

        if (!request.Cookies.TryGetValue(CookieName, out var session) || !_sessions.ContainsKey(session))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync(Lang.T("Sitzung abgelaufen. Bitte den Editor über das Tray-Symbol neu öffnen."));
            return;
        }

        if (!HttpMethods.IsGet(request.Method) &&
            (request.Headers.Origin.ToString() != $"http://{host}" || !request.HasJsonContentType()))
        {
            ctx.Response.StatusCode = 403;
            return;
        }
        await next(ctx);
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/login", (HttpContext ctx) =>
        {
            var code = ctx.Request.Query["code"].ToString();
            if (!_codes.TryRemove(code, out var created) || DateTime.UtcNow - created > CodeLifetime)
                return Results.Text(Lang.T("Link ungültig oder abgelaufen. Bitte über das Tray-Symbol neu öffnen."), statusCode: 401);
            var session = Secret();
            _sessions[session] = 0;
            ctx.Response.Cookies.Append(CookieName, session, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
            // A fixed list: the link never decides where to go on its own.
            return Results.Redirect(ctx.Request.Query["page"] == "setup" ? "/setup" : "/");
        });

        app.MapGet("/", () => Asset("index.html", "text/html; charset=utf-8"));
        app.MapGet("/editor.css", () => Asset("editor.css", "text/css; charset=utf-8"));
        app.MapGet("/editor.js", () => Asset("editor.js", "text/javascript; charset=utf-8"));
        app.MapGet("/icons.json", () => Results.Bytes(IconStore.SetJson, "application/json"));
        app.MapGet("/icons/img/{hash}", (string hash) =>
            _icons.ImagePath("img:" + hash) is { } path ? Results.File(path, "image/png") : Results.NotFound());

        MapSetup(app);

        app.MapGet("/api/config", () => Results.Json(Editable(_store.Current), ConfigStore.Json));
        // The cast matters: as a plain RequestDelegate the returned result would be thrown away.
        app.MapPut("/api/config", (Delegate)SaveAsync);

        app.MapPost("/api/token", () =>
        {
            var next = ConfigStore.Clone(_store.Current);
            next.Token = DeckConfig.NewToken();
            _store.Save(next);
            Log.Write("token regenerated from the editor");
            return Results.Json(new { revision = _store.Current.Revision });
        });

        // Language of the PC side: "auto" follows the system. The English table is sent along, German is the key.
        app.MapGet("/api/language", () => Results.Json(new { setting = Lang.Setting, language = Lang.Current, table = Lang.EnglishTable }));
        app.MapPut("/api/language", async (LanguageRequest r) =>
        {
            if (r.Setting is not ("auto" or "de" or "en")) return Results.Json(new { errors = new[] { "language" } }, statusCode: 400);
            var before = Lang.Current;
            Lang.SetSetting(r.Setting);
            // Plugin names and the plugins' own texts follow the language: read them again.
            if (before != Lang.Current && _server?.Plugins is { } plugins) await plugins.ReloadAsync();
            return Results.Json(new { setting = Lang.Setting, language = Lang.Current, table = Lang.EnglishTable });
        });

        app.MapGet("/api/diagnostics", () => Results.Json(new { text = _server?.DiagnosticsText() ?? "" }));
        app.MapGet("/api/usb", () => Results.Json(new { state = _server?.Usb?.State ?? "off", phones = _server?.PhonePaths ?? [] }));
        app.MapGet("/api/mics", () => Results.Json(Microphones().Select(m => new { id = m.Id, name = m.Name }), ConfigStore.Json));
        app.MapGet("/api/plugins", () => Results.Json(PluginList(), ConfigStore.Json));
        app.MapPost("/api/plugins/reload", async () =>
        {
            if (_server?.Plugins is { } plugins) await plugins.ReloadAsync();
            return Results.Json(PluginList(), ConfigStore.Json);
        });
        app.MapPost("/api/plugins/test", async (TestPluginRequest r, CancellationToken ct) =>
        {
            if (_server?.Plugins is not { } plugins) return Results.Json(new { ok = false, message = "" });
            var (ok, message) = await plugins.TestAsync(r.Plugin ?? "", ct);
            return Results.Json(new { ok, message });
        });
        app.MapPost("/api/plugins/options", async (OptionsRequest r, CancellationToken ct) =>
        {
            if (_server?.Plugins is not { } plugins) return Results.NotFound();
            try { return Results.Json(new { options = await plugins.OptionsAsync(r.Plugin ?? "", r.Action ?? "", r.Field ?? "", ct) }, ConfigStore.Json); }
            catch (InvalidOperationException e) { return Results.Json(new { errors = new[] { e.Message } }, statusCode: 400); }
        });

        app.MapGet("/api/hotspot", async (CancellationToken ct) =>
        {
            if (_server?.Hotspot is { } hotspot) await hotspot.RefreshAsync(ct);
            return Results.Json(HotspotState(), ConfigStore.Json);
        });
        app.MapPost("/api/hotspot", async (HotspotRequest r, CancellationToken ct) =>
        {
            if (_server?.Hotspot is not { } hotspot) return Results.NotFound();
            Log.Write($"hotspot switched {(r.On ? "on" : "off")} from the editor");
            await hotspot.SwitchAsync(r.On, ct);
            return Results.Json(HotspotState(), ConfigStore.Json);
        });

        app.MapGet("/api/pairing", () => Results.Json(PairingState(), ConfigStore.Json));
        app.MapPost("/api/pairing", (PairingRequest r) =>
        {
            if (_server is null) return Results.NotFound();
            if (!r.Open) _server.Pairing.Close();
            else if (_store.Current.Pin.Length == 0)
                return Results.Json(new { errors = new[] { Lang.T("Erst eine PIN setzen und speichern.") } }, statusCode: 400);
            else
            {
                _server.Pairing.Open();
                Log.Write("pairing opened from the editor"); // never log the code
            }
            return Results.Json(PairingState(), ConfigStore.Json);
        });

        app.MapPost("/api/icons/upload", (UploadRequest r) => Icon(() => _icons.AddImage(Convert.FromBase64String(r.Data ?? ""))));
        app.MapPost("/api/icons/extract", (PathRequest r) => Icon(() => _icons.AddFromProgram(r.Path ?? "")));

        // A second request replaces an open dialog (see FilePicker), so there is no "busy" answer.
        app.MapPost("/api/browse", async () => Results.Json(new { path = await _pickFile() }));

        // Runs an action that need not be saved yet, so a button can be tried while editing.
        app.MapPost("/api/test", async (TestRequest r, CancellationToken ct) =>
        {
            var pages = _store.Current.Pages.Select(p => p.Id).ToHashSet();
            if (r.Action?.Type == ActionTypes.Page && r.Action.Page is { } target) pages.Add(target);
            if (r.Action is null || ConfigValidator.ValidateAction(r.Action, pages, 0) is not null)
                return Results.Json(new { ok = false, error = r.Action is null ? "Keine Aktion." : ConfigValidator.ValidateAction(r.Action, pages, 0) });
            try
            {
                // The delay lets the user switch to the window that should receive keys.
                await Task.Delay(Math.Clamp(r.DelayMs, 0, 5000), ct);
                await Task.Run(() => _executor.ExecuteAsync(r.Action, _navigate, ct), ct);
                Log.Write($"editor test type={r.Action.Type} ok");
                return Results.Json(new { ok = true });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Write($"editor test type={r.Action.Type} failed: {e.Message}");
                return Results.Json(new { ok = false, error = e.Message });
            }
        });
    }

    private async Task<IResult> SaveAsync(HttpContext ctx)
    {
        DeckConfig? incoming;
        try { incoming = await JsonSerializer.DeserializeAsync<DeckConfig>(ctx.Request.Body, ConfigStore.Json, ctx.RequestAborted); }
        catch (JsonException) { return Invalid([Lang.T("Die Daten sind nicht lesbar.")]); }
        if (incoming is null) return Invalid(["Keine Daten."]);

        // Token and ports are not editable; whatever the browser sent for them is ignored.
        var current = _store.Current;
        (incoming.Token, incoming.Port, incoming.DiscoveryPort, incoming.EditorPort) =
            (current.Token, current.Port, current.DiscoveryPort, current.EditorPort);
        // Write-only like a password: an empty field means "keep". It is dropped with the URL.
        if (string.IsNullOrEmpty(incoming.ChefToken))
            incoming.ChefToken = string.IsNullOrEmpty(incoming.ChefUrl) ? "" : current.ChefToken;

        // Write-only as well: an empty password keeps the stored one.
        incoming.Hotspot ??= current.Hotspot;
        if (string.IsNullOrEmpty(incoming.Hotspot.Password)) incoming.Hotspot.Password = current.Hotspot.Password;

        incoming.Plugins ??= [];
        KeepSecrets(incoming, current);

        var errors = ConfigValidator.Validate(incoming, _icons.Exists);
        if (errors.Count > 0) return Invalid(errors);
        if (!_store.TrySave(incoming, incoming.Revision))
            return Results.Json(new { errors = new[] { Lang.T("Die Konfiguration wurde inzwischen woanders geändert. Bitte neu laden.") } }, statusCode: 409);
        Log.Write($"config saved from the editor, revision {_store.Current.Revision}");
        return Results.Json(new { revision = _store.Current.Revision });

        static IResult Invalid(IEnumerable<string> errors) => Results.Json(new { errors }, statusCode: 400);
    }

    private object PluginList() => _server?.Plugins?.Describe(_store.Current) ?? [];

    private bool IsSecret(string plugin, string key) => _server?.Plugins?.IsSecret(plugin)(key) ?? true;

    /// <summary>Secret fields are write-only: nothing sent means "keep what is stored".</summary>
    private void KeepSecrets(DeckConfig incoming, DeckConfig current)
    {
        foreach (var (id, saved) in current.Plugins)
        {
            if (!incoming.Plugins.TryGetValue(id, out var next)) { incoming.Plugins[id] = saved; continue; }
            foreach (var (key, value) in saved.Values)
                if (IsSecret(id, key) && string.IsNullOrEmpty(next.Values?.GetValueOrDefault(key)))
                    (next.Values ??= [])[key] = value;
        }
    }

    private JsonObject Editable(DeckConfig config)
    {
        var node = JsonSerializer.SerializeToNode(config, ConfigStore.Json)!.AsObject();
        node.Remove("token"); // the editor never needs to see it
        node.Remove("chefToken");
        node["hasChefToken"] = config.ChefToken.Length > 0;
        if (node["hotspot"] is JsonObject hotspot)
        {
            hotspot.Remove("password");
            hotspot["hasPassword"] = config.Hotspot.Password.Length > 0;
        }
        if (node["plugins"] is JsonObject plugins)
            foreach (var (id, plugin) in plugins)
                if (plugin?["values"] is JsonObject values)
                    foreach (var key in values.Select(v => v.Key).Where(k => IsSecret(id, k)).ToList()) values.Remove(key);
        return node;
    }

    private static IResult Icon(Func<string> add)
    {
        try { return Results.Json(new { icon = add() }); }
        catch (Exception e) when (e is InvalidDataException or FormatException or IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { errors = new[] { e.Message } }, statusCode: 400);
        }
    }

    private static IResult Asset(string name, string type)
    {
        var stream = typeof(EditorServer).Assembly.GetManifestResourceStream("editor." + name);
        return stream is null ? Results.NotFound() : Results.Stream(stream, type);
    }

    private static string Secret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    private sealed record PairingRequest(bool Open);
    private sealed record HotspotRequest(bool On);
    private sealed record OptionsRequest(string? Plugin, string? Action, string? Field);
    private sealed record TestPluginRequest(string? Plugin);
    private sealed record UploadRequest(string? Data);
    private sealed record PathRequest(string? Path);

    private sealed record LanguageRequest(string? Setting);
    private sealed record TestRequest(ActionDef? Action, int DelayMs);
}
