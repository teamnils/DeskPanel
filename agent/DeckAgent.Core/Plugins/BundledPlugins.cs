using System.Text.Json;

namespace DeckAgent.Core.Plugins;

/// <summary>
/// Puts the plugins that come with the program into the data folder. A folder is only written if the plugin is
/// missing or the bundled one has a higher version; nothing is ever deleted, and other folders are not looked at.
/// The Windows install scripts follow the same rule.
/// </summary>
public static class BundledPlugins
{
    public static void Install(string bundled, string target)
    {
        if (!Directory.Exists(bundled)) return;
        foreach (var source in Directory.GetDirectories(bundled))
        {
            var destination = Path.Combine(target, Path.GetFileName(source));
            if (File.Exists(Path.Combine(destination, "plugin.json")))
            {
                // A version that cannot be read is left alone: it may be newer.
                if (VersionOf(destination) is not { } have || VersionOf(source) is not { } offered || offered <= have) continue;
            }
            Copy(source, destination);
        }
    }

    private static Version? VersionOf(string folder)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "plugin.json")));
            return Version.TryParse(json.RootElement.GetProperty("version").GetString(), out var version) ? version : null;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        foreach (var folder in Directory.GetDirectories(from)) Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
    }
}
