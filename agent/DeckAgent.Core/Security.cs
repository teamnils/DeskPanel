using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DeckAgent.Core;

/// <summary>Mutual HMAC challenge-response. The token itself is never transmitted.</summary>
public static class Auth
{
    public static string NewNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static string ClientProof(string token, string nonce, string cnonce) =>
        Mac(token, $"client|{nonce}|{cnonce}");

    public static string ServerProof(string token, string nonce, string cnonce) =>
        Mac(token, $"server|{cnonce}|{nonce}");

    public static bool Matches(string expected, string? actual) =>
        actual is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static string Mac(string token, string message) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(message)));
}

public static class IpFilter
{
    /// <summary>Only localhost and private IPv4 networks (RFC 1918). The firewall rule narrows this to the local subnet.</summary>
    public static bool IsAllowed(IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}

/// <summary>Blocks an address for a while after repeated failed logins.</summary>
public sealed class AuthThrottle(int maxFailures = 5, int windowSeconds = 60, Func<DateTime>? clock = null)
{
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly Dictionary<string, List<DateTime>> _failures = [];

    public bool IsBlocked(string key)
    {
        lock (_failures) return Recent(key).Count >= maxFailures;
    }

    public void Fail(string key)
    {
        lock (_failures) Recent(key).Add(_now());
    }

    private List<DateTime> Recent(string key)
    {
        if (!_failures.TryGetValue(key, out var list)) _failures[key] = list = [];
        var cutoff = _now().AddSeconds(-windowSeconds);
        list.RemoveAll(t => t < cutoff);
        return list;
    }
}
