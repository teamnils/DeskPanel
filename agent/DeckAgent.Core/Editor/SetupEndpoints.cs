using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DeckAgent.Core.Editor;

/// <summary>What the setup assistant needs from the operating system; null means "not known here".</summary>
public interface ISetupHost
{
    bool? Autostart();
    bool SetAutostart(bool on);
    bool? Firewall();
}

/// <summary>The assistant is shown by itself only after a first installation, until it is finished or left.</summary>
public static class SetupMarker
{
    private static string File(string dataDir) => Path.Combine(dataDir, "setup-pending");
    public static bool Pending(string dataDir) => System.IO.File.Exists(File(dataDir));
    public static void Set(string dataDir) => System.IO.File.WriteAllText(File(dataDir), "");
    public static void Clear(string dataDir) => System.IO.File.Delete(File(dataDir));
}

public sealed partial class EditorServer
{
    public ISetupHost? SetupHost { get; set; }
    /// <summary>Null where there is no desktop app (Linux).</summary>
    public NewerVersion? Updates { get; set; }

    private void MapSetup(WebApplication app)
    {
        app.MapGet("/setup", () => Asset("setup.html", "text/html; charset=utf-8"));
        app.MapGet("/setup.js", () => Asset("setup.js", "text/javascript; charset=utf-8"));
        app.MapGet("/setup.css", () => Asset("setup.css", "text/css; charset=utf-8"));

        app.MapGet("/api/setup", () => Results.Json(new
        {
            folder = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
            windows = OperatingSystem.IsWindows(),
            admin = Environment.IsPrivilegedProcess,
            autostart = SetupHost?.Autostart(),
            firewall = SetupHost?.Firewall(),
            pending = SetupMarker.Pending(_store.DataDir),
        }));
        app.MapPost("/api/setup/autostart", (SwitchRequest r) =>
            Results.Json(new { ok = SetupHost?.SetAutostart(r.On) ?? false, autostart = SetupHost?.Autostart() }));
        app.MapPost("/api/setup/done", () =>
        {
            SetupMarker.Clear(_store.DataDir);
            return Results.Json(new { });
        });
        app.MapGet("/api/update", async (CancellationToken ct) =>
        {
            var release = Updates is not null && _store.Current.UpdateCheck ? await Updates.FindAsync(ct) : null;
            return Results.Json(new { app = Updates is not null, version = release?.Version, url = release?.Url });
        });
        app.MapGet("/api/sensors", () => Results.Json(_server?.SensorReport() ?? []));
        app.MapPost("/api/setup/install-app", async (CancellationToken ct) =>
        {
            if (_server?.Usb is not { } usb || !File.Exists(_server.ApkPath))
                return Results.Json(new { ok = false, message = Lang.T("Die App-Datei oder die USB-Verbindung fehlt.") });
            var (ok, message) = await usb.InstallAsync(_server.ApkPath, ct);
            return Results.Json(new { ok, message });
        });
    }

    private sealed record SwitchRequest(bool On);
}
