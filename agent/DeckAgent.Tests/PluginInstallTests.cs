using System.Diagnostics;
using System.Text;
using DeckAgent.Core;
using DeckAgent.Core.Plugins;

namespace DeckAgent.Tests;

internal static class PowerShellScript
{
    public static async Task<string> RunAsync(string script)
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "script.ps1");
        File.WriteAllText(file, "[Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + script, new UTF8Encoding(true));
        using var process = Process.Start(new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{file}\"")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True((await errors).Length == 0, await errors);
        return output;
    }
}

/// <summary>Installing and updating must never downgrade a plugin or remove anything of the user's.</summary>
public sealed class PluginInstallTests : IDisposable
{
    private readonly TempDir _dir = new();
    private string Bundled => Path.Combine(_dir.Path, "program", "plugins");
    private string Data => Path.Combine(_dir.Path, "data", "plugins");

    public void Dispose() => _dir.Dispose();

    private static void Plugin(string root, string name, string? version, string content)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        if (version is not null) File.WriteAllText(Path.Combine(folder, "plugin.json"), $"{{\"id\":\"{name}\",\"version\":\"{version}\"}}");
        File.WriteAllText(Path.Combine(folder, "plugin.ps1"), content);
    }

    private void Arrange()
    {
        foreach (var name in new[] { "newer", "same", "older", "missing", "broken" }) Plugin(Bundled, name, "2.0.0", "bundled");
        Plugin(Data, "newer", "2.1.0", "mine");
        Plugin(Data, "same", "2.0.0", "mine");
        Plugin(Data, "older", "1.9", "mine");
        Plugin(Data, "broken", "not a version", "mine");
        Plugin(Data, "own", "0.1.0", "mine");
        File.WriteAllText(Path.Combine(Data, "older", "plugin.ps1.bak"), "backup");
    }

    private void Check()
    {
        string Read(string name, string file = "plugin.ps1") => File.ReadAllText(Path.Combine(Data, name, file));
        Assert.Equal("mine", Read("newer"));
        Assert.Equal("mine", Read("same"));
        Assert.Equal("bundled", Read("older"));
        Assert.Equal("backup", Read("older", "plugin.ps1.bak"));
        Assert.Equal("bundled", Read("missing"));
        Assert.Equal("mine", Read("broken"));
        Assert.Equal("mine", Read("own"));
    }

    [Fact]
    public void The_linux_agent_keeps_newer_plugins_and_own_files()
    {
        Arrange();
        BundledPlugins.Install(Bundled, Data);
        Check();
    }

    private static void Manifest(string root, string version, string clientDefault)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "discord")).FullName;
        File.WriteAllText(Path.Combine(folder, "plugin.json"),
            $"{{\"id\":\"discord\",\"version\":\"{version}\",\"settings\":[{{\"key\":\"clientid\",\"default\":\"{clientDefault}\"}},{{\"key\":\"other\",\"default\":\"old\"}}]}}");
    }

    private ConfigStore Settings()
    {
        var store = new ConfigStore(Path.Combine(_dir.Path, "data"));
        store.LoadOrCreate();
        return store;
    }

    [Theory]
    [InlineData(null, "111111111111111111")]                 // only in the old plugin.json: kept in the settings
    [InlineData("222222222222222222", "222222222222222222")] // the user's saved value stays
    public void An_id_that_only_the_old_version_carried_survives_the_update(string? saved, string expected)
    {
        Manifest(Bundled, "2.1.0", "");
        Manifest(Data, "2.0.0", "111111111111111111");
        var store = Settings();
        if (saved is not null)
        {
            var next = ConfigStore.Clone(store.Current);
            next.Plugins["discord"] = new PluginConfig { Values = { ["clientid"] = saved } };
            store.Save(next);
        }
        BundledPlugins.Install(Bundled, Data, () => store);

        var after = Settings().Current;
        Assert.Equal(expected, after.Plugins["discord"].Values["clientid"]);
        Assert.False(after.Plugins["discord"].Enabled);
        Assert.False(after.Plugins["discord"].Values.ContainsKey("other"));
        Assert.Contains("2.1.0", File.ReadAllText(Path.Combine(Data, "discord", "plugin.json")));
    }

    [Fact]
    public void A_broken_config_holds_back_only_the_update_that_needs_it()
    {
        Manifest(Bundled, "2.1.0", "");
        Manifest(Data, "2.0.0", "111111111111111111");
        Directory.CreateDirectory(Path.Combine(Bundled, "new"));
        File.WriteAllText(Path.Combine(Bundled, "new", "plugin.json"), "{\"version\":\"1.0.0\"}");
        var broken = Path.Combine(_dir.Path, "data");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "config.json"), "not json");

        BundledPlugins.Install(Bundled, Data, Settings);

        Assert.Equal("not json", File.ReadAllText(Path.Combine(broken, "config.json")));
        Assert.Contains("2.0.0", File.ReadAllText(Path.Combine(Data, "discord", "plugin.json")));
        Assert.True(File.Exists(Path.Combine(Data, "new", "plugin.json")));
    }

    [Fact]
    public void If_the_old_values_cannot_be_read_the_old_version_stays()
    {
        Manifest(Bundled, "2.1.0", "");
        Manifest(Data, "2.0.0", "111111111111111111");
        File.WriteAllText(Path.Combine(Data, "discord", "plugin.json"),
            "{\"version\":\"2.0.0\",\"settings\":\"broken\"}");
        BundledPlugins.Install(Bundled, Data, Settings);
        Assert.Contains("2.0.0", File.ReadAllText(Path.Combine(Data, "discord", "plugin.json")));
    }
}
