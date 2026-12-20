using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeckAgent.Core.Plugins;

public sealed record PluginTimeouts(TimeSpan Ready, TimeSpan Request, TimeSpan FirstRestart)
{
    public static readonly PluginTimeouts Default = new(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
}

public sealed record LiveState(bool? Active, string? Text);

/// <summary>
/// Loads the plugin folders, keeps one process per enabled plugin alive and passes messages.
/// A broken plugin only ever affects itself.
/// </summary>
public sealed class PluginManager : IAsyncDisposable
{
    private const int MaxLine = 256 * 1024, MaxData = 64 * 1024;
    private static readonly TimeSpan MaxRestart = TimeSpan.FromSeconds(60);

    private readonly string _root;
    private readonly ConfigStore _store;
    private readonly IPluginLauncher _launcher;
    private readonly PluginTimeouts _timeouts;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Dictionary<string, Instance> _plugins = [];

    /// <summary>The live state of a button changed.</summary>
    public event Action? StatesChanged;
    /// <summary>New data for a page: full page id and the JSON.</summary>
    public event Action<string, JsonNode>? PageData;
    /// <summary>The list of plugins or pages changed.</summary>
    public event Action? Changed;

    /// <summary>A one time command of a plugin for every phone, already checked.</summary>
    public event Action<object>? Command;

    // The newest event of each kind: what a plugin that starts later has to know.
    private readonly ConcurrentDictionary<string, JsonObject> _events = new();

    /// <summary>
    /// Tells the listeners one by one. A listener that throws (a closed connection, a bad value) is logged and
    /// skipped: it must neither stop the others nor end the plugin's loop or the agent.
    /// </summary>
    private static void Raise(Delegate? handlers, string what, params object?[] arguments)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try { handler.DynamicInvoke(arguments); }
            catch (Exception e) { Log.Write($"plugin event {what} failed: {(e as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? e.Message}"); }
        }
    }

    /// <summary>Which permission an event needs; app names are more private than the rest.</summary>
    private static string Needed(string name) => name == "app" ? Permissions.Apps : Permissions.Events;

    /// <summary>Tells every plugin that may know it. Unchanged values are not repeated.</summary>
    public void Publish(string name, JsonObject values)
    {
        var message = new JsonObject { ["type"] = "event", ["event"] = name };
        foreach (var (key, value) in values) message[key] = value?.DeepClone();
        if (_events.TryGetValue(name, out var last) && JsonNode.DeepEquals(last, message)) return;
        _events[name] = message;
        foreach (var plugin in _plugins.Values.Where(p => p.Enabled && p.Control.May(Needed(name))))
            _ = plugin.SendAsync(message.DeepClone().AsObject());
    }

    /// <summary>No phone is connected: what was known about one is not true anymore.</summary>
    public void ForgetPhone()
    {
        foreach (var name in new[] { "page", "screen", "battery" }) _events.TryRemove(name, out _);
    }

    /// <returns>the button looks of all plugins, by button id.</returns>
    public IReadOnlyDictionary<string, ButtonLook> Looks() =>
        _plugins.Values.SelectMany(p => p.Control.Looks).GroupBy(l => l.Key).ToDictionary(g => g.Key, g => g.First().Value);

    /// <returns>the status bar entry set last, or null.</returns>
    public StatusSlot? Slot() => _plugins.Values.Where(p => p.Control.Slot is not null).MaxBy(p => p.Control.SlotAt)?.Control.Slot;

    /// <returns>the brightness set last, or null: the phone's own.</returns>
    public int? Brightness() => _plugins.Values.Where(p => p.Control.Brightness is not null).MaxBy(p => p.Control.BrightnessAt)?.Control.Brightness;

    /// <returns>the full page id for a page id or name of the config or of this plugin.</returns>
    private string? FindShowable(string plugin, string wanted)
    {
        var page = _store.Current.Pages.FirstOrDefault(p => p.Id == wanted)
            ?? _store.Current.Pages.FirstOrDefault(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase));
        if (page is not null) return page.Id;
        return Running(plugin)?.Manifest!.Pages.FirstOrDefault(p => p.Id == wanted || PageId(plugin, p.Id) == wanted) is { } own
            ? PageId(plugin, own.Id) : null;
    }

    public PluginManager(string root, ConfigStore store, IPluginLauncher launcher, PluginTimeouts? timeouts = null)
    {
        (_root, _store, _launcher, _timeouts) = (root, store, launcher, timeouts ?? PluginTimeouts.Default);
        store.Changed += OnConfigChanged;
    }

    public static string PageId(string plugin, string page) => $"plugin:{plugin}:{page}";

    /// <summary>Reads all folders again and restarts the enabled plugins.</summary>
    public async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var old in _plugins.Values) await old.StopAsync();
            var next = new Dictionary<string, Instance>();
            var folders = Directory.Exists(_root) ? Directory.GetDirectories(_root).Order().Take(40) : [];
            foreach (var folder in folders)
            {
                var name = Path.GetFileName(folder);
                var (manifest, errors) = Manifest.Load(folder);
                if (errors.Count > 0) Log.Write($"plugin {name}: invalid manifest: {string.Join(" | ", errors)}");
                next[name] = new Instance(this, name, folder, manifest, errors);
            }
            _plugins = next;
            foreach (var plugin in next.Values) plugin.Apply(_store.Current);
            Log.Write($"plugins loaded: {next.Count}");
        }
        finally { _gate.Release(); }
        Raise(Changed, "changed");
        Raise(StatesChanged, "states");
    }

    private void OnConfigChanged(DeckConfig config)
    {
        foreach (var plugin in _plugins.Values)
        {
            try { plugin.Apply(config); }
            catch (Exception e) { Log.Write($"plugin {plugin.Id}: applying the settings failed: {e.Message}"); }
        }
        Raise(Changed, "changed");
        Raise(StatesChanged, "states");
    }

    private Instance? Running(string id) => _plugins.TryGetValue(id, out var p) && p.Enabled ? p : null;

    /// <returns>the page and its owner, if the plugin is enabled and has it.</returns>
    private (Instance Plugin, PageSpec Page)? FindPage(string fullId)
    {
        var parts = fullId.Split(':');
        if (parts.Length != 3 || parts[0] != "plugin" || Running(parts[1]) is not { } plugin) return null;
        var page = plugin.Manifest!.Pages.FirstOrDefault(p => p.Id == parts[2]);
        return page is null ? null : (plugin, page);
    }

    public ActionSpec? FindAction(string plugin, string action) =>
        _plugins.TryGetValue(plugin, out var p) ? p.Manifest?.Actions.FirstOrDefault(a => a.Id == action) : null;

    public async Task RunActionAsync(string plugin, string action, IReadOnlyDictionary<string, string>? values, CancellationToken ct)
    {
        if (Running(plugin) is not { } instance) throw new InvalidOperationException(Lang.F($"Plugin „{plugin}“ ist nicht aktiv."));
        if (FindAction(plugin, action) is null) throw new InvalidOperationException(Lang.F($"Plugin „{plugin}“ kennt „{action}“ nicht."));
        var reply = await instance.RequestAsync(new JsonObject
        {
            ["type"] = "action", ["action"] = action, ["params"] = ToJson(values),
        }, ct);
        if (reply["ok"]?.GetValueKind() != JsonValueKind.True)
            throw new InvalidOperationException(Clip(reply["error"]?.ToString(), 200) ?? Lang.T("Plugin meldet einen Fehler."));
    }

    /// <summary>Choices for a dynamic select field, e.g. the OBS scenes.</summary>
    /// <summary>"Test connection" of a setup page: waits for the running plugin to say how it is doing.</summary>
    public async Task<(bool Ok, string Message)> TestAsync(string plugin, CancellationToken ct, TimeSpan? patience = null)
    {
        if (Running(plugin) is not { } instance) return (false, Lang.T("Plugin ist nicht aktiv."));
        var limit = DateTime.UtcNow + (patience ?? TimeSpan.FromSeconds(8));
        // Some plugins never say anything when all is well: then "ready" alone has to do.
        while (DateTime.UtcNow < limit && (instance.Restarting || !instance.Reported)) await Task.Delay(200, ct);
        return (!instance.Restarting && instance.Ready && instance.StatusOk, instance.Status);
    }

    public async Task<List<OptionSpec>> OptionsAsync(string plugin, string action, string field, CancellationToken ct)
    {
        if (Running(plugin) is not { } instance) throw new InvalidOperationException(Lang.T("Plugin ist nicht aktiv."));
        var reply = await instance.RequestAsync(new JsonObject { ["type"] = "options", ["action"] = action, ["field"] = field }, ct);
        return (reply["options"] as JsonArray ?? []).Take(500)
            .Select(o => new OptionSpec { Value = o?["value"]?.ToString() ?? "", Label = o?["label"]?.ToString() ?? o?["value"]?.ToString() ?? "" })
            .ToList();
    }

    /* ---------- pages ---------- */

    /// <returns>id, name and allowed actions of every page of an enabled plugin.</returns>
    public IReadOnlyList<(string Id, string Name, string Plugin, IReadOnlyList<string> Actions)> Pages() =>
        _plugins.Values.Where(p => p.Enabled)
            .SelectMany(p => p.Manifest!.Pages.Select(page =>
                (PageId(p.Id, page.Id), page.Name, p.Id, (IReadOnlyList<string>)(page.Actions ?? []))))
            .ToList();

    public bool PageTakesInput(string fullId) =>
        _plugins.Values.Any(p => p.Enabled && p.Manifest!.Pages.Any(page => page.Input && PageId(p.Id, page.Id) == fullId));

    public string? PageHtml(string fullId)
    {
        if (FindView(fullId) is not { } found) return null;
        var file = Manifest.Inside(found.Plugin.Folder, found.File);
        if (file is null || new FileInfo(file).Length > Manifest.MaxPageBytes) return null;
        return File.ReadAllText(file);
    }

    private readonly Dictionary<string, int> _openViews = [];
    private readonly ConcurrentDictionary<string, JsonElement> _lastData = new();

    /// <summary>"plugin:&lt;id&gt;:&lt;page or widget&gt;", nothing else.</summary>
    public static bool IsViewId(string id) =>
        id.Length <= 80 && id.Split(':') is ["plugin", { Length: > 0 }, { Length: > 0 }];

    /// <returns>the data the running plugin sent last for this view (already checked for secrets), or null.</returns>
    public JsonElement? LastData(string fullId) => _lastData.TryGetValue(fullId, out var data) ? data : null;

    private void ForgetData(string plugin)
    {
        foreach (var key in _lastData.Keys.Where(k => k.StartsWith($"plugin:{plugin}:", StringComparison.Ordinal))) _lastData.TryRemove(key, out _);
    }

    /// <summary>
    /// A page or widget became visible or hidden on a phone. The plugin hears it when the first phone
    /// shows it and when the last one stops, and again after a restart.
    /// </summary>
    public void PageOpen(string fullId, bool open)
    {
        bool changed;
        lock (_openViews)
        {
            var count = _openViews.GetValueOrDefault(fullId);
            if (!open && count == 0) return;
            count += open ? 1 : -1;
            changed = open ? count == 1 : count == 0;
            if (count == 0) _openViews.Remove(fullId); else _openViews[fullId] = count;
        }
        // A newly arriving view needs full data even if another phone already shows it.
        if (changed || open) Tell(fullId, open);
    }

    private void Tell(string fullId, bool open)
    {
        if (FindView(fullId) is { } found)
            _ = found.Plugin.SendAsync(new JsonObject { ["type"] = "page", ["page"] = found.Id, ["open"] = open });
    }

    private IEnumerable<string> OpenViews(string plugin)
    {
        lock (_openViews) return _openViews.Keys.Where(k => k.StartsWith($"plugin:{plugin}:", StringComparison.Ordinal)).ToList();
    }

    /// <returns>the page or widget behind a full id, if its plugin is enabled.</returns>
    private (Instance Plugin, string Id, string File, IReadOnlyList<string> Actions)? FindView(string fullId)
    {
        var parts = fullId.Split(':');
        if (parts.Length != 3 || parts[0] != "plugin" || Running(parts[1]) is not { } plugin) return null;
        if (plugin.Manifest!.Pages.FirstOrDefault(p => p.Id == parts[2]) is { } page) return (plugin, page.Id, page.File, page.Actions ?? []);
        if (plugin.Manifest.Widgets.FirstOrDefault(w => w.Id == parts[2]) is { } widget) return (plugin, widget.Id, widget.File, widget.Actions ?? []);
        return null;
    }

    /// <returns>id and allowed actions of every widget of an enabled plugin.</returns>
    public IReadOnlyList<(string Id, IReadOnlyList<string> Actions)> Widgets() =>
        _plugins.Values.Where(p => p.Enabled)
            .SelectMany(p => p.Manifest!.Widgets.Select(w => (PageId(p.Id, w.Id), (IReadOnlyList<string>)(w.Actions ?? []))))
            .ToList();

    /// <summary>A tap on a plugin page. Only actions the manifest lists for this page are run.</summary>
    public Task RunPageActionAsync(string fullId, string action, CancellationToken ct)
    {
        if (FindView(fullId) is not { } found || !found.Actions.Contains(action))
            throw new InvalidOperationException(Lang.T("Diese Seite darf diese Aktion nicht auslösen."));
        return RunActionAsync(found.Plugin.Id, action, null, ct);
    }

    /// <summary>
    /// A touch on a page that declares "input": a kind and positions between 0 and 1, nothing else.
    /// What happens with it is up to the plugin, which runs without admin rights.
    /// </summary>
    public bool RunPageInput(string fullId, string kind, double x, double y, int dy)
    {
        if (FindPage(fullId) is not { } found || !found.Page.Input) return false;
        if (kind is not ("tap" or "right" or "down" or "move" or "up" or "scroll")) return false;
        if (!(x >= 0 && x <= 1 && y >= 0 && y <= 1) || dy is < -10 or > 10) return false;
        _ = found.Plugin.SendAsync(new JsonObject
        {
            ["type"] = "input", ["page"] = found.Page.Id, ["kind"] = kind, ["x"] = x, ["y"] = y, ["dy"] = dy,
        });
        return true;
    }

    /* ---------- editor ---------- */

    public IReadOnlyList<object> Describe(DeckConfig config) => _plugins.Values.Select(p =>
    {
        config.Plugins.TryGetValue(p.Id, out var saved);
        var settings = p.Manifest?.Settings ?? [];
        return (object)new
        {
            id = p.Id,
            name = p.Manifest?.Name ?? p.Id,
            version = p.Manifest?.Version,
            icon = p.Manifest?.Icon,
            errors = p.Errors,
            enabled = saved?.Enabled ?? false,
            status = p.Status,
            statusOk = p.StatusOk,
            settings,
            setup = p.Manifest?.Setup,
            // Secrets are write-only: the editor learns only whether one is stored.
            values = settings.Where(f => f.Type != "secret")
                .ToDictionary(f => f.Key, f => saved?.Values.GetValueOrDefault(f.Key) ?? Default(f)),
            hasSecret = settings.Where(f => f.Type == "secret" && saved?.Values.GetValueOrDefault(f.Key) is { Length: > 0 })
                .Select(f => f.Key).ToArray(),
            allow = saved?.Allow ?? [],
            actions = p.Manifest?.Actions ?? [],
            pages = p.Manifest?.Pages.Select(x => new { id = PageId(p.Id, x.Id), name = x.Name }).ToArray(),
            widgets = p.Manifest?.Widgets.Select(x => new { id = PageId(p.Id, x.Id), name = x.Name, w = x.W, h = x.H }).ToArray(),
        };
    }).ToList();

    /// <summary>The keys of secret settings of a plugin; all keys if the plugin is not installed.</summary>
    public Func<string, bool> IsSecret(string plugin) => key =>
        !_plugins.TryGetValue(plugin, out var p) || p.Manifest is null || p.Manifest.Settings.Any(f => f.Key == key && f.Type == "secret");

    /* ---------- state ---------- */

    /// <summary>Live state for all buttons whose plugin action reports one.</summary>
    public IReadOnlyDictionary<string, LiveState> States()
    {
        var result = new Dictionary<string, LiveState>();
        foreach (var plugin in _plugins.Values)
            foreach (var (button, state) in plugin.States) result[button] = state;
        return result;
    }

    public bool HasState(ActionDef a) =>
        a.Type == ActionTypes.Plugin && a.Plugin is not null && a.PluginAction is not null && FindAction(a.Plugin, a.PluginAction)?.State == true;

    private static string Default(FieldSpec f) => f.Default is not { } d ? ""
        : d.ValueKind == JsonValueKind.String ? d.GetString()! : d.GetRawText();

    private static JsonObject ToJson(IEnumerable<KeyValuePair<string, string>>? values)
    {
        var node = new JsonObject();
        foreach (var (key, value) in values ?? []) node[key] = value;
        return node;
    }

    private static string? Clip(string? text, int length) => text is null || text.Length <= length ? text : text[..length];

    public async ValueTask DisposeAsync()
    {
        _store.Changed -= OnConfigChanged;
        foreach (var plugin in _plugins.Values) await plugin.StopAsync();
    }

    /// <summary>One plugin folder and, while enabled, its process with restarts.</summary>
    private sealed class Instance(PluginManager owner, string id, string folder, Manifest? manifest, List<string> errors)
    {
        private readonly object _sync = new();
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
        private CancellationTokenSource? _stop;
        private Task _loop = Task.CompletedTask;
        private IPluginChannel? _channel;
        private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _settings = "", _buttons = "";
        private string[] _secrets = [];
        private int _nextId;
        private long _dataWindow;
        private int _dataCount;

        public string Id => id;
        public string Folder => folder;
        public Manifest? Manifest => manifest;
        public List<string> Errors => errors;
        public bool Enabled { get; private set; }
        public string Status { get; private set; } = errors.Count > 0 ? Lang.T("Fehler in plugin.json") : Lang.T("Deaktiviert");
        public bool StatusOk { get; private set; }
        /// <summary>The running process has sent a status of its own.</summary>
        public bool Reported { get; private set; }
        public bool Ready => _ready.Task.IsCompletedSuccessfully;
        /// <summary>New settings are on their way to a new process: what is known belongs to the old one.</summary>
        public volatile bool Restarting;
        public ConcurrentDictionary<string, LiveState> States { get; } = new();
        public PluginControl Control { get; } = new();

        /// <summary>Starts, stops or restarts according to the config.</summary>
        public void Apply(DeckConfig config)
        {
            if (manifest is null) return;
            lock (_sync)
            {
                config.Plugins.TryGetValue(id, out var saved);
                var enabled = saved?.Enabled == true;
                var values = new JsonObject();
                var secrets = new List<string>();
                foreach (var f in manifest.Settings)
                {
                    var value = saved?.Values.GetValueOrDefault(f.Key) ?? Default(f);
                    values[f.Key] = f.Type switch
                    {
                        "bool" => value == "true",
                        "number" => double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null,
                        _ => value,
                    };
                    if (f.Type == "secret" && value.Length >= 4) secrets.Add(value);
                }
                var settings = values.ToJsonString();
                var buttons = new JsonArray(config.Pages.SelectMany(p => p.Buttons)
                    .Where(b => b.Action.Type == ActionTypes.Plugin && b.Action.Plugin == id)
                    .Select(b => (JsonNode)new JsonObject
                    {
                        ["button"] = b.Id, ["action"] = b.Action.PluginAction, ["params"] = ToJson(b.Action.Params),
                    }).ToArray()).ToJsonString();

                var restart = enabled && (!Enabled || settings != _settings);
                var buttonsChanged = buttons != _buttons;
                (_settings, _buttons, _secrets, Enabled) = (settings, buttons, secrets.ToArray(), enabled);
                var before = Control.Allowed.Order().ToArray();
                Control.Allow(saved?.Allow);
                var permissionsChanged = !before.SequenceEqual(Control.Allowed.Order());

                if (!enabled)
                {
                    Cancel();
                    Status = Lang.T("Deaktiviert");
                }
                else if (restart)
                {
                    var previous = _loop;
                    Cancel();
                    var stop = _stop = new CancellationTokenSource();
                    Restarting = true;
                    Status = Lang.T("Startet …");
                    _loop = Task.Run(async () =>
                    {
                        // The old loop is over, however it ended; the new one must start anyway.
                        try { await previous; } catch (Exception) { /* logged by the old loop */ }
                        await LoopAsync(stop.Token);
                    });
                }
                else
                {
                    if (buttonsChanged)
                    {
                        foreach (var gone in States.Keys.Where(k => !buttons.Contains($"\"{k}\""))) States.TryRemove(gone, out _);
                        _ = SendAsync(ButtonsMessage());
                    }
                    if (permissionsChanged && _ready.Task.IsCompleted) _ = SendPermissionsAsync();
                }
            }
        }

        private JsonObject ButtonsMessage() => new() { ["type"] = "buttons", ["buttons"] = JsonNode.Parse(_buttons) };

        /// <summary>What the plugin may do, and the current values of the events it may get.</summary>
        private async Task SendPermissionsAsync()
        {
            await SendAsync(new JsonObject
            {
                ["type"] = "permissions",
                ["allow"] = new JsonArray(Control.Allowed.Order().Select(a => (JsonNode)a).ToArray()),
            });
            foreach (var (name, message) in owner._events.ToArray())
                if (Control.May(Needed(name))) await SendAsync(message.DeepClone().AsObject());
        }

        private void Cancel()
        {
            Control.Clear();
            _stop?.Cancel();
            _stop = null;
            States.Clear();
            StatusOk = false;
            owner.ForgetData(id);
        }

        public async Task StopAsync()
        {
            Task loop;
            lock (_sync)
            {
                Cancel();
                Enabled = false;
                loop = _loop;
            }
            try { await loop; }
            catch (Exception e) { Log.Write($"plugin {id}: stopped after an error: {e.Message}"); }
        }

        private async Task LoopAsync(CancellationToken stop)
        {
            var delay = owner._timeouts.FirstRestart;
            while (!stop.IsCancellationRequested)
            {
                var started = DateTime.UtcNow;
                string problem;
                try { problem = await RunOnceAsync(stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception e) { problem = e is OperationCanceledException ? Lang.T("antwortet nicht") : e.Message; }
                if (stop.IsCancellationRequested) break;

                States.Clear();
                Control.Clear();
                StatusOk = false;
                owner.ForgetData(id);
                // A plugin that ran for a while starts again quickly; one that keeps dying waits longer.
                if (DateTime.UtcNow - started > MaxRestart) delay = owner._timeouts.FirstRestart;
                Status = Lang.F($"Fehler: {Clip(Scrub(problem), 200)} (neuer Versuch in {Math.Max(1, (int)delay.TotalSeconds)} s)");
                Log.Write($"plugin {id}: {Scrub(problem)}");
                Raise(owner.StatesChanged, "states");
                try { await Task.Delay(delay, stop); }
                catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRestart.Ticks));
            }
        }

        private async Task<string> RunOnceAsync(CancellationToken stop)
        {
            Reported = false;
            Restarting = false;
            await using var channel = await owner._launcher.StartAsync(Launch(), stop);
            _channel = channel;
            try
            {
                await SendAsync(new JsonObject { ["type"] = "init", ["protocol"] = 1, ["settings"] = JsonNode.Parse(_settings) });
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
                session.CancelAfter(owner._timeouts.Ready);
                while (true)
                {
                    var line = await channel.ReadLineAsync(session.Token);
                    if (line is null) return Lang.T("Plugin wurde beendet");
                    if (line.Length > MaxLine) return Lang.T("Nachricht ist zu groß");
                    if (Receive(line) == "ready")
                    {
                        session.CancelAfter(Timeout.InfiniteTimeSpan);
                        _ready.TrySetResult();
                        (Status, StatusOk) = (Lang.T("Läuft"), true);
                        Log.Write($"plugin {id}: ready");
                        await SendPermissionsAsync();
                        await SendAsync(ButtonsMessage());
                        // What is on a screen right now: the restarted plugin has to send it again.
                        foreach (var view in owner.OpenViews(id)) owner.Tell(view, true);
                    }
                }
            }
            finally
            {
                _channel = null;
                // Requests from now on wait for the next start. Not replaced at start: a request may already wait.
                if (_ready.Task.IsCompleted) _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                foreach (var pending in _pending.Values)
                    pending.TrySetException(new InvalidOperationException(Lang.F($"Plugin „{id}“ wurde beendet.")));
                _pending.Clear();
            }
        }

        private LaunchSpec Launch()
        {
            var run = manifest!.Run;
            var args = new List<string>();
            string file;
            if (run.File is not null)
            {
                file = Plugins.Manifest.Inside(folder, run.File) ?? throw new InvalidOperationException(Lang.F($"{run.File} fehlt"));
                if (file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    if (OperatingSystem.IsWindows())
                    {
                        args.AddRange(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file]);
                        file = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    }
                    else
                    {
                        // Linux: needs PowerShell 7 (pwsh)
                        args.AddRange(["-NoProfile", "-NonInteractive", "-File", file]);
                        file = "pwsh";
                    }
                }
            }
            else file = run.Command!;
            args.AddRange(run.Args ?? []);
            return new LaunchSpec(file, args, folder);
        }

        /// <returns>the message type.</returns>
        private string? Receive(string line)
        {
            JsonObject m;
            try { m = JsonNode.Parse(line)!.AsObject(); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException)
            {
                return null; // stray console output
            }
            var type = Text(m, "type");
            switch (type)
            {
                case "result" or "options" when m["id"] is JsonValue v && v.TryGetValue<int>(out var requestId):
                    if (_pending.TryRemove(requestId, out var waiting)) waiting.TrySetResult(m);
                    break;
                case "state" when Text(m, "button") is { } button && _buttons.Contains($"\"{button}\""):
                    var active = m["active"]?.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => (bool?)false, _ => null };
                    var next = new LiveState(active, Clip(Scrub(Text(m, "text")), 12));
                    if (States.TryGetValue(button, out var old) && old == next) break;
                    States[button] = next;
                    Raise(owner.StatesChanged, "states");
                    break;
                case "data" when m["data"] is { } data && (manifest!.Pages.Any(p => p.Id == Text(m, "page")) || manifest.Widgets.Any(w => w.Id == Text(m, "page"))):
                    var json = data.ToJsonString();
                    // At most 20 updates a second, and never anything containing a secret.
                    var second = Environment.TickCount64 / 1000;
                    if (second != _dataWindow) (_dataWindow, _dataCount) = (second, 0);
                    if (json.Length > MaxData || ++_dataCount > 20 || _secrets.Any(json.Contains)) break;
                    using (var kept = JsonDocument.Parse(json)) owner._lastData[PageId(id, Text(m, "page")!)] = kept.RootElement.Clone();
                    Raise(owner.PageData, "page data", PageId(id, Text(m, "page")!), data.DeepClone());
                    break;
                case "status":
                    Reported = true;
                    StatusOk = m["ok"]?.GetValueKind() != JsonValueKind.False;
                    Status = Clip(Scrub(Text(m, "message")), 200) ?? Lang.T("Läuft");
                    Log.Write($"plugin {id}: status ok={StatusOk} {Status}");
                    break;
                case "log":
                    Log.Write($"plugin {id}: {Clip(Scrub(Text(m, "message")), 300)}");
                    break;
                case { } command when PluginControl.IsCommand(command):
                    var (send, changed, denied) = Control.Handle(m, Scrub,
                        button => _buttons.Contains($"\"{button}\""), wanted => owner.FindShowable(id, wanted));
                    if (denied is not null)
                        _ = SendAsync(new JsonObject { ["type"] = "denied", ["command"] = command, ["reason"] = denied });
                    if (send is not null) Raise(owner.Command, "command", send);
                    if (changed) Raise(owner.StatesChanged, "states");
                    break;
            }
            return type;
        }

        private static string? Text(JsonObject m, string key) =>
            m[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private string? Scrub(string? text)
        {
            foreach (var secret in _secrets)
                text = text?.Replace(secret, "***");
            return text?.ReplaceLineEndings(" ");
        }

        public async Task SendAsync(JsonObject message)
        {
            if (_channel is not { } channel) return;
            try
            {
                await _write.WaitAsync();
                try
                {
                    using var limit = new CancellationTokenSource(owner._timeouts.Request);
                    await channel.WriteLineAsync(message.ToJsonString(), limit.Token);
                }
                finally { _write.Release(); }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                Log.Write($"plugin {id}: sending failed ({e.GetType().Name})");
            }
        }

        public async Task<JsonObject> RequestAsync(JsonObject message, CancellationToken ct)
        {
            try { await _ready.Task.WaitAsync(owner._timeouts.Request, ct); }
            catch (TimeoutException) { throw new InvalidOperationException(Lang.F($"Plugin „{id}“ läuft nicht: {Status}")); }
            var requestId = Interlocked.Increment(ref _nextId);
            var reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[requestId] = reply;
            message["id"] = requestId;
            await SendAsync(message);
            try { return await reply.Task.WaitAsync(owner._timeouts.Request, ct); }
            catch (TimeoutException) { throw new InvalidOperationException(Lang.F($"Plugin „{id}“ antwortet nicht.")); }
            finally { _pending.TryRemove(requestId, out _); }
        }
    }
}
