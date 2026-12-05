using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeckAgent.Core.Plugins;

/// <summary>What a plugin may do beyond its own buttons, pages and widgets. All off until ticked in the editor.</summary>
public static class Permissions
{
    public const string Pages = "pages", Toast = "toast", Buttons = "buttons", StatusBar = "statusbar",
        Screen = "screen", Brightness = "brightness", Vibrate = "vibrate", Events = "events", Apps = "apps";

    public static readonly string[] All = [Pages, Toast, Buttons, StatusBar, Screen, Brightness, Vibrate, Events, Apps];
}

/// <summary>A button's look as a plugin wants it; null keeps what is configured.</summary>
public sealed record ButtonLook(string? Label, string? Icon, string? Color);

public sealed record StatusSlot(string Text, string? Icon);

/// <summary>
/// Checks one command of a plugin. Nothing here knows about a particular plugin, and nothing a
/// plugin sends is ever run: it is a fixed set of verbs with checked values.
/// </summary>
internal sealed partial class PluginControl
{
    [GeneratedRegex("^#[0-9a-fA-F]{6}$")] private static partial Regex Colour();

    private readonly Dictionary<string, (long Window, int Count)> _used = [];
    private readonly object _sync = new();
    private volatile HashSet<string> _allowed = [];

    public Dictionary<string, ButtonLook> Looks { get; private set; } = [];
    public StatusSlot? Slot { get; private set; }
    public long SlotAt { get; private set; }
    public int? Brightness { get; private set; }
    public long BrightnessAt { get; private set; }

    public IReadOnlyCollection<string> Allowed => _allowed;
    public bool May(string permission) => _allowed.Contains(permission);

    /// <summary>Takes over the ticked permissions and drops what is no longer allowed to be shown.</summary>
    public void Allow(IEnumerable<string>? permissions)
    {
        _allowed = (permissions ?? []).Where(Permissions.All.Contains).ToHashSet();
        lock (_sync)
        {
            if (!May(Permissions.Buttons)) Looks = [];
            if (!May(Permissions.StatusBar)) Slot = null;
            if (!May(Permissions.Brightness)) Brightness = null;
        }
    }

    /// <summary>The plugin stopped: nothing of it stays on the phone.</summary>
    public void Clear()
    {
        lock (_sync) (Looks, Slot, Brightness) = ([], null, null);
    }

    /// <summary>At most "times" per "seconds"; what is over is dropped, never queued.</summary>
    private bool Within(string kind, int times, int seconds)
    {
        var window = Environment.TickCount64 / (1000L * seconds);
        var used = _used.GetValueOrDefault(kind);
        if (used.Window != window) used = (window, 0);
        if (used.Count >= times) return false;
        _used[kind] = (window, used.Count + 1);
        return true;
    }

    private static string? Text(JsonObject m, string key) =>
        m[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Number(JsonObject m, string key) =>
        m[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) && Math.Abs(d) < 1e6 ? (int)d : null;

    private static bool? Bool(JsonObject m, string key) => m[key]?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public static bool IsCommand(string? type) =>
        type is "show" or "back" or "toast" or "vibrate" or "screen" or "keepScreenOn" or "brightness" or "slot" or "look";

    /// <param name="scrub">Removes secrets from text that will be visible.</param>
    /// <param name="ownButton">Whether the button uses an action of this plugin.</param>
    /// <param name="findPage">The page id behind a page id or name, or null.</param>
    /// <returns>what to tell the phones now, whether the shown state changed, or why it was refused.</returns>
    public (object? Command, bool Changed, string? Denied) Handle(JsonObject m, Func<string?, string?> scrub,
        Func<string, bool> ownButton, Func<string, string?> findPage)
    {
        var type = Text(m, "type")!;
        var permission = type switch
        {
            "show" or "back" => Permissions.Pages,
            "toast" => Permissions.Toast,
            "vibrate" => Permissions.Vibrate,
            "screen" or "keepScreenOn" => Permissions.Screen,
            "brightness" => Permissions.Brightness,
            "slot" => Permissions.StatusBar,
            _ => Permissions.Buttons,
        };
        if (!May(permission)) return (null, false, "permission");

        string? Clip(string key, int length) => scrub(Text(m, key)) is { } t ? t[..Math.Min(t.Length, length)] : null;
        (object?, bool, string?) Invalid() => (null, false, "invalid");
        (object?, bool, string?) TooFast() => (null, false, "rate");
        (object?, bool, string?) Send(object command) => (command, false, null);
        (object?, bool, string?) Same() => (null, false, null);
        (object?, bool, string?) Updated() => (null, true, null);

        lock (_sync)
        {
            switch (type)
            {
                case "show":
                    if (Text(m, "page") is not { } wanted || findPage(wanted) is not { } page) return Invalid();
                    return Within("page", 2, 2) ? Send(new { type = "command", cmd = "show", page }) : TooFast();
                case "back":
                    return Within("page", 2, 2) ? Send(new { type = "command", cmd = "back" }) : TooFast();
                case "toast":
                    if (Clip("text", 120) is not { Length: > 0 } text) return Invalid();
                    return Within("toast", 1, 3) ? Send(new { type = "command", cmd = "toast", text }) : TooFast();
                case "vibrate":
                    var ms = Math.Clamp(Number(m, "ms") ?? 40, 10, 500);
                    return Within("vibrate", 1, 2) ? Send(new { type = "command", cmd = "vibrate", ms }) : TooFast();
                case "screen":
                    if (Bool(m, "on") is not { } on) return Invalid();
                    // Waking and sleeping share one budget, so a plugin cannot make the display flicker.
                    return Within("screen", 1, 10) ? Send(new { type = "command", cmd = "screen", on }) : TooFast();
                case "keepScreenOn":
                    if (Bool(m, "on") is not { } keep) return Invalid();
                    return Within("keep", 1, 5) ? Send(new { type = "command", cmd = "keepScreenOn", on = keep }) : TooFast();
                case "brightness":
                    var level = Number(m, "level");
                    if (level is null && m["level"] is not null) return Invalid();
                    if (level is not null) level = Math.Clamp(level.Value, 1, 100);
                    if (level == Brightness) return Same();
                    if (!Within("brightness", 2, 1)) return TooFast();
                    (Brightness, BrightnessAt) = (level, Environment.TickCount64);
                    return Updated();
                case "slot":
                    var icon = Text(m, "icon");
                    if (icon is not null && !IconStore.IsBundled(icon)) return Invalid();
                    var shown = Clip("text", 24) ?? "";
                    var slot = shown.Length == 0 && icon is null ? null : new StatusSlot(shown, icon);
                    if (slot == Slot) return Same();
                    if (!Within("slot", 2, 1)) return TooFast();
                    (Slot, SlotAt) = (slot, Environment.TickCount64);
                    return Updated();
                default: // look
                    if (Text(m, "button") is not { } button || !ownButton(button)) return Invalid();
                    var picture = Text(m, "icon");
                    var colour = Text(m, "color");
                    if (picture is not null && !IconStore.IsBundled(picture)) return Invalid();
                    if (colour is not null && !Colour().IsMatch(colour)) return Invalid();
                    var look = new ButtonLook(Clip("label", 24), picture, colour);
                    var empty = look == new ButtonLook(null, null, null);
                    if (empty ? !Looks.ContainsKey(button) : Looks.GetValueOrDefault(button) == look) return Same();
                    if (!Within("look", 20, 1)) return TooFast();
                    // Replaced as a whole: other threads read it while sending.
                    var next = new Dictionary<string, ButtonLook>(Looks);
                    if (empty) next.Remove(button); else next[button] = look;
                    Looks = next;
                    return Updated();
            }
        }
    }
}
