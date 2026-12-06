using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DeckAgent.Core.Actions;

namespace DeckAgent.Core.Plugins;

/// <summary>What to start for one plugin.</summary>
public sealed record LaunchSpec(string File, List<string> Args, string Folder);

/// <summary>Line based connection to one running plugin.</summary>
public interface IPluginChannel : IAsyncDisposable
{
    /// <returns>null once the plugin is gone.</returns>
    Task<string?> ReadLineAsync(CancellationToken ct);
    Task WriteLineAsync(string line, CancellationToken ct);
}

public interface IPluginLauncher
{
    Task<IPluginChannel> StartAsync(LaunchSpec spec, CancellationToken ct);
}

internal static class Lines
{
    public static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static ProcessStartInfo StartInfo(LaunchSpec spec)
    {
        var info = new ProcessStartInfo(spec.File)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = spec.Folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
        };
        // Plugins read the language to answer in it (see PLUGINS.md).
        info.Environment["DESKPANEL_LANG"] = Lang.Current;
        foreach (var argument in spec.Args) info.ArgumentList.Add(argument);
        return info;
    }
}

/// <summary>Starts the plugin as a child of this process. Only for a process that is not elevated.</summary>
public sealed class DirectLauncher : IPluginLauncher
{
    public Task<IPluginChannel> StartAsync(LaunchSpec spec, CancellationToken ct)
    {
        if (Environment.IsPrivilegedProcess) throw new InvalidOperationException("refusing to start a plugin with admin rights");
        var process = Process.Start(Lines.StartInfo(spec)) ?? throw new InvalidOperationException("plugin did not start");
        return Task.FromResult<IPluginChannel>(new ProcessChannel(process));
    }

    private sealed class ProcessChannel(Process process) : IPluginChannel
    {
        public async Task<string?> ReadLineAsync(CancellationToken ct) => await process.StandardOutput.ReadLineAsync(ct);

        public async Task WriteLineAsync(string line, CancellationToken ct)
        {
            await process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

#if WINDOWS
/// <summary>
/// For the elevated agent: a helper without admin rights is started with the shell's token and
/// connects back over a pipe; it runs the plugin and relays the lines.
/// </summary>
public sealed class HostLauncher : IPluginLauncher
{
    public const string Switch = "--plugin-host";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public async Task<IPluginChannel> StartAsync(LaunchSpec spec, CancellationToken ct)
    {
        var name = "DeskPanel.plugin." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
        try
        {
            UserLauncher.StartSelf(Switch, name);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ConnectTimeout);
            await pipe.WaitForConnectionAsync(limit.Token);
            // Settings with secrets travel over this pipe: only our own program may be at the other end.
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid))
                throw new InvalidOperationException("cannot identify the plugin host");
            using (var client = Process.GetProcessById((int)pid))
                if (!string.Equals(client.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("unexpected process connected to the plugin pipe");
            var channel = new PipeChannel(pipe);
            await channel.WriteLineAsync(JsonSerializer.Serialize(spec), limit.Token);
            return channel;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }

    private sealed class PipeChannel(NamedPipeServerStream pipe) : IPluginChannel
    {
        private readonly StreamReader _reader = new(pipe, Lines.Utf8, false, 4096, leaveOpen: true);
        private readonly StreamWriter _writer = new(pipe, Lines.Utf8, 4096, leaveOpen: true);

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            try { return await _reader.ReadLineAsync(ct); }
            catch (IOException) { return null; }
        }

        public async Task WriteLineAsync(string line, CancellationToken ct)
        {
            await _writer.WriteLineAsync(line.AsMemory(), ct);
            await _writer.FlushAsync(ct);
        }

        // Closing the pipe tells the host to end the plugin.
        public ValueTask DisposeAsync() => pipe.DisposeAsync();
    }

    /// <summary>The helper side. Returns the process exit code.</summary>
    public static int RunHost(string pipeName)
    {
        if (Environment.IsPrivilegedProcess) return 2; // never run plugin code elevated
        return RunHostAsync(pipeName).GetAwaiter().GetResult();
    }

    private static async Task<int> RunHostAsync(string pipeName)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(10_000);
        using var reader = new StreamReader(pipe, Lines.Utf8, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, Lines.Utf8, 4096, leaveOpen: true);
        if (await reader.ReadLineAsync() is not { } first) return 1;
        var spec = JsonSerializer.Deserialize<LaunchSpec>(first)!;

        using var process = Process.Start(Lines.StartInfo(spec));
        if (process is null) return 1;
        var toPlugin = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                await process.StandardInput.WriteLineAsync(line);
                await process.StandardInput.FlushAsync();
            }
        });
        var fromPlugin = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                await writer.WriteLineAsync(line);
                await writer.FlushAsync();
            }
        });
        try { await await Task.WhenAny(toPlugin, fromPlugin); }
        catch (IOException) { }
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
}
#endif
