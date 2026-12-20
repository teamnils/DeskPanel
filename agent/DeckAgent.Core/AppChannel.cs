using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DeckAgent.Core;

/// <summary>
/// How the desktop app talks to the running agent: a named pipe on this PC, one request line and one answer line.
/// Only the current user may open it, never over the network, and only the installed app gets an answer:
/// a login link lets its holder define actions.
/// </summary>
public sealed class AppChannel : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5), Presence = TimeSpan.FromSeconds(15);

    private readonly NamedPipeServerStream _pipe;
    private readonly string _appPath;
    private readonly Func<string, object?> _answer;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private long _seen = long.MinValue;

    public static string PipeName(string instance) =>
        $"DeskPanel.App.{WindowsIdentity.GetCurrent().User!.Value}.{Process.GetCurrentProcess().SessionId}{Suffix(instance)}";

    /// <summary>
    /// Starts something as the normal user. Right after logon Explorer may not be there yet, then there is no
    /// user token to start with: try again for a while.
    /// </summary>
    public static async Task<bool> StartWhenExplorerIsThereAsync(Action start, int tries, TimeSpan pause)
    {
        for (var i = 1; ; i++)
        {
            try
            {
                start();
                return true;
            }
            catch (InvalidOperationException e)
            {
                if (i >= tries) { Log.Write($"could not start the app: {e.Message}"); return false; }
            }
            catch (Exception e)
            {
                Log.Write($"could not start the app: {e.Message}");
                return false;
            }
            await Task.Delay(pause);
        }
    }

    /// <summary>Test instances get names of their own, so they never meet the installed agent.</summary>
    public static string Suffix(string instance) => instance.Length == 0 ? "" : "." + instance;

    public static bool ValidInstance(string instance) =>
        instance.Length <= 32 && instance.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>True while the app asked for something a short while ago: it then shows the tray icon.</summary>
    public bool AppPresent => _seen != long.MinValue && Environment.TickCount64 - _seen < Presence.TotalMilliseconds;

    /// <summary>The app was just started: give it time before the agent shows its own icon.</summary>
    public void ExpectApp() => _seen = Environment.TickCount64;

    /// <param name="answer">The answer for a command, null for an unknown one.</param>
    public AppChannel(string pipeName, string appPath, Func<string, object?> answer)
    {
        (_appPath, _answer) = (Path.GetFullPath(appPath), answer);
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User!;
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        // The app checks the owner: nobody else can make a pipe that belongs to this user.
        security.SetOwner(user);
        // One instance, held for the whole run: a second creator of the same name fails.
        _pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
        _loop = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _pipe.WaitForConnectionAsync(_stop.Token);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(RequestTimeout);
                await HandleAsync(limit.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException) { Log.Write($"app channel: {e.Message}"); }
            finally
            {
                // Also after the client left first: the pipe is then broken and has to be reset too.
                try { _pipe.Disconnect(); }
                catch (InvalidOperationException) { } // nobody had connected
            }
        }
    }

    private async Task HandleAsync(CancellationToken ct)
    {
        // Who is asking is read before anything they sent.
        var client = ClientPath(_pipe.SafePipeHandle);
        if (!string.Equals(client, _appPath, StringComparison.OrdinalIgnoreCase))
        {
            Log.Write($"app channel: refused {Path.GetFileName(client ?? "an unknown program")}");
            return;
        }
        var command = await ReadLineAsync(ct);
        var answer = _answer(command);
        if (answer is null) return;
        _seen = Environment.TickCount64;
        await _pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web) + "\n"), ct);
        // Disconnecting throws away what the client has not read yet: wait until it closes its end.
        _ = await _pipe.ReadAsync(new byte[1], ct);
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (line.Count < 64 && await _pipe.ReadAsync(one, ct) == 1 && one[0] != '\n') line.Add(one[0]);
        return Encoding.UTF8.GetString([.. line]).Trim();
    }

    private static string? ClientPath(SafePipeHandle pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe, out var id)) return null;
        using var process = OpenProcess(0x1000 /* query limited information */, false, id);
        if (process.IsInvalid) return null;
        var path = new StringBuilder(32768);
        var size = path.Capacity;
        return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        await _pipe.DisposeAsync();
        _stop.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
}
