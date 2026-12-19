using System.Diagnostics;
using System.Text;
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

    /// <summary>The copy step taken from the real scripts, run on a temporary folder.</summary>
    [Theory]
    [InlineData("installer/setup-deskpanel.ps1", "function Get-PluginVersion", "\nif ($Mode -eq 'admin') {\n    # firewall")]
    [InlineData("agent/scripts/install.ps1", "function Get-PluginVersion", "\n    }\n\n    # firewall")]
    public async Task The_windows_install_scripts_keep_newer_plugins_and_own_files(string script, string from, string to)
    {
        if (!OperatingSystem.IsWindows()) return;
        var text = File.ReadAllText(Path.Combine(PluginRig.Repository(), script)).Replace("\r\n", "\n");
        var start = text.IndexOf(from, StringComparison.Ordinal);
        var block = text[start..text.IndexOf(to, start, StringComparison.Ordinal)].TrimEnd();
        if (script.StartsWith("installer")) block = block[..block.LastIndexOf('}')]; // closes "if (Test-Path $bundled)"
        Arrange();
        await PowerShellScript.RunAsync($"$bundled = '{Bundled}'; $plugins = '{Data}'; $Mode = 'user'\n{block}");
        Check();
    }
}
