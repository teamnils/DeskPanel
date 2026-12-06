using System.Runtime.InteropServices;

namespace DeckAgent.Core.Actions;

/// <summary>Everything that touches the desktop, so tests can replace it.</summary>
public interface ISystemActions
{
    void Chord(IReadOnlyList<Key> keys);
    void TypeText(string text);
    void ShellOpen(string file, string? args);
    /// <summary>Start, bring to front or minimize a program.</summary>
    void ToggleProgram(string file, string? args);
    void RunPowerShell(string command);
    void SetVolume(int percent);
    void ToggleMicMute(string? device);
    void Lock();
}

#if WINDOWS
public sealed class WindowsActions : ISystemActions
{
    public void Chord(IReadOnlyList<Key> keys) => InputSender.Chord(keys);
    public void TypeText(string text) => InputSender.Type(text);
    public void ShellOpen(string file, string? args) => UserLauncher.ShellOpen(file, args);
    public void ToggleProgram(string file, string? args) => ProgramToggle.Run(file, args);
    public void RunPowerShell(string command) => UserLauncher.RunPowerShell(command);
    public void SetVolume(int percent) => Audio.SetVolume(percent);
    public void ToggleMicMute(string? device) => Audio.ToggleMicMute(device);

    public void Lock()
    {
        if (!LockWorkStation()) throw new InvalidOperationException("LockWorkStation failed");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();
}
#endif

public sealed class ActionExecutor(ISystemActions system)
{
    private const int MaxSteps = 50, MaxDelayMs = 30_000, MaxDepth = 3;

    /// <summary>Set once plugins exist.</summary>
    public Func<ActionDef, CancellationToken, Task>? RunPlugin { get; set; }

    /// <param name="navigate">Called for "switch page" actions.</param>
    public Task ExecuteAsync(ActionDef action, Func<string, Task> navigate, CancellationToken ct = default) =>
        ExecuteAsync(action, navigate, 0, ct);

    private async Task ExecuteAsync(ActionDef a, Func<string, Task> navigate, int depth, CancellationToken ct)
    {
        switch (a.Type)
        {
            case ActionTypes.Hotkey: system.Chord(HotkeyParser.Parse(a.Keys)); break;
            case ActionTypes.Text: system.TypeText(Required(a.Text, "text")); break;
            case ActionTypes.Launch: system.ToggleProgram(Required(a.Path, "path"), a.Args); break;
            case ActionTypes.Url:
                var url = Required(a.Url, "url");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    throw new InvalidOperationException("only http(s) URLs can be opened");
                system.ShellOpen(uri.AbsoluteUri, null);
                break;
            case ActionTypes.Media:
                system.Chord([a.Op switch
                {
                    "playpause" => InputSender.MediaPlayPause,
                    "next" => InputSender.MediaNext,
                    "prev" => InputSender.MediaPrev,
                    _ => throw new InvalidOperationException($"unknown media op '{a.Op}'"),
                }]);
                break;
            case ActionTypes.Volume:
                if (a.Op == "set") system.SetVolume(a.Level ?? throw new InvalidOperationException("level missing"));
                else system.Chord([a.Op switch
                {
                    "up" => InputSender.VolumeUp,
                    "down" => InputSender.VolumeDown,
                    "mute" => InputSender.VolumeMute,
                    _ => throw new InvalidOperationException($"unknown volume op '{a.Op}'"),
                }]);
                break;
            case ActionTypes.Mic: system.ToggleMicMute(a.Device); break;
            case ActionTypes.Command: system.RunPowerShell(Required(a.Command, "command")); break;
            case ActionTypes.Lock: system.Lock(); break;
            case ActionTypes.Plugin: await (RunPlugin ?? throw new InvalidOperationException("plugins are not available"))(a, ct); break;
            case ActionTypes.Page: await navigate(Required(a.Page, "page")); break;
            case ActionTypes.Multi:
                var steps = a.Steps ?? [];
                if (depth >= MaxDepth || steps.Count > MaxSteps) throw new InvalidOperationException("multi action too large");
                foreach (var step in steps)
                {
                    if (step.DelayMs > 0) await Task.Delay(Math.Min(step.DelayMs, MaxDelayMs), ct);
                    await ExecuteAsync(step, navigate, depth + 1, ct);
                }
                break;
            default: throw new InvalidOperationException($"unknown action type '{a.Type}'");
        }
    }

    private static string Required(string? value, string name) =>
        string.IsNullOrEmpty(value) ? throw new InvalidOperationException($"{name} missing") : value;
}
