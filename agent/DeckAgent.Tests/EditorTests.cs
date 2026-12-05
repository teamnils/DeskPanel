using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

public class ValidatorTests
{
    private static List<string> Errors(Action<DeckConfig> change)
    {
        var cfg = DeckConfig.CreateDefault();
        cfg.Pin = "1234"; // a fresh config has none; saving one requires it
        change(cfg);
        using var dir = new TempDir();
        return ConfigValidator.Validate(cfg, new IconStore(dir.Path).Exists);
    }

    [Fact]
    public void Default_config_is_valid_including_all_its_icons() => Assert.Empty(Errors(_ => { }));

    [Fact]
    public void Broken_configs_are_refused()
    {
        var breakers = new Action<DeckConfig>[]
        {
            c => c.Accent = "red",
            c => c.Pin = "12ab",
            c => c.Pin = "123",
            c => c.StartPage = "nope",
            c => c.Pages[0].Folder = true,
            c => c.Pages[0].Cols = 99,
            c => c.Pages[0].Buttons[1].Id = c.Pages[0].Buttons[0].Id,
            c => c.Pages[0].Buttons[1].Pos = c.Pages[0].Buttons[0].Pos,
            c => c.Pages[0].Buttons[0].Pos = 12,
            c => c.Pages[0].Buttons[0].Icon = "set:does-not-exist",
            c => c.Pages[0].Buttons[0].Icon = "img:../../config",
            c => c.Pages[0].Buttons[0].Action = new() { Type = "url", Url = "file:///c:/x" },
            c => c.Pages[0].Buttons[0].Action = new() { Type = "page", Page = "missing" },
            c => c.Pages[0].Buttons[0].Action = new() { Type = "hotkey", Keys = "ctrl+nope" },
            c => c.Pages[0].Buttons[0].Action = new() { Type = "volume", Op = "set", Level = 101 },
            c => c.Pages[0].Buttons[0].Action = new() { Type = "multi", Steps = [new() { Type = "multi", Steps = [new() { Type = "mic" }] }] },
            c => c.Pages[0].Buttons[0].Action = new() { Type = "raw" },
            c => c.Pages.Add(new Page { Id = "main", Name = "twice" }),
        };
        for (var i = 0; i < breakers.Length; i++) Assert.True(Errors(breakers[i]).Count > 0, $"case {i} was accepted");
    }

    [Fact]
    public void Old_icon_names_are_upgraded_on_load()
    {
        using var dir = new TempDir();
        var cfg = DeckConfig.CreateDefault();
        cfg.Pin = "1234";
        cfg.Pages[0].Buttons[1].Icon = "prev";
        cfg.Pages[0].Buttons[0].Icon = "mic";
        new ConfigStore(dir.Path).Save(cfg);
        var loaded = new ConfigStore(dir.Path).LoadOrCreate();
        Assert.Equal("set:skip-back", loaded.Pages[0].Buttons[1].Icon);
        Assert.Equal("set:mic", loaded.Pages[0].Buttons[0].Icon);
        Assert.Empty(ConfigValidator.Validate(loaded, new IconStore(dir.Path).Exists));
    }
}

public sealed class EditorTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeSystem _system = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private ConfigStore _store = null!;
    private DeckServer _server = null!;
    private EditorServer _editor = null!;
    private HttpClient _http = null!;

    private CancellationToken Ct => _timeout.Token;
    private string Origin => $"http://127.0.0.1:{_editor.Port}";

    public async Task InitializeAsync()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate().Pin = "4711";
        var executor = new ActionExecutor(_system);
        _server = new DeckServer(_store, executor, null, _ => false, new ServerOptions { LoopbackOnly = true, Port = 0 });
        await _server.StartAsync();
        _editor = new EditorServer(_store, new IconStore(_dir.Path), executor, _server.NavigateAsync,
            () => Task.FromResult<string?>(@"C:\picked.exe"));
        await _editor.StartAsync(0);
        _http = NewHttp();
        Assert.Equal(HttpStatusCode.Redirect, (await _http.GetAsync(_editor.CreateLoginUrl(), Ct)).StatusCode);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _editor.DisposeAsync();
        await _server.DisposeAsync();
        _dir.Dispose();
    }

    private HttpClient NewHttp() => new(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
    {
        BaseAddress = new Uri(Origin),
    };

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, string? origin = null, string? host = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
        {
            var json = body as string ?? JsonSerializer.Serialize(body ?? new { }, ConfigStore.Json);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            request.Headers.Add("Origin", origin ?? Origin);
        }
        if (host is not null) request.Headers.Host = host;
        return _http.SendAsync(request, Ct);
    }

    private async Task<JsonObject> GetJson(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();

    private async Task<JsonObject> Editable() => await GetJson(await Send(HttpMethod.Get, "/api/config", null));

    private async Task<DeckClient> Phone()
    {
        var client = new DeckClient();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{_server.Port}/ws"), Ct);
        Assert.True(await client.AuthenticateAsync(_store.Current.Token, Ct));
        await client.WaitForAsync("config", Ct);
        return client;
    }

    [Fact]
    public async Task Without_a_session_nothing_is_served_and_login_codes_work_once()
    {
        using var stranger = NewHttp();
        foreach (var path in new[] { "/", "/editor.js", "/api/config", "/icons.json" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync("/login?code=guess", Ct)).StatusCode);

        var url = _editor.CreateLoginUrl();
        using var first = NewHttp();
        Assert.Equal(HttpStatusCode.Redirect, (await first.GetAsync(url, Ct)).StatusCode);
        using var second = NewHttp();
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync(url, Ct)).StatusCode);
    }

    [Fact]
    public async Task Foreign_host_foreign_origin_and_form_posts_are_refused()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/config", null, host: "evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(HttpMethod.Post, "/api/test", new { action = new { type = "lock" } }, origin: "http://evil.example")).StatusCode);
        var form = new HttpRequestMessage(HttpMethod.Post, "/api/token") { Content = new FormUrlEncodedContent([]) };
        form.Headers.Add("Origin", Origin);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(form, Ct)).StatusCode);
        Assert.Empty(_system.Calls);
    }

    [Fact]
    public async Task Editor_is_not_reachable_on_the_phone_port()
    {
        using var http = new HttpClient();
        foreach (var path in new[] { "/", "/api/config", "/api/test", "/login" })
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{_server.Port}{path}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Pages_come_with_a_content_security_policy_and_without_the_token()
    {
        var index = await Send(HttpMethod.Get, "/", null);
        Assert.Contains("default-src 'self'", index.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("editor.js", await index.Content.ReadAsStringAsync(Ct));
        var config = await (await Send(HttpMethod.Get, "/api/config", null)).Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(_store.Current.Token, config);
    }

    [Fact]
    public async Task A_saved_button_change_reaches_the_connected_phone()
    {
        using var phone = await Phone();
        var token = _store.Current.Token;
        var edit = await Editable();
        edit["pages"]![0]!["buttons"]![0]!["label"] = "Geändert";
        edit["token"] = "attacker-chosen";
        edit["port"] = 1;

        var response = await Send(HttpMethod.Put, "/api/config", edit.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var pushed = await phone.WaitForAsync("config", Ct);
        Assert.Equal("Geändert", pushed.GetProperty("pages")[0].GetProperty("buttons")[0].GetProperty("label").GetString());
        Assert.Equal(token, _store.Current.Token);
        Assert.Equal(8765, _store.Current.Port);
        Assert.Single(Directory.GetFiles(Path.Combine(_dir.Path, "backups")));
    }

    [Fact]
    public async Task Invalid_and_stale_saves_change_nothing()
    {
        var before = File.ReadAllText(_store.FilePath);
        var broken = await Editable();
        broken["accent"] = "pink";
        var response = await Send(HttpMethod.Put, "/api/config", broken.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Akzentfarbe", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "/api/config", "{ nonsense")).StatusCode);
        Assert.Equal(before, File.ReadAllText(_store.FilePath));

        var stale = await Editable();
        stale["revision"] = 99;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Put, "/api/config", stale.ToJsonString())).StatusCode);
        Assert.Equal(before, File.ReadAllText(_store.FilePath));
    }

    [Fact]
    public async Task New_token_disconnects_the_phone_immediately()
    {
        using var phone = await Phone();
        var old = _store.Current.Token;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/token", new { })).StatusCode);
        Assert.NotEqual(old, _store.Current.Token);
        while (await phone.ReceiveAsync(Ct) is not null) { }
        Assert.Equal((WebSocketCloseStatus)4001, phone.CloseStatus);
    }

    [Fact]
    public async Task Test_endpoint_runs_the_draft_action_and_navigates_the_phone()
    {
        using var phone = await Phone();
        var ok = await GetJson(await Send(HttpMethod.Post, "/api/test", new { action = new { type = "hotkey", keys = "f24" } }));
        Assert.True((bool)ok["ok"]!);
        Assert.Equal(["chord 87"], _system.Calls);

        await Send(HttpMethod.Post, "/api/test", new { action = new { type = "page", page = "main" } });
        Assert.Equal("main", (await phone.WaitForAsync("navigate", Ct)).GetProperty("page").GetString());

        var bad = await GetJson(await Send(HttpMethod.Post, "/api/test", new { action = new { type = "url", url = "file:///x" } }));
        Assert.False((bool)bad["ok"]!);
        Assert.Single(_system.Calls);
    }

    [Fact]
    public async Task Uploaded_images_are_reencoded_stored_and_sent_to_the_phone()
    {
        using var bitmap = new Bitmap(40, 20);
        using var raw = new MemoryStream();
        bitmap.Save(raw, ImageFormat.Bmp);
        var upload = await GetJson(await Send(HttpMethod.Post, "/api/icons/upload", new { data = Convert.ToBase64String(raw.ToArray()) }));
        var reference = (string)upload["icon"]!;
        Assert.StartsWith("img:", reference);

        var served = await Send(HttpMethod.Get, "/icons/img/" + reference[4..], null);
        using var stored = new Bitmap(await served.Content.ReadAsStreamAsync(Ct));
        Assert.Equal((192, 192), (stored.Width, stored.Height));
        Assert.Equal(ImageFormat.Png.Guid, stored.RawFormat.Guid);

        var edit = await Editable();
        edit["pages"]![0]!["buttons"]![0]!["icon"] = reference;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, "/api/config", edit.ToJsonString())).StatusCode);
        using var phone = await Phone();
        await phone.SendAsync(new { type = "icon", @ref = reference }, Ct);
        var icon = await phone.WaitForAsync("icon", Ct);
        Assert.Equal(reference, icon.GetProperty("ref").GetString());
        Assert.NotEmpty(icon.GetProperty("png").GetString()!);

        var svg = Convert.ToBase64String("<svg xmlns='http://www.w3.org/2000/svg'><script/></svg>"u8);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/icons/upload", new { data = svg })).StatusCode);
    }

    [Fact]
    public async Task Program_icons_are_extracted_large_with_transparency_and_network_paths_refused()
    {
        var result = await GetJson(await Send(HttpMethod.Post, "/api/icons/extract", new { path = "notepad.exe" }));
        var reference = (string)result["icon"]!;
        using var icon = new Bitmap(new IconStore(_dir.Path).ImagePath(reference)!);
        Assert.Equal(0, icon.GetPixel(0, 0).A);
        var opaque = 0;
        for (var x = 0; x < icon.Width; x += 4)
            for (var y = 0; y < icon.Height; y += 4)
                if (icon.GetPixel(x, y).A > 200) opaque++;
        Assert.True(opaque > 100, $"icon looks empty ({opaque} opaque samples)");

        foreach (var path in new[] { @"\\server\share\x.exe", @"C:\Windows\win.ini", "missing.exe" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/icons/extract", new { path })).StatusCode);
    }
}
