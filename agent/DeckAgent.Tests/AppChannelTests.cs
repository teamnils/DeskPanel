using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using DeckAgent.Core;
using DeckAgent.Core.Actions;
using DeckAgent.Core.Editor;

namespace DeckAgent.Tests;

public class AppChannelTests
{
    private static string Instance() => "test-" + Guid.NewGuid().ToString("N")[..12];
    private static readonly string Self = Environment.ProcessPath!;

    private static NamedPipeClientStream Connect(string name)
    {
        var client = new NamedPipeClientStream(".", name, PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions,
            PipeOptions.None, TokenImpersonationLevel.Identification, HandleInheritability.None);
        client.Connect(5000);
        return client;
    }

    /// <summary>One request; null if the agent closed the pipe without answering.</summary>
    private static JsonNode? Ask(string name, string command)
    {
        using var client = Connect(name);
        try
        {
            client.Write(Encoding.UTF8.GetBytes(command + "\n"));
            var line = new StreamReader(client).ReadLine();
            return line is null ? null : JsonNode.Parse(line);
        }
        catch (IOException) { return null; }
    }

    [Fact]
    public async Task Only_the_current_user_may_open_the_pipe_and_never_over_the_network()
    {
        var name = AppChannel.PipeName(Instance());
        await using var channel = new AppChannel(name, Self, _ => new { });
        using var client = Connect(name);
        var security = client.GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>()
            .Select(r => (((SecurityIdentifier)r.IdentityReference).Value, r.AccessControlType)).ToHashSet();
        var me = WindowsIdentity.GetCurrent().User!;
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        Assert.Equal(new HashSet<(string, AccessControlType)> { (network.Value, AccessControlType.Deny), (me.Value, AccessControlType.Allow) }, rules);
        Assert.Equal(me, security.GetOwner(typeof(SecurityIdentifier)));
    }

    [Fact]
    public async Task Another_program_gets_no_answer_and_runs_no_command()
    {
        var name = AppChannel.PipeName(Instance());
        var asked = 0;
        await using var channel = new AppChannel(name, @"C:\Program Files\DeskPanel\DeskPanel.exe", _ => { asked++; return new { }; });
        Assert.Null(Ask(name, "quit"));
        Assert.Null(Ask(name, "link"));
        Assert.Equal(0, asked);
        Assert.False(channel.AppPresent);
    }

    [Fact]
    public async Task The_app_gets_answers_one_after_the_other_and_counts_as_present()
    {
        var name = AppChannel.PipeName(Instance());
        await using var channel = new AppChannel(name, Self, c => c == "status" ? new { version = "x" } : null);
        Assert.False(channel.AppPresent);
        for (var i = 0; i < 3; i++) Assert.Equal("x", (string?)Ask(name, "status")!["version"]);
        Assert.Null(Ask(name, "something else"));
        Assert.True(channel.AppPresent);
        // The name is held: nobody can make a second pipe of it.
        Assert.ThrowsAny<Exception>(() => new AppChannel(name, Self, _ => null));
    }

    [Fact]
    public async Task A_link_from_the_pipe_logs_in_exactly_once()
    {
        var data = Directory.CreateTempSubdirectory("deskpanel-app-").FullName;
        var store = new ConfigStore(data);
        store.LoadOrCreate();
        await using var editor = new EditorServer(store, new IconStore(data), new ActionExecutor(new WindowsActions()),
            _ => Task.CompletedTask, () => Task.FromResult<string?>(null));
        await editor.StartAsync(0);
        var name = AppChannel.PipeName(Instance());
        await using var channel = new AppChannel(name, Self, _ => new { url = editor.CreateLoginUrl() });
        var url = (string)Ask(name, "link")!["url"]!;
        Assert.StartsWith($"http://127.0.0.1:{editor.Port}/login?code=", url);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await http.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Starting_the_app_is_tried_again_while_Explorer_is_not_there()
    {
        var calls = 0;
        Task<bool> Start(int failures, int tries) => AppChannel.StartWhenExplorerIsThereAsync(
            () => { if (++calls <= failures) throw new InvalidOperationException("no explorer"); }, tries, TimeSpan.FromMilliseconds(5));
        Assert.True(await Start(failures: 2, tries: 5));
        Assert.Equal(3, calls);
        calls = 0;
        Assert.False(await Start(failures: 9, tries: 3));
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("test-1", true)]
    [InlineData(@"a\b", false)]
    [InlineData("a b", false)]
    public void Instance_names_are_plain(string name, bool valid) => Assert.Equal(valid, AppChannel.ValidInstance(name));

    /// <summary>A real agent of its own: temp data, own names, no UI, this PC only.</summary>
    [Fact]
    public async Task The_agent_runs_without_the_app_and_refuses_other_programs()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo!.FullName, "DeskPanel.slnx"))) repo = repo.Parent;
        var exe = Path.Combine(repo.FullName, "agent", "DeckAgent", "bin", "Debug", "net10.0-windows", "DeckAgent.exe");
        Assert.True(File.Exists(exe), "build agent/DeckAgent first");
        var data = Directory.CreateTempSubdirectory("deskpanel-agent-").FullName;
        // Free ports: the installed agent may be running on the usual ones.
        File.WriteAllText(Path.Combine(data, "config.json"),
            """{ "port": 0, "discoveryPort": 0, "editorPort": 0, "token": "0123456789012345678901234567890123456789012", "updateCheck": false }""");
        var instance = Instance();
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in new[] { "--data-dir", data, "--instance", instance, "--headless", "--loopback" }) start.ArgumentList.Add(a);
        using var agent = Process.Start(start)!;
        try
        {
            var name = AppChannel.PipeName(instance);
            await PluginRig.Until(() => Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith(name)), "the agent's pipe");
            Assert.False(agent.HasExited);
            // This test is not the app next to the agent, so even "quit" is refused.
            Assert.Null(Ask(name, "quit"));
            await Task.Delay(1000);
            Assert.False(agent.HasExited);
        }
        finally
        {
            agent.Kill();
            agent.WaitForExit(5000);
        }
    }
}
