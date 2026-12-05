using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using DeckAgent.Core;
using DeckAgent.TestClient;

const string Help = """
    DeckAgent test client
      --host <ip>        default 127.0.0.1
      --port <n>         default 8765
      --data-dir <dir>   read the token from <dir>\config.json (default %ProgramData%\DeskPanel)
      --press <id>       press a button (repeat with --count <n>) and measure round trips
      --listen <sec>     report screen=on and print what arrives
      --expect-reject    try without a token and with a wrong one; succeeds only if both are refused
      --discover <ip>    send a UDP discovery request to this (broadcast) address
    """;

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

if (args.Contains("--help")) { Console.WriteLine(Help); return 0; }

if (Option("--discover") is { } target)
{
    var found = await DeckClient.DiscoverAsync(IPAddress.Parse(target), 8766, TimeSpan.FromSeconds(3));
    Console.WriteLine(found is { } f ? $"reply from {f.Address}: {f.Reply}" : "no reply");
    return found is null ? 1 : 0;
}

var url = new Uri($"ws://{Option("--host") ?? "127.0.0.1"}:{Option("--port") ?? "8765"}/ws");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
var ct = timeout.Token;

if (args.Contains("--expect-reject"))
{
    var allRejected = true;

    using (var noAuth = new DeckClient())
    {
        await noAuth.ConnectAsync(url, ct);
        await noAuth.ReceiveAsync(ct); // hello
        await noAuth.SendAsync(new { type = "press", id = "test", seq = 1 }, ct);
        var answer = await noAuth.ReceiveAsync(ct);
        var rejected = answer is null && noAuth.CloseStatus == (WebSocketCloseStatus)4001;
        Console.WriteLine($"press without token: {(rejected ? "REJECTED (4001)" : "NOT rejected: " + answer)}");
        allRejected &= rejected;
    }

    using (var wrong = new DeckClient())
    {
        await wrong.ConnectAsync(url, ct);
        var accepted = await wrong.AuthenticateAsync(DeckConfig.NewToken(), ct);
        Console.WriteLine($"wrong token: {(accepted ? "NOT rejected" : $"REJECTED ({(int?)wrong.CloseStatus})")}");
        allRejected &= !accepted;
    }

    return allRejected ? 0 : 1;
}

var dataDir = Option("--data-dir")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeskPanel");
var token = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "config.json"))).RootElement.GetProperty("token").GetString()!;

using var client = new DeckClient();
await client.ConnectAsync(url, ct);
if (!await client.AuthenticateAsync(token, ct)) { Console.WriteLine("authentication failed"); return 1; }
var config = await client.WaitForAsync("config", ct);
var buttons = config.GetProperty("pages").EnumerateArray().SelectMany(p => p.GetProperty("buttons").EnumerateArray()).ToList();
Console.WriteLine($"authenticated. buttons: {string.Join(", ", buttons.Select(b => b.GetProperty("id").GetString()))}");
Console.WriteLine($"config contains action details: {config.GetRawText().Contains("\"action\"")}");

if (Option("--press") is { } id)
{
    var count = int.Parse(Option("--count") ?? "1");
    var round = new List<double>(count);
    var exec = new List<double>(count);
    var failed = 0;
    for (var seq = 1; seq <= count; seq++)
    {
        var watch = Stopwatch.StartNew();
        await client.SendAsync(new { type = "press", id, seq }, ct);
        var ack = await client.WaitForAsync("ack", ct);
        var ms = watch.Elapsed.TotalMilliseconds;
        await client.SendAsync(new { type = "latency", seq, ms }, ct);
        round.Add(ms);
        exec.Add(ack.GetProperty("execMs").GetDouble());
        if (!ack.GetProperty("ok").GetBoolean())
        {
            failed++;
            Console.WriteLine($"seq {seq} failed: {ack.GetProperty("error").GetString()}");
        }
    }
    round.Sort();
    exec.Sort();
    static string Summary(List<double> v) =>
        $"p50={v[v.Count / 2]:F1} p95={v[(int)Math.Ceiling(v.Count * 0.95) - 1]:F1} max={v[^1]:F1} ms";
    Console.WriteLine($"pressed '{id}' x{count}, failed={failed}");
    Console.WriteLine($"  round trip (send -> action done -> ack): {Summary(round)}");
    Console.WriteLine($"  action execution on the PC:              {Summary(exec)}");
    await client.CloseAsync(ct);
    return failed == 0 ? 0 : 1;
}

if (Option("--watch") is { } watchSeconds)
{
    static Dictionary<string, string> Describe(JsonElement cfg)
    {
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "-";
        var lines = new Dictionary<string, string> { ["settings"] = $"accent={Text(cfg, "accent")} startPage={Text(cfg, "startPage")}" };
        foreach (var page in cfg.GetProperty("pages").EnumerateArray())
        {
            lines["page " + Text(page, "id")] = $"'{Text(page, "name")}' {Text(page, "cols")}x{Text(page, "rows")} folder={Text(page, "folder")}";
            foreach (var b in page.GetProperty("buttons").EnumerateArray())
                lines["button " + Text(b, "id")] =
                    $"page={Text(page, "id")} pos={Text(b, "pos")} label='{Text(b, "label")}' icon={Text(b, "icon")} color={Text(b, "color")} target={Text(b, "target")}";
        }
        return lines;
    }

    var last = Describe(config);
    Console.WriteLine($"watching, revision {config.GetProperty("revision")}, {last.Keys.Count(k => k.StartsWith("button"))} buttons");
    timeout.CancelAfter(Timeout.InfiniteTimeSpan); // the watch window below is the only limit
    using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
    window.CancelAfter(TimeSpan.FromSeconds(int.Parse(watchSeconds)));
    try
    {
        while (await client.ReceiveAsync(window.Token) is { } m)
        {
            var type = m.GetProperty("type").GetString();
            if (type == "navigate") Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} navigate to {m.GetProperty("page")}");
            if (type != "config") continue;
            var next = Describe(m);
            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} config revision {m.GetProperty("revision")} received");
            foreach (var key in last.Keys.Union(next.Keys))
            {
                last.TryGetValue(key, out var before);
                next.TryGetValue(key, out var after);
                if (before != after) Console.WriteLine($"    {key}: {after ?? "removed"}");
            }
            last = next;
        }
        Console.WriteLine($"connection closed by the agent ({(int?)client.CloseStatus})");
    }
    catch (OperationCanceledException) { Console.WriteLine("watch finished"); }
    return 0;
}

if (Option("--listen") is { } seconds)
{
    await client.SendAsync(new { type = "screen", on = true }, ct);
    using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
    window.CancelAfter(TimeSpan.FromSeconds(int.Parse(seconds)));
    try
    {
        while (await client.ReceiveAsync(window.Token) is { } m) Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m.GetRawText()}");
    }
    catch (OperationCanceledException) { }
}

return 0;
