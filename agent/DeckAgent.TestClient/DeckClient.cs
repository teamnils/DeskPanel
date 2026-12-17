using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeckAgent.Core;

namespace DeckAgent.TestClient;

/// <summary>Speaks the same protocol the phone will.</summary>
public sealed class DeckClient : IDisposable
{
    private readonly ClientWebSocket _socket = new();

    public async Task ConnectAsync(Uri url, CancellationToken ct) => await _socket.ConnectAsync(url, ct);

    /// <returns>true only if both sides proved they know the token.</returns>
    public async Task<bool> AuthenticateAsync(string token, CancellationToken ct, string? device = null)
    {
        var hello = await ReceiveAsync(ct);
        if (hello is null) return false;
        var nonce = hello.Value.GetProperty("nonce").GetString()!;
        var cnonce = Auth.NewNonce();
        await SendAsync(new { type = "auth", cnonce, proof = Auth.ClientProof(token, nonce, cnonce), device }, ct);
        var ok = await ReceiveAsync(ct);
        return ok is { } m && m.GetProperty("type").GetString() == "auth_ok"
               && Auth.Matches(Auth.ServerProof(token, nonce, cnonce), m.GetProperty("proof").GetString());
    }

    /// <summary>What the phone does with the 6-digit code.</summary>
    /// <returns>the decrypted payload, or the refusal reason in <c>Error</c>.</returns>
    public async Task<(JsonElement? Data, string? Error)> PairAsync(string code, CancellationToken ct)
    {
        await WaitForAsync("hello", ct);
        var srp = new Srp.Client();
        await SendAsync(new { type = "pair_start", a = Convert.ToBase64String(srp.A) }, ct);
        var challenge = await ReceiveAsync(ct) ?? throw new WebSocketException("closed during pairing");
        if (Error(challenge) is { } refused) return (null, refused);

        byte[] Bytes(JsonElement e, string name) => Convert.FromBase64String(e.GetProperty(name).GetString()!);
        var (m1, key) = srp.Prove(code, Bytes(challenge, "salt"), Bytes(challenge, "b"));
        await SendAsync(new { type = "pair_proof", m1 = Convert.ToBase64String(m1) }, ct);
        var result = await ReceiveAsync(ct) ?? throw new WebSocketException("closed during pairing");
        if (Error(result) is { } wrong) return (null, wrong);
        // The agent has to prove that it knows the code too.
        if (!srp.Confirm(Bytes(result, "m2"))) return (null, "bad_server");
        var plain = Srp.Decrypt(key, Bytes(result, "iv"), Bytes(result, "data"));
        return (JsonDocument.Parse(plain).RootElement.Clone(), null);

        static string? Error(JsonElement m) =>
            m.GetProperty("type").GetString() == "pair_error" ? m.GetProperty("error").GetString() : null;
    }

    public WebSocketCloseStatus? CloseStatus => _socket.CloseStatus;

    public Task SendAsync(object message, CancellationToken ct) =>
        _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, ct);

    /// <returns>null once the server closed the connection.</returns>
    public async Task<JsonElement?> ReceiveAsync(CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            data.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return JsonDocument.Parse(data.ToArray()).RootElement.Clone();
        }
    }

    public async Task<JsonElement> WaitForAsync(string type, CancellationToken ct)
    {
        while (await ReceiveAsync(ct) is { } m)
            if (m.GetProperty("type").GetString() == type) return m;
        throw new WebSocketException($"connection closed while waiting for '{type}'");
    }

    public static async Task<(IPAddress Address, string Reply)?> DiscoverAsync(IPAddress target, int port, TimeSpan wait)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        await udp.SendAsync(Encoding.ASCII.GetBytes(DiscoveryResponder.Request), new IPEndPoint(target, port));
        using var timeout = new CancellationTokenSource(wait);
        try
        {
            var packet = await udp.ReceiveAsync(timeout.Token);
            return (packet.RemoteEndPoint.Address, Encoding.UTF8.GetString(packet.Buffer));
        }
        catch (OperationCanceledException) { return null; }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        if (_socket.State == WebSocketState.Open)
            await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);
    }

    public void Dispose() => _socket.Dispose();
}
