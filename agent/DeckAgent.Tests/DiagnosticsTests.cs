using System.Net;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;

namespace DeckAgent.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public async Task The_editor_hands_out_the_diagnostics_text()
    {
        using var dir = new TempDir();
        var store = new ConfigStore(dir.Path);
        store.LoadOrCreate();
        var executor = new ActionExecutor(new FakeSystem());
        await using var server = new DeckServer(store, executor, new FakeStats(), _ => false, new ServerOptions { LoopbackOnly = true, Port = 0 });
        await server.StartAsync();
        await using var editor = new EditorServer(store, new IconStore(dir.Path), executor, server.NavigateAsync,
            () => Task.FromResult<string?>(null), server);
        await editor.StartAsync(0);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
        { BaseAddress = new Uri($"http://127.0.0.1:{editor.Port}") };
        await http.GetAsync(editor.CreateLoginUrl());
        var text = JsonNode.Parse(await http.GetStringAsync("/api/diagnostics"))!["text"]!.ToString();
        Assert.Contains("DeskPanel agent: ", text);
        Assert.Contains("Admin: ", text);
        Assert.DoesNotContain(store.Current.Token, text);
    }
}
