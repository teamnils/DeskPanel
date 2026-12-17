using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DeckAgent.Core;

/// <summary>
/// The phone broadcasts a request, the agent answers with its port. Carries no secret:
/// the phone verifies the server later through the mutual authentication.
/// </summary>
public sealed class DiscoveryResponder : IDisposable
{
    public const string Request = "DESKPANEL_DISCOVER_V1";

    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();

    public int Port { get; }

    public DiscoveryResponder(int port, int serverPort, bool loopbackOnly = false)
    {
        _udp = new UdpClient(new IPEndPoint(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port));
        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _ = ListenAsync(serverPort);
    }

    private async Task ListenAsync(int serverPort)
    {
        var reply = JsonSerializer.SerializeToUtf8Bytes(new { app = "DeskPanel", port = serverPort, name = Environment.MachineName });
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var packet = await _udp.ReceiveAsync(_stop.Token);
                if (!IpFilter.IsAllowed(packet.RemoteEndPoint.Address)) continue;
                if (packet.Buffer.Length != Request.Length || Encoding.ASCII.GetString(packet.Buffer) != Request) continue;
                await _udp.SendAsync(reply, packet.RemoteEndPoint, _stop.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { /* e.g. ICMP port unreachable from a client that left */ }
            catch (Exception e)
            {
                // Without this the listener would end silently and the phone could never find the PC again.
                Log.Write($"discovery: {e.GetType().Name}: {e.Message}");
                try { await Task.Delay(1000, _stop.Token); } catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
    }
}
