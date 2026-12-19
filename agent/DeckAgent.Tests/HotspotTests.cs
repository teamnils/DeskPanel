using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

public sealed class HotspotTests : IDisposable
{
    private const string Secret = "secret-wifi-pass-1";
    private readonly TempDir _dir = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
    private readonly ConfigStore _store;

    private CancellationToken Ct => _timeout.Token;

    public HotspotTests()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        Log.Init(_dir.Path);
    }

    public void Dispose() => _dir.Dispose();

    private sealed class FakeDriver : IHotspotDriver
    {
        public string State = "off";
        public string? Problem;
        public string? StartProblem;
        public readonly List<string> Calls = [];

        private HotspotReply Now() => new(State, State == "on" ? 1 : 0, Problem);
        public Task<HotspotReply> StatusAsync(CancellationToken ct) => Task.FromResult(Now());

        public Task<HotspotReply> StartAsync(string ssid, string password, CancellationToken ct)
        {
            Calls.Add("start " + ssid);
            if (StartProblem is not null) return Task.FromResult(new HotspotReply("off", Error: StartProblem, Detail: "no " + password));
            State = "on";
            return Task.FromResult(new HotspotReply("on", TimeoutDisabled: true));
        }

        public Task<HotspotReply> StopAsync(bool restoreTimeout, CancellationToken ct)
        {
            Calls.Add(restoreTimeout ? "stop restore" : "stop");
            State = "off";
            return Task.FromResult(Now());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private void Settings(bool enabled, string password = Secret, string ssid = "DeskPanel")
    {
        var next = ConfigStore.Clone(_store.Current);
        next.Hotspot = new HotspotConfig { Enabled = enabled, Ssid = ssid, Password = password };
        _store.Save(next);
    }

    private string LogText() => File.Exists(Path.Combine(_dir.Path, "logs", "agent.log"))
        ? File.ReadAllText(Path.Combine(_dir.Path, "logs", "agent.log")) : "";

    [Fact]
    public async Task Starts_when_off_restarts_when_it_went_off_and_stops_only_its_own_at_exit()
    {
        Settings(enabled: true);
        var driver = new FakeDriver();
        await using (var hotspot = new HotspotService(_store, driver))
        {
            await hotspot.TickAsync(Ct);
            await hotspot.TickAsync(Ct); // running: left alone
            Assert.Equal(["start DeskPanel"], driver.Calls);
            Assert.True(hotspot.Status is { Running: true, Owned: true, Error: null });

            driver.State = "off"; // Windows switched it off
            await hotspot.TickAsync(Ct);
            Assert.Equal(2, driver.Calls.Count);
        }
        Assert.Equal("stop restore", driver.Calls[^1]);
        Assert.False(File.Exists(Path.Combine(_dir.Path, "hotspot.started")));
        Assert.DoesNotContain(Secret, LogText());
    }

    [Fact]
    public async Task A_hotspot_that_already_runs_is_neither_restarted_nor_stopped_at_exit()
    {
        Settings(enabled: true);
        var driver = new FakeDriver { State = "on" };
        await using (var hotspot = new HotspotService(_store, driver))
        {
            await hotspot.TickAsync(Ct);
            Settings(enabled: true, password: "another-password");
            await hotspot.TickAsync(Ct);
            Assert.True(hotspot.Status is { Running: true, Owned: false });
        }
        Assert.Empty(driver.Calls);
    }

    [Fact]
    public async Task Its_own_hotspot_is_restarted_for_a_new_name_and_stopped_when_switched_off()
    {
        Settings(enabled: true);
        var driver = new FakeDriver();
        await using var hotspot = new HotspotService(_store, driver);
        await hotspot.TickAsync(Ct);
        Settings(enabled: true, ssid: "Desk2");
        await hotspot.TickAsync(Ct);
        Assert.Equal(["start DeskPanel", "stop restore", "start Desk2"], driver.Calls);

        Settings(enabled: false);
        await hotspot.TickAsync(Ct);
        Assert.False(hotspot.Status.Running);
        Assert.Equal("stop restore", driver.Calls[^1]);
    }

    [Fact]
    public async Task The_buttons_win_over_the_setting()
    {
        Settings(enabled: true);
        var driver = new FakeDriver();
        await using var hotspot = new HotspotService(_store, driver);
        await hotspot.TickAsync(Ct);
        await hotspot.SwitchAsync(false, Ct);
        await hotspot.TickAsync(Ct); // the 30 s check must not start it again
        Assert.Equal(["start DeskPanel", "stop restore"], driver.Calls);
        await hotspot.SwitchAsync(true, Ct);
        Assert.True(hotspot.Status.Running);
    }

    [Fact]
    public async Task What_it_started_stays_its_own_after_the_agent_was_ended_hard()
    {
        Settings(enabled: true);
        var driver = new FakeDriver();
        var first = new HotspotService(_store, driver);
        await first.TickAsync(Ct);
        // no Dispose: killed
        await using (var second = new HotspotService(_store, driver))
            Assert.True(second.Status.Owned);
        Assert.Equal("stop restore", driver.Calls[^1]);
    }

    [Theory]
    [InlineData("no_adapter", "WLAN-Adapter")]
    [InlineData("unsupported", "Treiber")]
    [InlineData("no_internet", "Netzwerkverbindung")]
    public async Task A_system_without_a_hotspot_is_explained_and_nothing_is_started(string code, string expected)
    {
        Settings(enabled: true);
        var driver = new FakeDriver { Problem = code };
        await using var hotspot = new HotspotService(_store, driver);
        await hotspot.TickAsync(Ct);
        await hotspot.TickAsync(Ct);
        Assert.Empty(driver.Calls);
        Assert.Contains(expected, hotspot.Status.Error);
        Assert.Single(LogText().Split('\n'), line => line.Contains("hotspot: " + code)); // once, not every 30 s
    }

    [Fact]
    public async Task A_failed_start_is_reported_without_the_password_and_without_one_nothing_is_started()
    {
        Settings(enabled: true);
        var driver = new FakeDriver { StartProblem = "failed" };
        await using var hotspot = new HotspotService(_store, driver);
        await hotspot.TickAsync(Ct);
        Assert.Contains("***", hotspot.Status.Error);
        Assert.DoesNotContain(Secret, hotspot.Status.Error);
        Assert.DoesNotContain(Secret, LogText());
        Assert.False(hotspot.Status.Owned);

        Settings(enabled: false, password: "");
        driver.Calls.Clear();
        await hotspot.SwitchAsync(true, Ct);
        Assert.Empty(driver.Calls);
        Assert.Contains("8 Zeichen", hotspot.Status.Error);
    }

    [Fact]
    public async Task The_phone_is_told_its_path_and_when_the_hotspot_appears()
    {
        var driver = new FakeDriver();
        // The test phone comes in on 127.0.0.1: once as if that were the hotspot address, once not.
        foreach (var (address, path) in new[] { ("127.0.0.1", "hotspot"), ("192.168.137.1", "wlan") })
        {
            driver.State = "off";
            await using var server = new DeckServer(_store, new ActionExecutor(new FakeSystem()), null, _ => false,
                new ServerOptions { LoopbackOnly = true, Port = 0, HotspotAddress = () => IPAddress.Parse(address) });
            await using var hotspot = new HotspotService(_store, driver);
            server.Hotspot = hotspot;
            await server.StartAsync();
            using var phone = new DeckClient();
            await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), Ct);
            Assert.True(await phone.AuthenticateAsync(_store.Current.Token, Ct)); // the same login on every path
            var first = await phone.WaitForAsync("path", Ct);
            Assert.Equal((path, false), (first.GetProperty("path").GetString(), first.GetProperty("hotspot").GetBoolean()));
            Assert.Equal([path], server.PhonePaths);

            driver.State = "on";
            await hotspot.RefreshAsync(Ct);
            Assert.True((await phone.WaitForAsync("path", Ct)).GetProperty("hotspot").GetBoolean());
        }
    }

    [Fact]
    public async Task The_editor_keeps_the_password_to_itself()
    {
        var executor = new ActionExecutor(new FakeSystem());
        await using var server = new DeckServer(_store, executor, null, _ => false, new ServerOptions { LoopbackOnly = true, Port = 0 });
        await using var hotspot = new HotspotService(_store, new FakeDriver());
        server.Hotspot = hotspot;
        await server.StartAsync();
        await using var editor = new EditorServer(_store, new IconStore(_dir.Path), executor, server.NavigateAsync,
            () => Task.FromResult<string?>(null), server);
        await editor.StartAsync(0);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
        { BaseAddress = new Uri($"http://127.0.0.1:{editor.Port}") };
        await http.GetAsync(editor.CreateLoginUrl(), Ct);
        http.DefaultRequestHeaders.Add("Origin", $"http://127.0.0.1:{editor.Port}");

        async Task<HttpResponseMessage> Put(JsonObject config) =>
            await http.PutAsync("/api/config", new StringContent(config.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
        async Task<JsonObject> Get(string path) => JsonNode.Parse(await http.GetStringAsync(path, Ct))!.AsObject();

        var config = await Get("/api/config");
        config["pin"] = "4711";
        config["hotspot"]!["enabled"] = true;
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(config)).StatusCode); // no password yet
        config["hotspot"]!["password"] = "short";
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(config)).StatusCode);
        config["hotspot"]!["password"] = Secret;
        Assert.Equal(HttpStatusCode.OK, (await Put(config)).StatusCode);

        var saved = await Get("/api/config");
        Assert.DoesNotContain(Secret, saved.ToJsonString());
        Assert.True((bool)saved["hotspot"]!["hasPassword"]!);
        Assert.Equal(HttpStatusCode.OK, (await Put(saved)).StatusCode); // nothing sent: kept
        Assert.Equal(Secret, _store.Current.Hotspot.Password);

        var status = JsonNode.Parse(await (await http.PostAsJsonAsync("/api/hotspot", new { on = true }, Ct)).Content.ReadAsStringAsync(Ct))!;
        Assert.True((bool)status["running"]!);
        Assert.DoesNotContain(Secret, status.ToJsonString() + LogText() + System.Text.Json.JsonSerializer.Serialize(_store.Current.PublicView()));
    }

    /// <summary>The real hotspot.ps1 with the calls to Windows replaced: nothing on this PC is switched.</summary>
    [Fact]
    public async Task The_helper_script_handles_every_case()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "DeskPanel.slnx"))) folder = folder.Parent;
        var helper = Path.Combine(folder.FullName, "agent", "DeckAgent", "hotspot.ps1");
        var test = Path.Combine(_dir.Path, "cases.ps1");
        File.WriteAllText(test, $$"""
            . '{{helper}}'
            $script:adapter = $true; $script:capability = 'Enabled'; $script:state = 'Off'; $script:band = $true; $script:answer = 'Success'
            function Test-WifiAdapter { $script:adapter }
            function Get-SharedProfile { 'ethernet' }
            function Get-Capability($source) { $script:capability }
            function Disable-IdleTimeout { $true }
            function Enable-IdleTimeout { }
            function Wait-Action($action) { }
            function Wait-Result($operation) { @{ Status = $script:answer; AdditionalErrorMessage = '' } }
            function Get-Manager($source) {
                $m = [pscustomobject]@{ TetheringOperationalState = $script:state; ClientCount = 2 }
                $m | Add-Member ScriptMethod GetCurrentAccessPointConfiguration {
                    $c = [pscustomobject]@{ Ssid = ''; Passphrase = ''; Band = 0; AuthenticationKind = 0 }
                    $c | Add-Member ScriptMethod IsBandSupported { param($b) $script:band }
                    $script:config = $c; $c }
                $m | Add-Member ScriptMethod ConfigureAccessPointAsync { param($c) }
                $m | Add-Member ScriptMethod StartTetheringAsync { $script:started++ }
                $m | Add-Member ScriptMethod StopTetheringAsync { $script:stopped++ }
                $m
            }
            function Case($name, $cmd) {
                $script:started = 0; $script:stopped = 0; $script:config = $null
                $r = Invoke-Request ([pscustomobject]@{ cmd = $cmd; ssid = 'DeskPanel'; password = 'password1' })
                "$name|$($r.state)|$($r.error)|$($script:started)|$($script:stopped)|$($script:config.Band)"
            }
            Case 'start' 'start'
            $script:state = 'On';  Case 'running' 'start'; Case 'status' 'status'; Case 'stop' 'stop'
            $script:state = 'Off'; $script:adapter = $false; Case 'noadapter' 'start'
            $script:adapter = $true; $script:capability = 'DisabledByHardwareLimitation'; Case 'driver' 'start'
            $script:capability = 'DisabledByGroupPolicy'; Case 'policy' 'start'
            $script:capability = 'Enabled'; $script:band = $false; Case 'band' 'start'
            $script:band = $true; $script:answer = 'WiFiDeviceOff'; Case 'refused' 'start'
            """, new UTF8Encoding(true));
        var info = new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{test}\"")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync(Ct);
        var output = await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.Contains('|')).ToArray();
        Assert.True(lines.Length == 9, output + await errors);
        Assert.Equal(
            [
                "start|on||1|0|TwoPointFourGigahertz",
                "running|on||0|0|", // left alone, not configured, not restarted
                "status|on||0|0|",
                "stop|off||0|1|",
                "noadapter|off|no_adapter|0|0|",
                "driver|off|unsupported|0|0|",
                "policy|off|policy|0|0|",
                "band|off|band|0|0|0",
                "refused|off|failed|1|0|TwoPointFourGigahertz",
            ], lines);
    }
}
