using System.Text.Json;

namespace DeckAgent.Core.Plugins;

/// <summary>
/// Puts the plugins that come with the program into the data folder. A folder is only written if the plugin is
/// missing or the bundled one has a higher version; nothing is ever deleted, and other folders are not looked at.
/// The Windows install scripts call this through the agent.
/// Before an update, a value the user had only as the old version's default (and the new one leaves empty) is
/// stored in the settings, so that it is not lost.
/// </summary>
public static class BundledPlugins
{
    public static void Install(string bundled, string target, Func<ConfigStore>? settings = null)
    {
        if (!Directory.Exists(bundled)) return;
        foreach (var source in Directory.GetDirectories(bundled))
        {
            var destination = Path.Combine(target, Path.GetFileName(source));
            if (File.Exists(Path.Combine(destination, "plugin.json")))
            {
                // A version that cannot be read is left alone: it may be newer.
                if (VersionOf(destination) is not { } have || VersionOf(source) is not { } offered || offered <= have) continue;
                // Without a safe place for the old values the old version stays.
                if (settings is not null && !Carry(Path.GetFileName(source), destination, source, settings)) continue;
            }
            Copy(source, destination);
        }
    }

    private static bool Carry(string plugin, string installed, string bundled, Func<ConfigStore> load)
    {
        try
        {
            var offered = Defaults(bundled);
            var kept = Defaults(installed).Where(d => d.Value.Length > 0 && offered.GetValueOrDefault(d.Key) == "").ToList();
            // The settings are only read when there is something to keep.
            if (kept.Count == 0) return true;
            var settings = load();
            var next = ConfigStore.Clone(settings.Current);
            if (!next.Plugins.TryGetValue(plugin, out var saved)) next.Plugins[plugin] = saved = new PluginConfig();
            var added = 0;
            foreach (var (key, value) in kept)
                if (string.IsNullOrEmpty(saved.Values.GetValueOrDefault(key))) { saved.Values[key] = value; added++; }
            if (added > 0) settings.Save(next);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write($"plugin {plugin}: not updated, its settings could not be kept: {e.Message}");
            return false;
        }
    }

    private static Dictionary<string, string> Defaults(string folder)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "plugin.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!json.RootElement.TryGetProperty("settings", out var list)) return [];
        return list.EnumerateArray().Where(f => f.TryGetProperty("key", out _))
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.TryGetProperty("default", out var d) ? d.ToString() : "");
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
