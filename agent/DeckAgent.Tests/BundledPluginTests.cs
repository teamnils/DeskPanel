using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DeckAgent.Tests;

/// <summary>Runs one of the bundled plugins from a copy, with some buttons configured.</summary>
internal sealed class PluginRig : IAsyncDisposable
{
    private readonly TempDir _dir = new();
    public ConfigStore Store { get; }
    public PluginManager Plugins { get; }

    public PluginRig(string plugin)
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo!.FullName, "DeskPanel.slnx"))) repo = repo.Parent;
        var target = Path.Combine(_dir.Path, "plugins", plugin);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(Path.Combine(repo.FullName, "plugins", plugin)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        Store = new ConfigStore(_dir.Path);
        Store.LoadOrCreate();
        Plugins = new PluginManager(Path.Combine(_dir.Path, "plugins"), Store, new DirectLauncher());
    }

    /// <summary>Enables the plugin; button n gets the n-th action. Returns the button ids.</summary>
    public async Task<string[]> StartAsync(string plugin, Dictionary<string, string> settings, params (string Action, Dictionary<string, string> Params)[] actions)
    {
        var next = ConfigStore.Clone(Store.Current);
        next.Plugins[plugin] = new PluginConfig { Enabled = true, Values = settings };
        for (var i = 0; i < actions.Length; i++)
            next.Pages[0].Buttons[i].Action = new() { Type = ActionTypes.Plugin, Plugin = plugin, PluginAction = actions[i].Action, Params = actions[i].Params };
        Store.Save(next);
        await Plugins.ReloadAsync();
        return next.Pages[0].Buttons.Take(actions.Length).Select(b => b.Id).ToArray();
    }

    public JsonObject Describe() => JsonSerializer.SerializeToNode(Plugins.Describe(Store.Current)[0], ConfigStore.Json)!.AsObject();

    public static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 200; i++, await Task.Delay(100))
            if (done()) return;
        Assert.Fail("timed out waiting for " + what);
    }

    public async ValueTask DisposeAsync()
    {
        await Plugins.DisposeAsync();
        for (var i = 0; i < 20; i++, await Task.Delay(200))
        {
            try { _dir.Dispose(); return; }
            catch (IOException) { }
        }
    }
}

/// <summary>Just enough of obs-websocket 5, with the real authentication scheme.</summary>
internal sealed class MockObs : IAsyncDisposable
{
    private WebApplication? _app;
    private WebSocket? _socket;
    public int Port { get; private set; }
    public bool Recording, Muted;
    public string Scene = "Spiel";
    public readonly List<string> Requests = [];

    public static async Task<MockObs> StartAsync(string password)
    {
        var mock = new MockObs();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        mock._app = builder.Build();
        mock._app.UseWebSockets();
        mock._app.Map("/", ctx => mock.ServeAsync(ctx, password));
        await mock._app.StartAsync();
        mock.Port = new Uri(mock._app.Urls.First()).Port;
        return mock;
    }

    private static string Hash(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private async Task ServeAsync(HttpContext ctx, string password)
    {
        using var socket = await ctx.WebSockets.AcceptWebSocketAsync("obswebsocket.json");
        await Send(socket, new { op = 0, d = new { rpcVersion = 1, authentication = new { challenge = "chal", salt = "salt" } } });
        var identify = await Receive(socket);
        if (identify?["d"]?["authentication"]?.ToString() != Hash(Hash(password + "salt") + "chal"))
        {
            await socket.CloseOutputAsync((WebSocketCloseStatus)4009, "auth", default);
            return;
        }
        await Send(socket, new { op = 2, d = new { negotiatedRpcVersion = 1 } });
        _socket = socket;
        while (await Receive(socket) is { } m)
        {
            var d = m["d"]!.AsObject();
            var type = d["requestType"]!.ToString();
            Requests.Add(type);
            object data = new { };
            string? changed = null;
            switch (type)
            {
                case "GetRecordStatus": data = new { outputActive = Recording }; break;
                case "GetStreamStatus": data = new { outputActive = false }; break;
                case "GetSceneList": data = new { currentProgramSceneName = Scene, scenes = new[] { new { sceneName = "Pause" }, new { sceneName = "Spiel" } } }; break;
                case "GetInputList": data = new { inputs = new[] { new { inputName = "Mikrofon Ü" } } }; break;
                case "GetInputMute": data = new { inputMuted = Muted }; break;
                case "ToggleInputMute": Muted = !Muted; data = new { inputMuted = Muted }; break;
                case "ToggleRecord": Recording = !Recording; changed = "RecordStateChanged"; break;
                case "SetCurrentProgramScene": Scene = d["requestData"]!["sceneName"]!.ToString(); changed = "CurrentProgramSceneChanged"; break;
            }
            var ok = type != "ToggleStream";
            await Send(socket, new { op = 7, d = new { requestType = type, requestId = d["requestId"]!.ToString(), requestStatus = new { result = ok, code = ok ? 100 : 500, comment = ok ? null : "kein Stream eingerichtet" }, responseData = data } });
            if (changed is not null)
                await Send(socket, new { op = 5, d = new { eventType = changed, eventData = new { outputActive = Recording, sceneName = Scene } } });
        }
    }

    private static Task Send(WebSocket socket, object message) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, default);

    private static async Task<JsonObject?> Receive(WebSocket socket)
    {
        var buffer = new byte[8192];
        try
        {
            var result = await socket.ReceiveAsync(buffer, default);
            return result.MessageType == WebSocketMessageType.Close ? null : JsonNode.Parse(buffer.AsSpan(0, result.Count))!.AsObject();
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        _socket?.Abort();
        if (_app is not null) await _app.DisposeAsync();
    }
}

public class BundledPluginTests
{
    [Fact]
    public async Task Mirror_touch_is_off_by_default_maps_into_the_picture_and_resets_on_leaving()
    {
        // Dry run: positions are logged, nothing is clicked.
        Environment.SetEnvironmentVariable("DESKPANEL_DRYRUN", "1");
        var logDir = Path.Combine(Path.GetTempPath(), $"deskpanel-touch-{Guid.NewGuid():N}");
        try
        {
            Log.Init(logDir);
            await using var rig = new PluginRig("spiegel");
            bool? touch = null;
            var pictures = 0;
            rig.Plugins.PageData += (_, data) =>
            {
                touch = (bool?)data["touch"];
                if (data["jpg"] is not null) pictures++;
            };
            await rig.StartAsync("spiegel", new() { ["source"] = "primary" });
            await PluginRig.Until(() => rig.Describe()["status"]!.ToString() == "Läuft", "ready");
            const string page = "plugin:spiegel:main";
            // The rate limit of the manager and a busy test run can shift lines between files: read them all.
            string Logged() => string.Concat(Directory.GetFiles(logDir, "*", SearchOption.AllDirectories).Select(f =>
            {
                using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return new StreamReader(stream).ReadToEnd();
            }));

            rig.Plugins.PageOpen(page, true);
            await PluginRig.Until(() => pictures > 0, "picture");
            Assert.False(touch);
            rig.Plugins.RunPageInput(page, "tap", 0.5, 0.5, 0);
            await Task.Delay(800);
            Assert.DoesNotContain("input tap", Logged());

            await rig.Plugins.RunPageActionAsync(page, "touch", default);
            await PluginRig.Until(() => touch == true, "touch on");
            rig.Plugins.RunPageInput(page, "tap", 0, 0, 0);
            rig.Plugins.RunPageInput(page, "down", 0.5, 0.5, 0);
            await PluginRig.Until(() => Logged().Contains("input down") || Logged().Contains("input blocked down"), "drag start");

            // Leaving the page releases the button and switches touch off again.
            rig.Plugins.PageOpen(page, false);
            await PluginRig.Until(() => Logged().Contains("touch off"), "touch off");
            if (Logged().Contains("input down")) Assert.Contains("input release", Logged());
            rig.Plugins.PageOpen(page, true);
            touch = null;
            await PluginRig.Until(() => touch is not null, "reopened");
            Assert.False(touch);
            Assert.Matches("input (tap 0 0|blocked tap)", Logged());
        }
        finally { Environment.SetEnvironmentVariable("DESKPANEL_DRYRUN", null); }
    }

    [Fact]
    public async Task Mirror_sends_jpeg_frames_only_while_the_page_is_open()
    {
        await using var rig = new PluginRig("spiegel");
        var frames = new List<string>();
        var notes = 0;
        rig.Plugins.PageData += (_, data) =>
        {
            // Only the shape is checked; the picture itself is not kept.
            if (data["jpg"]?.ToString() is { } jpg) frames.Add(jpg.Length < 64_000 && jpg.StartsWith("/9j/") ? "ok" : "bad");
            else notes++;
        };
        await rig.StartAsync("spiegel", new() { ["fps"] = "10" });
        await PluginRig.Until(() => rig.Describe()["status"]!.ToString() == "Läuft", "ready");
        await Task.Delay(1000);
        Assert.Empty(frames);

        rig.Plugins.PageOpen("plugin:spiegel:main", true);
        await PluginRig.Until(() => frames.Count + notes >= 1, "first frame");
        var before = frames.Count + notes;
        await Task.Delay(3000);
        var perSecond = (frames.Count + notes - before) / 3.0;
        Assert.True(perSecond >= 4, $"only {perSecond:F1} frames per second");
        Assert.DoesNotContain("bad", frames);
        await rig.Plugins.RunPageActionAsync("plugin:spiegel:main", "next", default);
        await rig.Plugins.RunPageActionAsync("plugin:spiegel:main", "screen", default);

        rig.Plugins.PageOpen("plugin:spiegel:main", false);
        await Task.Delay(1000);
        var stopped = frames.Count + notes;
        await Task.Delay(1500);
        Assert.Equal(stopped, frames.Count + notes);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "deskpanel-mirror-rate.txt"), $"{perSecond:F1} fps, {frames.Count} pictures, {notes} notes");
    }

    [Fact]
    public async Task Discord_presses_the_configured_keys_and_posts_to_the_webhook_without_pings()
    {
        // Dry run: no real key presses, and a local webhook is accepted.
        Environment.SetEnvironmentVariable("DESKPANEL_DRYRUN", "1");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var hook = builder.Build();
        var posts = new List<string>();
        hook.MapPost("/hook/{status:int}", async (HttpContext ctx, int status) =>
        {
            posts.Add(await new StreamReader(ctx.Request.Body).ReadToEndAsync());
            ctx.Response.StatusCode = status;
        });
        await hook.StartAsync();
        var url = hook.Urls.First() + "/hook/204";
        try
        {
            await using var rig = new PluginRig("discord");
            Log.Init(Path.Combine(Path.GetTempPath(), "deskpanel-discord-test"));
            await rig.StartAsync("discord", new() { ["webhook"] = url, ["muteKeys"] = "ctrl+alt+f13" });
            await PluginRig.Until(() => rig.Describe()["status"]!.ToString().StartsWith("Bereit"), "ready");

            await rig.Plugins.RunActionAsync("discord", "mute", null, default);
            await rig.Plugins.RunActionAsync("discord", "message", new Dictionary<string, string> { ["text"] = "Hallo @everyone ü" }, default);
            var post = JsonNode.Parse(Assert.Single(posts))!;
            Assert.Equal("Hallo @everyone ü", post["content"]!.ToString());
            Assert.Empty((JsonArray)post["allowed_mentions"]!["parse"]!);
            Assert.DoesNotContain(url, rig.Describe().ToJsonString());

            var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Plugins.RunActionAsync("discord", "message", null, default));
            Assert.Contains("Nachrichtentext", empty.Message);

            await using var broken = new PluginRig("discord");
            await broken.StartAsync("discord", new() { ["webhook"] = hook.Urls.First() + "/hook/404", ["muteKeys"] = "ctrl+nope" });
            await PluginRig.Until(() => broken.Describe()["status"]!.ToString().Contains("nope"), "bad keys reported");
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                broken.Plugins.RunActionAsync("discord", "message", new Dictionary<string, string> { ["text"] = "x" }, default));
            Assert.Contains("HTTP 404", refused.Message);
            Assert.DoesNotContain("/hook/", refused.Message);

            // A foreign address is never contacted.
            await using var foreign = new PluginRig("discord");
            await foreign.StartAsync("discord", new() { ["webhook"] = "https://example.com/api/webhooks/1/x" });
            var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                foreign.Plugins.RunActionAsync("discord", "message", new Dictionary<string, string> { ["text"] = "x" }, default));
            Assert.Contains("keine Discord-Webhook-URL", wrong.Message);
        }
        finally { Environment.SetEnvironmentVariable("DESKPANEL_DRYRUN", null); }
    }

    [Fact]
    public async Task Obs_logs_in_switches_toggles_and_shows_live_state()
    {
        await using var obs = await MockObs.StartAsync("geheim-123");
        await using var rig = new PluginRig("obs");
        var b = await rig.StartAsync("obs", new() { ["password"] = "geheim-123", ["port"] = obs.Port.ToString() },
            ("record", []), ("mute", new() { ["source"] = "Mikrofon Ü" }), ("scene", new() { ["scene"] = "Pause" }), ("stream", []));
        LiveState? State(int i) => rig.Plugins.States().GetValueOrDefault(b[i]);

        await PluginRig.Until(() => State(0)?.Active == false && State(1)?.Active == false, "connection");
        Assert.Contains("verbunden", rig.Describe()["status"]!.ToString());

        await rig.Plugins.RunActionAsync("obs", "record", null, default);
        await PluginRig.Until(() => State(0) is { Active: true, Text: "REC" }, "recording state");
        await rig.Plugins.RunActionAsync("obs", "mute", new Dictionary<string, string> { ["source"] = "Mikrofon Ü" }, default);
        await PluginRig.Until(() => State(1) is { Active: true, Text: "STUMM" }, "mute state");
        await rig.Plugins.RunActionAsync("obs", "scene", new Dictionary<string, string> { ["scene"] = "Pause" }, default);
        await PluginRig.Until(() => State(2)?.Text == "AKTIV", "scene state");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Plugins.RunActionAsync("obs", "stream", null, default));
        Assert.Contains("kein Stream eingerichtet", error.Message);
        var scenes = await rig.Plugins.OptionsAsync("obs", "scene", "scene", default);
        Assert.Equal(["Spiel", "Pause"], scenes.Select(s => s.Value));
        Assert.Equal("Mikrofon Ü", (await rig.Plugins.OptionsAsync("obs", "mute", "source", default)).Single().Value);

        // OBS goes away: states become unknown, actions explain why.
        await obs.DisposeAsync();
        await PluginRig.Until(() => State(0)?.Active is null, "disconnect");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Plugins.RunActionAsync("obs", "record", null, default));
    }

    [Fact]
    public async Task Obs_reports_a_wrong_password_without_revealing_it()
    {
        await using var obs = await MockObs.StartAsync("richtig");
        await using var rig = new PluginRig("obs");
        await rig.StartAsync("obs", new() { ["password"] = "falsches-passwort", ["port"] = obs.Port.ToString() });
        await PluginRig.Until(() => rig.Describe()["status"]!.ToString().Contains("Passwort falsch"), "password error");
        Assert.DoesNotContain("falsches-passwort", rig.Describe().ToJsonString());
        Assert.Empty(obs.Requests);
    }
}
