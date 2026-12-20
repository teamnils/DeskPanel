using System.Net;
using System.Net.Http.Json;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;
using DeckAgent.TestClient;

namespace DeckAgent.Tests;

public class SrpTests
{
    private static bool ProbablyPrime(BigInteger n) =>
        new[] { 2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37 }.All(witness =>
        {
            var (d, r) = (n - 1, 0);
            while (d.IsEven) { d /= 2; r++; }
            var x = BigInteger.ModPow(witness, d, n);
            if (x == 1 || x == n - 1) return true;
            for (var i = 1; i < r; i++)
                if ((x = BigInteger.ModPow(x, 2, n)) == n - 1) return true;
            return false;
        });

    [Fact]
    public void The_group_modulus_is_a_2048_bit_safe_prime()
    {
        // Catches any typo in the constant.
        Assert.Equal(2048, (int)Srp.N.GetBitLength());
        Assert.True(ProbablyPrime(Srp.N));
        Assert.True(ProbablyPrime((Srp.N - 1) / 2));
    }

    // The same numbers are asserted by the Android code (android/core), so both sides agree.
    [Fact]
    public void Matches_the_shared_test_vector()
    {
        var salt = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var a = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray();
        var b = Enumerable.Range(0, 32).Select(i => (byte)(200 - i)).ToArray();
        var server = new Srp.Server("123456", salt, b);
        var client = new Srp.Client(a);
        var (m1, key) = client.Prove("123456", salt, server.B);
        var result = server.Verify(client.A, m1);

        Assert.NotNull(result);
        Assert.Equal(key, result.Value.Key);
        Assert.True(client.Confirm(result.Value.M2));
        var vector = string.Join('\n', new[] { Srp.Hash(client.A), Srp.Hash(server.B), m1, result.Value.M2, key }.Select(Convert.ToHexStringLower));
        Assert.Equal(Vector, vector);
    }

    // Lines: SHA256(A), SHA256(B), M1, M2, session key.
    private const string Vector =
        "1deb90a9791476498029d9d5ef6b16021584b8f369c29140f551e502481c236e\n" +
        "b5092c261167f728a8ae94666e304f4cf43cd8268f6f231f0419dbfe3b441303\n" +
        "4e8ee07771b04571ab162946fe24e471982aac473cf1cd1085f9d0bd9a614df8\n" +
        "1a7e0af572a5618eed4c6d9068735210c9a50f70ecb8936b9076d439ecf8921f\n" +
        "9a860aa7c1059eb121079573764c7a5cbdf40eada7debd2dd5c61194e3182e53";

    [Fact]
    public void A_wrong_code_or_a_zero_public_value_gets_nothing()
    {
        var server = new Srp.Server("123456");
        var client = new Srp.Client();
        var (m1, _) = client.Prove("123457", server.Salt, server.B);
        Assert.Null(server.Verify(client.A, m1));
        Assert.Null(server.Verify(new byte[256], m1));
        Assert.Null(server.Verify(Srp.Pad(Srp.N), m1));
    }

    [Fact]
    public void The_window_expires_and_closes_after_three_wrong_proofs()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var window = new PairingWindow(() => now);
        Assert.Null(window.Current);
        var code = window.Open();
        Assert.Matches("^[0-9]{6}$", code);
        now += PairingWindow.Lifetime;
        Assert.Null(window.Current);

        code = window.Open();
        var attempt = new Srp.Server(code);
        var client = new Srp.Client();
        for (var i = 0; i < PairingWindow.MaxFailures; i++)
            Assert.Null(window.Verify(attempt, code, client.A, new byte[32]));
        Assert.Null(window.Current);
        var (m1, _) = client.Prove(code, attempt.Salt, attempt.B);
        Assert.Null(window.Verify(attempt, code, client.A, m1)); // too late, even with the right code
    }
}

public sealed class PairingServerTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private ConfigStore _store = null!;
    private DeckServer _server = null!;
    private EditorServer _editor = null!;
    private HttpClient _http = null!;

    private CancellationToken Ct => _timeout.Token;
    private string ApkPath => Path.Combine(_dir.Path, "DeskPanel.apk");

    public async Task InitializeAsync()
    {
        _store = new ConfigStore(_dir.Path);
        _store.LoadOrCreate();
        var executor = new ActionExecutor(new FakeSystem());
        _server = new DeckServer(_store, executor, null, _ => false,
            new ServerOptions { LoopbackOnly = true, Port = 0, ApkPath = ApkPath });
        await _server.StartAsync();
        _editor = new EditorServer(_store, new IconStore(_dir.Path), executor, _server.NavigateAsync,
            () => Task.FromResult<string?>(null), _server);
        await _editor.StartAsync(0);
        _http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{_editor.Port}"),
        };
        _http.DefaultRequestHeaders.Add("Origin", $"http://127.0.0.1:{_editor.Port}");
        await _http.GetAsync(_editor.CreateLoginUrl(), Ct);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _editor.DisposeAsync();
        await _server.DisposeAsync();
        _dir.Dispose();
    }

    private async Task<(JsonElement? Data, string? Error)> Pair(string code)
    {
        using var phone = new DeckClient();
        await phone.ConnectAsync(new Uri($"ws://127.0.0.1:{_server.Port}/ws"), Ct);
        return await phone.PairAsync(code, Ct);
    }

    private async Task<JsonObject> Json(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();

    private async Task<JsonObject> Config() => await Json(await _http.GetAsync("/api/config", Ct));

    private async Task<HttpResponseMessage> Save(Action<JsonObject> change)
    {
        var config = await Config();
        change(config);
        return await _http.PutAsync("/api/config", new StringContent(config.ToJsonString(), Encoding.UTF8, "application/json"), Ct);
    }

    [Fact]
    public async Task Without_a_pin_nothing_can_be_opened_or_paired()
    {
        var refused = await _http.PostAsJsonAsync("/api/pairing", new { open = true }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Null(_server.Pairing.Current);
        // Even a window opened some other way refuses.
        var code = _server.Pairing.Open();
        Assert.Equal("no_pin", (await Pair(code)).Error);
        // And a config without PIN cannot be saved.
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(_ => { })).StatusCode);
    }

    [Fact]
    public async Task The_right_code_delivers_the_token_once_and_the_server_data()
    {
        Assert.Equal(HttpStatusCode.OK, (await Save(c =>
        {
            c["pin"] = "4711";
            c["chefUrl"] = "http://server.example/panel.json";
            c["chefToken"] = "chef-secret";
        })).StatusCode);
        Assert.Equal("closed", (await Pair("000000")).Error);

        var state = await Json(await _http.PostAsJsonAsync("/api/pairing", new { open = true }, Ct));
        var code = (string)state["code"]!;
        var (data, error) = await Pair(code);
        Assert.Null(error);
        Assert.Equal(_store.Current.Token, data!.Value.GetProperty("token").GetString());
        Assert.Equal("chef-secret", data.Value.GetProperty("chefToken").GetString());
        Assert.Equal("http://server.example/panel.json", data.Value.GetProperty("chefUrl").GetString());
        Assert.Equal("closed", (await Pair(code)).Error);
        Assert.True((bool)(await Json(await _http.GetAsync("/api/pairing", Ct)))["paired"]!);
    }

    [Fact]
    public async Task The_qr_codes_exist_only_while_pairing_is_open()
    {
        // The same text the app's test reads.
        Assert.Equal("deskpanel://pair?h=192.168.1.20,10.0.0.5&p=8765&c=042137",
            QrCodes.PairLink(["192.168.1.20", "10.0.0.5"], 8765, "042137"));
        Assert.StartsWith("data:image/svg+xml;base64,", QrCodes.Image("x"));

        _store.Current.Pin = "4711";
        Assert.Null((await Json(await _http.GetAsync("/api/pairing", Ct)))["qr"]);
        _server.Pairing.Open();
        var open = await Json(await _http.GetAsync("/api/pairing", Ct));
        // A test PC without a network has no address to put into the code.
        if (open["urls"]!.AsArray().Count > 0) Assert.StartsWith("data:image/svg+xml", (string)open["qr"]!);
        _server.Pairing.Close();
        Assert.Null((await Json(await _http.GetAsync("/api/pairing", Ct)))["qr"]);
    }

    [Fact]
    public async Task Three_wrong_codes_end_the_window()
    {
        _store.Current.Pin = "4711";
        var code = _server.Pairing.Open();
        var wrong = code == "000000" ? "000001" : "000000";
        for (var i = 0; i < 3; i++) Assert.Equal("wrong_code", (await Pair(wrong)).Error);
        Assert.Equal("closed", (await Pair(code)).Error);
    }

    [Fact]
    public async Task The_app_is_only_downloadable_while_pairing_is_open()
    {
        File.WriteAllText(ApkPath, "not really an apk");
        using var phone = new HttpClient();
        var url = $"http://127.0.0.1:{_server.Port}/app";
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync(url, Ct)).StatusCode);
        _server.Pairing.Open();
        var response = await phone.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.android.package-archive", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("not really an apk", await response.Content.ReadAsStringAsync(Ct));
        _server.Pairing.Close();
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync(url, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_server_token_stays_on_the_pc_unless_paired()
    {
        await Save(c => { c["pin"] = "4711"; c["chefUrl"] = "http://server.example/p"; c["chefToken"] = "chef-secret"; });
        var shown = await Config();
        Assert.DoesNotContain("chef-secret", shown.ToJsonString());
        Assert.True((bool)shown["hasChefToken"]!);
        var pushed = JsonSerializer.Serialize(_store.Current.PublicView(), ConfigStore.Wire);
        Assert.Contains("\"chefUrl\":\"http://server.example/p\"", pushed);
        Assert.DoesNotContain("chef-secret", pushed);
        Assert.DoesNotContain("chefToken", pushed);

        await Save(c => c["accent"] = "#112233"); // an empty field keeps the token
        Assert.Equal("chef-secret", _store.Current.ChefToken);
        await Save(c => c["chefUrl"] = ""); // removing the URL removes it
        Assert.Equal("", _store.Current.ChefToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(c => c["chefUrl"] = "file:///c:/x")).StatusCode);
    }
}
