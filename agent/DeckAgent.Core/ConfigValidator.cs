using System.Text.RegularExpressions;
using DeckAgent.Core.Actions;

namespace DeckAgent.Core;

/// <summary>Checks a config before it is saved. Messages are German: the editor shows them as they are.</summary>
public static partial class ConfigValidator
{
    public const int MaxWidgetsPerPage = 4; // each one is a small browser view on a phone with little memory
    public const int MaxPages = 30, MaxCols = 8, MaxRows = 6, MaxLabel = 40, MaxSteps = 20;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")] private static partial Regex Color();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")] private static partial Regex Id();
    [GeneratedRegex("^[0-9]{4,8}$")] private static partial Regex Pin();

    [GeneratedRegex("^plugin:[a-z0-9-]{1,32}:[A-Za-z0-9_-]{1,40}$")] private static partial Regex PluginPage();

    public static List<string> Validate(DeckConfig c, Func<string, bool> iconExists)
    {
        var errors = new List<string>();
        if (c.Accent is null || !Color().IsMatch(c.Accent)) errors.Add(Lang.T("Akzentfarbe muss die Form #rrggbb haben."));
        // Mandatory: without it five taps would open the phone's menu for anyone.
        if (c.Pin is null || !Pin().IsMatch(c.Pin)) errors.Add(Lang.T("PIN: 4 bis 8 Ziffern (Pflicht)."));
        if (c.ChefUrl is null || c.ChefToken is null || c.ChefUrl.Length > 200 || c.ChefToken.Length > 200 ||
            (c.ChefUrl.Length > 0 && !(Uri.TryCreate(c.ChefUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")))
            errors.Add(Lang.T("Server-URL muss mit http:// oder https:// beginnen (oder leer sein)."));
        if (c.Pages is null || c.Pages.Count == 0 || c.Pages.Count > MaxPages)
        {
            errors.Add(Lang.F($"Es braucht 1 bis {MaxPages} Seiten."));
            return errors;
        }
        if (c.Pages.Any(p => p?.Buttons is null || p.Buttons.Any(b => b?.Action is null)))
        {
            errors.Add(Lang.T("Unvollständige Seite oder unvollständiger Button."));
            return errors;
        }

        if (c.Plugins is null || c.Plugins.Count > 60 || c.Plugins.Any(p => !Plugins.Manifest.IsPluginId(p.Key) || p.Value?.Values is null ||
                p.Value.Values.Count > 30 || p.Value.Values.Any(v => v.Value is null || v.Value.Length > 2000)))
            errors.Add(Lang.T("Plugin-Einstellungen sind ungültig."));
        else if (c.Plugins.Values.Any(p => p.Allow is null || p.Allow.Any(a => !Plugins.Permissions.All.Contains(a))))
            errors.Add(Lang.T("Unbekannte Plugin-Berechtigung."));

        if (c.Hotspot is not { Ssid: not null, Password: not null } hotspot)
            errors.Add(Lang.T("Hotspot-Einstellungen sind ungültig."));
        else
        {
            if (hotspot.Ssid.Trim().Length == 0 || System.Text.Encoding.UTF8.GetByteCount(hotspot.Ssid) > 32 || hotspot.Ssid.Any(char.IsControl))
                errors.Add(Lang.T("Hotspot: der Netzwerkname braucht 1–32 Zeichen."));
            if (hotspot.Password.Length > 0 && (hotspot.Password.Length is < HotspotConfig.MinPassword or > 63 || hotspot.Password.Any(ch => ch is < ' ' or > '~')))
                errors.Add(Lang.T("Hotspot: das Passwort braucht 8–63 Zeichen ohne Umlaute."));
            if (hotspot.Enabled && hotspot.Password.Length == 0)
                errors.Add(Lang.T("Hotspot: erst ein Passwort eintragen."));
        }

        var pageIds = c.Pages.Select(p => p.Id).ToHashSet();
        if (pageIds.Count != c.Pages.Count) errors.Add(Lang.T("Seiten-IDs müssen eindeutig sein."));
        if (!c.Pages.Any(p => p.Id == c.StartPage && !p.Folder)) errors.Add(Lang.T("Die Startseite fehlt oder ist ein Ordner."));

        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var swipe = c.SwipePages ?? [];
        if (swipe.Any(s => s?.Page is null || !PluginPage().IsMatch(s.Page) || s.Position is < 1 or > 100)
            || swipe.Select(s => s?.Page).Distinct().Count() != swipe.Count)
        {
            errors.Add(Lang.T("Plugin-Seiten: ungültige Anzeige oder Position (1–100)."));
            swipe = [];
        }
        var owners = c.Pages.Select(p => (p.Name, p.Apps)).Concat(swipe.Select(s => (Name: s.Page, s.Apps)));
        foreach (var page in owners)
            foreach (var app in page.Apps ?? [])
            {
                if (app is null || app.Length > 100 || !app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || app.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    errors.Add(Lang.F($"Seite „{page.Name}“: „{app}“ ist kein Programmname (name.exe)."));
                else if (!apps.TryAdd(app, page.Name))
                    errors.Add(Lang.F($"„{app}“ ist schon mit Seite „{apps[app]}“ verknüpft."));
            }

        var buttonIds = new HashSet<string>();
        foreach (var page in c.Pages)
        {
            var where = Lang.F($"Seite „{page.Name}“");
            if (page.Id is null || !Id().IsMatch(page.Id)) errors.Add(Lang.F($"{where}: ungültige ID."));
            if (string.IsNullOrWhiteSpace(page.Name) || page.Name.Length > MaxLabel) errors.Add(Lang.F($"{where}: Name fehlt oder ist zu lang."));
            if (page.Cols is < 1 or > MaxCols || page.Rows is < 1 or > MaxRows)
            {
                errors.Add(Lang.F($"{where}: Raster höchstens {MaxCols}×{MaxRows}."));
                continue;
            }

            var used = new HashSet<int>();
            if (page.Buttons.Count(b => b.Widget is not null) > MaxWidgetsPerPage)
                errors.Add(Lang.F($"{where}: höchstens {MaxWidgetsPerPage} Widgets pro Seite."));
            foreach (var b in page.Buttons)
            {
                var name = Lang.F($"{where}, Button „{b.Label}“");
                if (b.Id is null || !Id().IsMatch(b.Id) || !buttonIds.Add(b.Id)) errors.Add(Lang.F($"{name}: ID ungültig oder doppelt."));
                var (w, h) = b.Widget is null ? (1, 1) : (b.W ?? 1, b.H ?? 1);
                var (col, row) = (b.Pos % page.Cols, b.Pos / page.Cols);
                var fits = b.Pos >= 0 && w >= 1 && h >= 1 && col + w <= page.Cols && row + h <= page.Rows;
                // Every covered cell must be free.
                for (var y = 0; fits && y < h; y++)
                    for (var x = 0; fits && x < w; x++)
                        fits = used.Add(b.Pos + y * page.Cols + x);
                if (!fits) errors.Add(Lang.F($"{name}: liegt außerhalb des Rasters oder überlappt."));
                if (b.Widget is not null)
                {
                    if (b.Id is null || !PluginPage().IsMatch(b.Widget)) errors.Add(Lang.F($"{where}: ungültiges Widget."));
                    continue; // a widget has no label, icon or action of its own
                }
                if (b.Label is null || b.Label.Length > MaxLabel) errors.Add(Lang.F($"{name}: Beschriftung zu lang."));
                if (!string.IsNullOrEmpty(b.Color) && !Color().IsMatch(b.Color)) errors.Add(Lang.F($"{name}: Farbe muss #rrggbb sein."));
                if (!string.IsNullOrEmpty(b.Icon) && !iconExists(b.Icon)) errors.Add(Lang.F($"{name}: unbekanntes Icon."));
                if (ValidateAction(b.Action, pageIds, 0) is { } problem) errors.Add(Lang.F($"{name}: {problem}"));
            }
        }
        return errors;
    }

    /// <returns>null if the action is complete.</returns>
    public static string? ValidateAction(ActionDef a, ISet<string> pageIds, int depth)
    {
        if (a.DelayMs is < 0 or > 30_000) return Lang.T("Pause muss zwischen 0 und 30000 ms liegen.");
        switch (a.Type)
        {
            case ActionTypes.Hotkey:
                try { HotkeyParser.Parse(a.Keys); return null; }
                catch (FormatException e) { return Lang.F($"Tastenkombination ungültig ({e.Message})."); }
            case ActionTypes.Launch: return string.IsNullOrWhiteSpace(a.Path) ? Lang.T("Programmpfad fehlt.") : null;
            case ActionTypes.Url:
                return Uri.TryCreate(a.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
                    ? null : "Nur http(s)-Adressen sind erlaubt.";
            case ActionTypes.Media: return a.Op is "playpause" or "next" or "prev" ? null : Lang.T("Medienbefehl wählen.");
            case ActionTypes.Volume:
                if (a.Op == "set") return a.Level is >= 0 and <= 100 ? null : Lang.T("Lautstärke 0 bis 100 angeben.");
                return a.Op is "up" or "down" or "mute" ? null : Lang.T("Lautstärkebefehl wählen.");
            case ActionTypes.Mic: return a.Device is { Length: > 300 } ? Lang.T("Mikrofon ungültig.") : null;
            case ActionTypes.Lock: return null;
            case ActionTypes.Text:
                return string.IsNullOrEmpty(a.Text) ? Lang.T("Text fehlt.") : a.Text.Length > 2000 ? Lang.T("Text ist zu lang.") : null;
            case ActionTypes.Command:
                return string.IsNullOrWhiteSpace(a.Command) ? Lang.T("Befehl fehlt.") : a.Command.Length > 4000 ? Lang.T("Befehl ist zu lang.") : null;
            // A plugin page stays valid while its plugin is not installed.
            case ActionTypes.Page: return a.Page is not null && (pageIds.Contains(a.Page) || PluginPage().IsMatch(a.Page)) ? null : Lang.T("Zielseite fehlt.");
            case ActionTypes.Plugin:
                if (!Plugins.Manifest.IsPluginId(a.Plugin) || !Plugins.Manifest.IsKey(a.PluginAction)) return Lang.T("Plugin-Aktion wählen.");
                return a.Params is { Count: > 20 } || a.Params?.Any(p => !Plugins.Manifest.IsKey(p.Key) || p.Value is null || p.Value.Length > 2000) == true
                    ? Lang.T("Werte der Plugin-Aktion sind ungültig.") : null;
            case ActionTypes.Multi:
                if (depth > 0) return Lang.T("Mehrfachaktionen können nicht verschachtelt werden.");
                if (a.Steps is not { Count: > 0 and <= MaxSteps }) return $"Mehrfachaktion braucht 1 bis {MaxSteps} Schritte.";
                for (var i = 0; i < a.Steps.Count; i++)
                    if (a.Steps[i] is null || ValidateAction(a.Steps[i], pageIds, depth + 1) is not null)
                        return $"Schritt {i + 1}: {(a.Steps[i] is null ? "leer." : ValidateAction(a.Steps[i], pageIds, depth + 1))}";
                return null;
            default: return Lang.T("Aktion wählen.");
        }
    }
}
