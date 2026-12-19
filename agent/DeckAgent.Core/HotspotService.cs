using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DeckAgent.Core;

/// <summary>One answer of the system about its hotspot.</summary>
/// <param name="State">"on", "off" or "transition".</param>
/// <param name="Error">A short code, see <see cref="HotspotService.Explain"/>; null when all is well.</param>
/// <param name="Detail">What the system said, for the log and the editor.</param>
/// <param name="TimeoutDisabled">The start switched Windows' "turn off without devices" off.</param>
public sealed record HotspotReply(string State, int Clients = 0, string? Error = null, string? Detail = null, bool TimeoutDisabled = false);

/// <summary>The system side of the hotspot; a fake one stands in for it in the tests.</summary>
public interface IHotspotDriver : IAsyncDisposable
{
    Task<HotspotReply> StatusAsync(CancellationToken ct);
    Task<HotspotReply> StartAsync(string ssid, string password, CancellationToken ct);
    Task<HotspotReply> StopAsync(bool restoreTimeout, CancellationToken ct);
}

/// <param name="Supported">This system has a hotspot the agent can drive.</param>
/// <param name="Owned">DeskPanel started it, so DeskPanel will stop it.</param>
public sealed record HotspotStatus(bool Supported, bool Running, int Clients, bool Owned, bool Wanted, string? Error);

/// <summary>
/// Keeps the PC's hotspot on while wanted: looks every 30 s, starts it when it is off, leaves a running one
/// alone and stops only what it started itself.
/// </summary>
public sealed class HotspotService : IAsyncDisposable
{
    public const string FixedAddress = "192.168.137.1";

    private readonly ConfigStore _store;
    private readonly IHotspotDriver? _driver;
    private readonly TimeSpan _interval;
    private readonly string _marker;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _kick = new(0);
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private HotspotReply _last = new("off");
    private bool? _manual; // the editor's button wins over the setting until the setting changes
    private bool _enabled;
    private bool _owned;
    private bool _restoreTimeout;
    private string? _applied;
    private string _logged = "";

    public event Action? Changed;

    public HotspotService(ConfigStore store, IHotspotDriver? driver, TimeSpan? interval = null)
    {
        (_store, _driver) = (store, driver);
        _interval = interval ?? TimeSpan.FromSeconds(30);
        // Survives an agent that was ended hard: what it started stays its own.
        _marker = Path.Combine(store.DataDir, "hotspot.started");
        if (File.Exists(_marker))
        {
            _owned = true;
            _restoreTimeout = File.ReadAllText(_marker) == "timeout";
        }
        _enabled = store.Current.Hotspot.Enabled;
        store.Changed += OnConfigChanged;
    }

    public HotspotStatus Status => new(_driver is not null, _last.State == "on", _last.Clients, _owned, Wanted,
        _last.Error is { } code ? Explain(code, _last.Detail) : null);

    private bool Wanted => _manual ?? _store.Current.Hotspot.Enabled;

    public void Start()
    {
        if (_driver is null) return;
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    // Nothing to do, nothing to start: the helper does not even run while the feature is off.
                    if (Wanted || _owned) await TickAsync(_stop.Token);
                    await _kick.WaitAsync(_interval, _stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception e)
                {
                    Log.Write($"hotspot: {e.Message}");
                    try { await Task.Delay(_interval, _stop.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        });
    }

    private void OnConfigChanged(DeckConfig config)
    {
        if (config.Hotspot.Enabled != _enabled)
        {
            _enabled = config.Hotspot.Enabled;
            _manual = null;
        }
        _kick.Release();
    }

    /// <summary>The button in the editor.</summary>
    public async Task SwitchAsync(bool on, CancellationToken ct)
    {
        _manual = on;
        // Stopping by hand also stops one that was started elsewhere.
        await TickAsync(ct, stopForeign: !on);
    }

    /// <summary>Only looks, changes nothing.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (_driver is null) return;
        await _gate.WaitAsync(ct);
        try { Took(await _driver.StatusAsync(ct)); }
        finally { _gate.Release(); }
    }

    public async Task TickAsync(CancellationToken ct, bool stopForeign = false)
    {
        if (_driver is null) return;
        await _gate.WaitAsync(ct);
        try
        {
            var settings = _store.Current.Hotspot;
            var key = settings.Ssid + "\n" + settings.Password;
            var now = await _driver.StatusAsync(ct);
            if (!Wanted)
            {
                if (now.State == "on" && (_owned || stopForeign)) now = await StopOwnAsync(ct);
                else if (now.State == "off" && now.Error is null) Disown();
            }
            else if (now.State == "on")
            {
                // New name or password: only our own hotspot is started again, never somebody else's.
                if (_owned && _applied is not null && _applied != key)
                {
                    var stopped = await StopOwnAsync(ct);
                    now = stopped.State == "off" ? await StartOwnAsync(settings, key, ct) : stopped;
                }
            }
            else if (now.State == "off" && now.Error is null)
            {
                now = await StartOwnAsync(settings, key, ct);
            }
            Took(now);
        }
        finally { _gate.Release(); }
    }

    private async Task<HotspotReply> StartOwnAsync(HotspotConfig settings, string key, CancellationToken ct)
    {
        if (settings.Password.Length < HotspotConfig.MinPassword) return new("off", Error: "password");
        var reply = await _driver!.StartAsync(settings.Ssid, settings.Password, ct);
        if (reply.State != "on") return reply;
        (_owned, _applied) = (true, key);
        _restoreTimeout |= reply.TimeoutDisabled;
        WriteMarker();
        Log.Write("hotspot started");
        return reply;
    }

    private async Task<HotspotReply> StopOwnAsync(CancellationToken ct)
    {
        var reply = await _driver!.StopAsync(_restoreTimeout, ct);
        if (reply.State == "off" && reply.Error is null)
        {
            Disown();
            Log.Write("hotspot stopped");
        }
        return reply;
    }

    private void Disown()
    {
        (_owned, _restoreTimeout, _applied) = (false, false, null);
        try { File.Delete(_marker); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void WriteMarker()
    {
        try { File.WriteAllText(_marker, _restoreTimeout ? "timeout" : ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"hotspot: {e.Message}"); }
    }

    private void Took(HotspotReply reply)
    {
        var changed = reply.State != _last.State || reply.Clients != _last.Clients || reply.Error != _last.Error;
        _last = reply;
        // Once per kind of problem, not every 30 s.
        var line = reply.Error is null ? "" : $"hotspot: {reply.Error} {Scrub(reply.Detail)}".TrimEnd();
        if (line != _logged && line.Length > 0) Log.Write(line);
        _logged = line;
        if (changed) Changed?.Invoke();
    }

    private string? Scrub(string? text)
    {
        var secret = _store.Current.Hotspot.Password;
        return text is null || secret.Length == 0 ? text : text.Replace(secret, "***", StringComparison.Ordinal);
    }

    public string Explain(string code, string? detail) => code switch
    {
        "no_adapter" => Lang.T("Kein WLAN-Adapter gefunden (oder er ist deaktiviert)."),
        "unsupported" => Lang.T("Der WLAN-Adapter oder sein Treiber kann keinen mobilen Hotspot."),
        "policy" => Lang.T("Der mobile Hotspot ist durch eine Richtlinie gesperrt."),
        "no_internet" => Lang.T("Der PC hat keine Netzwerkverbindung, die geteilt werden kann."),
        "band" => Lang.T("Der WLAN-Adapter kann keinen Hotspot auf 2,4 GHz."),
        "password" => Lang.T("Erst ein Passwort mit mindestens 8 Zeichen speichern."),
        "helper" => Lang.F($"Die Windows-Hotspot-Funktion antwortet nicht. {Scrub(detail)}"),
        _ => Lang.F($"Der Hotspot ließ sich nicht schalten: {Scrub(detail)}"),
    };

    /// <summary>The PC's own address on its hotspot.</summary>
    public static IPAddress Address()
    {
        try
        {
            var own = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal));
            if (own is not null) return own;
        }
        catch (NetworkInformationException) { }
        return IPAddress.Parse(FixedAddress);
    }

    /// <summary>By the phone's address: it may sit on the hotspot and still call the PC by its LAN address.</summary>
    /// <returns>"hotspot" if the phone is in the hotspot's network (/24), else "wlan".</returns>
    public static string PathOf(IPAddress? phone, IPAddress hotspot)
    {
        if (phone is null) return "wlan";
        if (phone.IsIPv4MappedToIPv6) phone = phone.MapToIPv4();
        return phone.GetAddressBytes() is { Length: 4 } a && a.AsSpan(0, 3).SequenceEqual(hotspot.GetAddressBytes().AsSpan(0, 3))
            ? "hotspot" : "wlan";
    }

    public async ValueTask DisposeAsync()
    {
        _store.Changed -= OnConfigChanged;
        await _stop.CancelAsync();
        await _loop;
        if (_driver is null) return;
        if (_owned)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await _gate.WaitAsync(limit.Token);
                try { await StopOwnAsync(limit.Token); }
                finally { _gate.Release(); }
            }
            catch (Exception e) { Log.Write($"hotspot: could not be stopped: {e.Message}"); }
        }
        await _driver.DisposeAsync();
    }
}
