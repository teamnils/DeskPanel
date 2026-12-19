using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeckAgent.Core;

/// <summary>
/// Windows: the Mobile Hotspot API is WinRT, which Windows PowerShell can call without any extra library.
/// The helper (hotspot.ps1 next to the program) stays running and answers one JSON line per request.
/// The password travels over its standard input only, never on a command line.
/// </summary>
public sealed class PowerShellHotspot(string script) : IHotspotDriver
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(40);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;

    public Task<HotspotReply> StatusAsync(CancellationToken ct) => SendAsync(new { cmd = "status" }, ct);

    public Task<HotspotReply> StartAsync(string ssid, string password, CancellationToken ct) =>
        SendAsync(new { cmd = "start", ssid, password }, ct);

    public Task<HotspotReply> StopAsync(bool restoreTimeout, CancellationToken ct) => SendAsync(new { cmd = "stop", restoreTimeout }, ct);

    private async Task<HotspotReply> SendAsync(object request, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            try
            {
                var process = Running();
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), limit.Token);
                await process.StandardInput.FlushAsync(limit.Token);
                while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
                {
                    if (!line.StartsWith('{')) continue;
                    return JsonSerializer.Deserialize<HotspotReply>(line, ConfigStore.Json) ?? new("off", Error: "helper");
                }
                End();
                return new("off", Error: "helper");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { End(); throw; }
            catch (Exception e) when (e is OperationCanceledException or IOException or JsonException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                // A helper that hangs or died is replaced on the next request.
                End();
                return new("off", Error: "helper", Detail: e.GetType().Name);
            }
        }
        finally { _gate.Release(); }
    }

    private Process Running()
    {
        if (_process is { HasExited: false }) return _process;
        if (!File.Exists(script)) throw new IOException("hotspot.ps1 is missing");
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            info.ArgumentList.Add(argument);
        return _process = Process.Start(info) ?? throw new InvalidOperationException("powershell did not start");
    }

    private void End()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        End();
        return ValueTask.CompletedTask;
    }
}
