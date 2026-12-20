using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeckAgent.Core.Plugins;

public sealed class RunSpec
{
    /// <summary>A script or program inside the plugin folder.</summary>
    public string? File { get; set; }
    /// <summary>Alternatively a program found on PATH, e.g. "node".</summary>
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
}

public sealed class OptionSpec
{
    public string Value { get; set; } = "";
    [JsonConverter(typeof(LocalizedTextConverter))] public string Label { get; set; } = "";
}

public sealed class FieldSpec
{
    public string Key { get; set; } = "";
    public string Type { get; set; } = "";
    [JsonConverter(typeof(LocalizedTextConverter))] public string Label { get; set; } = "";
    public JsonElement? Default { get; set; }
    public List<OptionSpec>? Options { get; set; }
    /// <summary>A select whose choices the running plugin provides.</summary>
    public bool Dynamic { get; set; }
}

public sealed class ActionSpec
{
    public string Id { get; set; } = "";
    [JsonConverter(typeof(LocalizedTextConverter))] public string Name { get; set; } = "";
    public string? Icon { get; set; }
    public List<FieldSpec> Fields { get; set; } = [];
    /// <summary>The plugin reports a live state for buttons with this action.</summary>
    public bool State { get; set; }
}

public sealed class PageSpec
{
    public string Id { get; set; } = "";
    [JsonConverter(typeof(LocalizedTextConverter))] public string Name { get; set; } = "";
    /// <summary>One self-contained HTML file.</summary>
    public string File { get; set; } = "";
    /// <summary>The only actions this page may trigger.</summary>
    public List<string> Actions { get; set; } = [];
    /// <summary>The page may send touch positions to its plugin.</summary>
    public bool Input { get; set; }
}

/// <summary>A small view placed on a macropad page, spanning W x H grid cells.</summary>
public sealed class WidgetSpec
{
    public string Id { get; set; } = "";
    [JsonConverter(typeof(LocalizedTextConverter))] public string Name { get; set; } = "";
    /// <summary>One self-contained HTML file.</summary>
    public string File { get; set; } = "";
    /// <summary>Default size; it can be changed per placement.</summary>
    public int W { get; set; } = 1;
    public int H { get; set; } = 1;
    public List<string> Actions { get; set; } = [];
}

/// <summary>One step of a plugin's guided setup: a text, optionally with a link and a value to copy.</summary>
public sealed class SetupStep
{
    [JsonConverter(typeof(LocalizedTextConverter))] public string Text { get; set; } = "";
    public string? Link { get; set; }
    public string? Copy { get; set; }
}

public sealed class SetupSpec
{
    [JsonConverter(typeof(LocalizedTextConverter))] public string Title { get; set; } = "";
    public List<SetupStep> Steps { get; set; } = [];
    /// <summary>Keys of settings that are entered on the setup page.</summary>
    public List<string> Fields { get; set; } = [];
    /// <summary>The page offers "test connection": the plugin is started and its status is shown.</summary>
    public bool Test { get; set; }
}

public sealed partial class Manifest
{
    public const int CurrentSchema = 1, MaxPageBytes = 256 * 1024;

    public int Schema { get; set; }
    public string Id { get; set; } = "";
    [JsonConverter(typeof(LocalizedTextConverter))] public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Icon { get; set; } = "";
    public RunSpec Run { get; set; } = new();
    public List<FieldSpec> Settings { get; set; } = [];
    public List<ActionSpec> Actions { get; set; } = [];
    public List<PageSpec> Pages { get; set; } = [];
    public List<WidgetSpec> Widgets { get; set; } = [];
    public SetupSpec? Setup { get; set; }

    [GeneratedRegex("^[a-z0-9-]{1,32}$")] private static partial Regex PluginName();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")] private static partial Regex Key();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,60}$")] private static partial Regex Program();

    public static bool IsPluginId(string? id) => id is not null && PluginName().IsMatch(id);
    public static bool IsKey(string? key) => key is not null && Key().IsMatch(key);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // A misspelled name must be reported, not silently ignored.
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    /// <returns>the manifest, or German messages saying what is wrong.</returns>
    public static (Manifest? Manifest, List<string> Errors) Load(string folder)
    {
        var errors = new List<string>();
        var path = Path.Combine(folder, "plugin.json");
        if (!System.IO.File.Exists(path)) return (null, [Lang.T("plugin.json fehlt.")]);
        Manifest? m;
        try
        {
            m = JsonSerializer.Deserialize<Manifest>(System.IO.File.ReadAllText(path), Options);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, [Lang.F($"plugin.json ist nicht lesbar: {e.Message}")]);
        }
        if (m is null) return (null, [Lang.T("plugin.json ist leer.")]);
        m.Check(folder, errors);
        return errors.Count == 0 ? (m, errors) : (null, errors);
    }

    private void Check(string folder, List<string> errors)
    {
        if (Schema != CurrentSchema) errors.Add(Lang.F($"\"schema\" muss {CurrentSchema} sein."));
        if (!IsPluginId(Id)) errors.Add(Lang.T("\"id\": 1–32 Zeichen aus a–z, 0–9 und -."));
        else if (Id != Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar))) errors.Add(Lang.F($"\"id\" ({Id}) muss wie der Ordner heißen."));
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 40) errors.Add(Lang.T("\"name\" fehlt oder ist länger als 40 Zeichen."));
        if (string.IsNullOrWhiteSpace(Version) || Version.Length > 20) errors.Add(Lang.T("\"version\" fehlt."));
        if (!IconStore.IsBundled(Icon)) errors.Add(Lang.F($"\"icon\": „{Icon}“ ist kein Lucide-Name."));

        if (Run is null || (Run.File is null) == (Run.Command is null)) errors.Add(Lang.T("\"run\" braucht genau eines von \"file\" oder \"command\"."));
        else if (Run.File is not null && Inside(folder, Run.File) is null) errors.Add(Lang.F($"\"run.file\": „{Run.File}“ fehlt im Plugin-Ordner."));
        else if (Run.Command is not null && !Program().IsMatch(Run.Command)) errors.Add(Lang.T("\"run.command\" ist nur ein Programmname ohne Pfad."));

        if (Settings is null || Actions is null || Pages is null) { errors.Add(Lang.T("\"settings\", \"actions\" und \"pages\" müssen Listen sein.")); return; }
        Fields(Settings, "Einstellung", true, errors);
        CheckWidgets(folder, errors);
        CheckSetup(errors);
        if (Actions.Count > 50 || Pages.Count > 8) errors.Add(Lang.T("Höchstens 50 Aktionen und 8 Seiten."));
        if (Actions.Any(a => a is null) || Pages.Any(p => p is null)) { errors.Add(Lang.T("Leerer Eintrag in \"actions\" oder \"pages\".")); return; }
        if (Actions.Select(a => a.Id).Distinct().Count() != Actions.Count) errors.Add(Lang.T("Aktions-IDs müssen eindeutig sein."));
        foreach (var a in Actions)
        {
            if (!IsKey(a.Id)) errors.Add(Lang.F($"Aktion „{a.Id}“: ungültige ID."));
            if (string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 60) errors.Add(Lang.F($"Aktion „{a.Id}“: \"name\" fehlt."));
            if (a.Icon is not null && !IconStore.IsBundled(a.Icon)) errors.Add(Lang.F($"Aktion „{a.Id}“: unbekanntes Icon „{a.Icon}“."));
            Fields(a.Fields ?? [], Lang.F($"Aktion „{a.Id}“, Feld"), false, errors);
        }
        if (Pages.Select(p => p.Id).Distinct().Count() != Pages.Count) errors.Add(Lang.T("Seiten-IDs müssen eindeutig sein."));
        foreach (var p in Pages)
        {
            if (!IsKey(p.Id)) errors.Add(Lang.F($"Seite „{p.Id}“: ungültige ID."));
            if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 40) errors.Add(Lang.F($"Seite „{p.Id}“: \"name\" fehlt."));
            if (Inside(folder, p.File) is not { } file) errors.Add(Lang.F($"Seite „{p.Id}“: Datei „{p.File}“ fehlt im Plugin-Ordner."));
            else if (new FileInfo(file).Length > MaxPageBytes) errors.Add(Lang.F($"Seite „{p.Id}“: Datei ist größer als 256 KB."));
            foreach (var id in p.Actions ?? [])
                if (!Actions.Any(a => a.Id == id)) errors.Add(Lang.F($"Seite „{p.Id}“: Aktion „{id}“ gibt es nicht."));
        }
    }

    private void CheckSetup(List<string> errors)
    {
        if (Setup is null) return;
        if (string.IsNullOrWhiteSpace(Setup.Title) || Setup.Title.Length > 60) errors.Add(Lang.T("\"setup.title\" fehlt."));
        if (Setup.Steps is null || Setup.Steps.Count > 12 || Setup.Steps.Any(s => s is null || string.IsNullOrWhiteSpace(s.Text) || s.Text.Length > 400))
        { errors.Add(Lang.T("\"setup.steps\": höchstens 12, jeder mit \"text\" bis 400 Zeichen.")); return; }
        // Only secure web links: the page shows them as something to click.
        if (Setup.Steps.Any(s => s.Link is { } link && !(Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)))
            errors.Add(Lang.T("\"setup.steps.link\" muss mit https:// beginnen."));
        if (Setup.Steps.Any(s => s.Copy?.Length > 200)) errors.Add(Lang.T("\"setup.steps.copy\": höchstens 200 Zeichen."));
        if (Setup.Fields is null || Setup.Fields.Any(key => Settings.All(f => f?.Key != key)))
            errors.Add(Lang.T("\"setup.fields\" nennt nur Schlüssel aus \"settings\"."));
    }

    private void CheckWidgets(string folder, List<string> errors)
    {
        if (Widgets is null || Widgets.Count > 8 || Widgets.Any(w => w is null)) { errors.Add(Lang.T("\"widgets\": höchstens 8, keine leeren Einträge.")); return; }
        // Pages and widgets share the ids: data is addressed by them.
        var ids = Widgets.Select(w => w.Id).Concat((Pages ?? []).Where(p => p is not null).Select(p => p.Id)).ToList();
        if (ids.Distinct().Count() != ids.Count) errors.Add(Lang.T("IDs von Seiten und Widgets müssen zusammen eindeutig sein."));
        foreach (var w in Widgets)
        {
            if (!IsKey(w.Id)) errors.Add(Lang.F($"Widget „{w.Id}“: ungültige ID."));
            if (string.IsNullOrWhiteSpace(w.Name) || w.Name.Length > 40) errors.Add(Lang.F($"Widget „{w.Id}“: \"name\" fehlt."));
            if (w.W is < 1 or > ConfigValidator.MaxCols || w.H is < 1 or > ConfigValidator.MaxRows)
                errors.Add(Lang.F($"Widget „{w.Id}“: \"w\" 1–{ConfigValidator.MaxCols}, \"h\" 1–{ConfigValidator.MaxRows}."));
            if (Inside(folder, w.File) is not { } file) errors.Add(Lang.F($"Widget „{w.Id}“: Datei „{w.File}“ fehlt im Plugin-Ordner."));
            else if (new FileInfo(file).Length > MaxPageBytes) errors.Add(Lang.F($"Widget „{w.Id}“: Datei ist größer als 256 KB."));
            foreach (var id in w.Actions ?? [])
                if (Actions?.Any(a => a?.Id == id) != true) errors.Add(Lang.F($"Widget „{w.Id}“: Aktion „{id}“ gibt es nicht."));
        }
    }

    private static void Fields(List<FieldSpec> fields, string where, bool secretsAllowed, List<string> errors)
    {
        if (fields.Count > 20 || fields.Any(f => f is null)) { errors.Add(Lang.F($"{where}: höchstens 20 Einträge, keine leeren.")); return; }
        if (fields.Select(f => f.Key).Distinct().Count() != fields.Count) errors.Add(Lang.F($"{where}: \"key\" muss eindeutig sein."));
        string[] types = secretsAllowed ? ["text", "number", "bool", "select", "secret"] : ["text", "number", "bool", "select"];
        foreach (var f in fields)
        {
            var name = Lang.F($"{where} „{f.Key}“");
            if (!IsKey(f.Key)) errors.Add(Lang.F($"{name}: ungültiger \"key\"."));
            if (!types.Contains(f.Type)) errors.Add(Lang.F($"{name}: \"type\" muss eines von {string.Join(", ", types)} sein."));
            if (string.IsNullOrWhiteSpace(f.Label)) errors.Add(Lang.F($"{name}: \"label\" fehlt."));
            if (f.Type == "select" && !f.Dynamic && f.Options is not { Count: > 0 }) errors.Add(Lang.F($"{name}: \"options\" fehlt."));
        }
    }

    /// <returns>the full path if it is an existing file below the folder.</returns>
    public static string? Inside(string folder, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':')) return null;
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(full) ? full : null;
    }
}
