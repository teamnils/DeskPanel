using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace DeckAgent.Core;

/// <summary>
/// SRP-6a with the RFC 5054 2048-bit group and SHA-256, used to pair the phone with a 6-digit code.
/// The code never goes over the network, a passive listener learns nothing, and an active attacker
/// gets one online guess per attempt. The phone side is android/core/Srp.kt; both share a test vector.
/// </summary>
public static class Srp
{
    private const int Width = 256;

    public static readonly BigInteger N = BigInteger.Parse("0" +
        "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050A37329CBB4A099ED8193E0757767A13D" +
        "D52312AB4B03310DCD7F48A9DA04FD50E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8" +
        "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A436C6481" +
        "F1D2B9078717461A5B9D32E688F87748544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6" +
        "AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB694B5C803D89F7AE435DE236D525F5475" +
        "9B65E372FCD68EF20FA7111F9E4AFF73", NumberStyles.HexNumber);

    private static readonly BigInteger G = 2;
    private static readonly BigInteger K = Number(Hash(Pad(N), Pad(G)));

    public static byte[] Hash(params byte[][] parts) => SHA256.HashData(parts.SelectMany(p => p).ToArray());

    public static BigInteger Number(byte[] bigEndian) => new(bigEndian, isUnsigned: true, isBigEndian: true);

    public static byte[] Pad(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = new byte[Width];
        bytes.CopyTo(result, Width - bytes.Length);
        return result;
    }

    private static BigInteger Secret(string code, byte[] salt) =>
        Number(Hash(salt, Hash(Encoding.UTF8.GetBytes("deskpanel:" + code))));

    private static byte[] ClientEvidence(byte[] a, byte[] b, byte[] key) => Hash("client"u8.ToArray(), a, b, key);
    private static byte[] ServerEvidence(byte[] a, byte[] m1, byte[] key) => Hash("server"u8.ToArray(), a, m1, key);

    /// <summary>The key that encrypts what the agent hands out.</summary>
    public static byte[] PayloadKey(byte[] sessionKey) =>
        HMACSHA256.HashData(sessionKey, "deskpanel-pairing-key"u8.ToArray());

    /// <summary>The agent's half of one pairing attempt.</summary>
    public sealed class Server
    {
        private readonly BigInteger _v, _b;

        public byte[] Salt { get; }
        public byte[] B { get; }

        public Server(string code, byte[]? salt = null, byte[]? secret = null)
        {
            Salt = salt ?? RandomNumberGenerator.GetBytes(16);
            _v = BigInteger.ModPow(G, Secret(code, Salt), N);
            _b = Number(secret ?? RandomNumberGenerator.GetBytes(32));
            B = Pad((K * _v + BigInteger.ModPow(G, _b, N)) % N);
        }

        /// <returns>null if the proof is wrong, otherwise our proof and the session key.</returns>
        public (byte[] M2, byte[] Key)? Verify(byte[] a, byte[] m1)
        {
            if (a.Length != Width) return null;
            var bigA = Number(a);
            if (bigA % N == 0) return null; // would force the shared secret to zero
            var u = Number(Hash(a, B));
            if (u == 0) return null;
            var key = Hash(Pad(BigInteger.ModPow(bigA * BigInteger.ModPow(_v, u, N) % N, _b, N)));
            return CryptographicOperations.FixedTimeEquals(ClientEvidence(a, B, key), m1)
                ? (ServerEvidence(a, m1, key), key) : null;
        }
    }

    /// <summary>The phone's half. Used here by the test client and the tests.</summary>
    public sealed class Client
    {
        private readonly BigInteger _a;
        private byte[] _m1 = [];
        private byte[] _key = [];

        public byte[] A { get; }

        public Client(byte[]? secret = null)
        {
            _a = Number(secret ?? RandomNumberGenerator.GetBytes(32));
            A = Pad(BigInteger.ModPow(G, _a, N));
        }

        public (byte[] M1, byte[] Key) Prove(string code, byte[] salt, byte[] b)
        {
            var bigB = Number(b);
            var u = Number(Hash(A, b));
            if (b.Length != Width || bigB % N == 0 || u == 0) throw new InvalidDataException("invalid pairing challenge");
            var x = Secret(code, salt);
            var basis = (bigB - K * BigInteger.ModPow(G, x, N) % N + N) % N;
            _key = Hash(Pad(BigInteger.ModPow(basis, _a + u * x, N)));
            _m1 = ClientEvidence(A, b, _key);
            return (_m1, _key);
        }

        public bool Confirm(byte[] m2) => CryptographicOperations.FixedTimeEquals(ServerEvidence(A, _m1, _key), m2);
    }

    /// <returns>iv (12 bytes) and ciphertext followed by the 16 byte tag, as Java expects it.</returns>
    public static (byte[] Iv, byte[] Data) Encrypt(byte[] sessionKey, byte[] plain)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var data = new byte[plain.Length + 16];
        using var aes = new AesGcm(PayloadKey(sessionKey), 16);
        aes.Encrypt(iv, plain, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length));
        return (iv, data);
    }

    public static byte[] Decrypt(byte[] sessionKey, byte[] iv, byte[] data)
    {
        var plain = new byte[data.Length - 16];
        using var aes = new AesGcm(PayloadKey(sessionKey), 16);
        aes.Decrypt(iv, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain);
        return plain;
    }
}

/// <summary>
/// Pairing is only possible while the user has opened this window in the editor.
/// One code, ten minutes, three wrong proofs, one successful pairing.
/// </summary>
public sealed class PairingWindow(Func<DateTime>? clock = null)
{
    public const int MaxFailures = 3;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly Lock _gate = new();
    private string? _code;
    private DateTime _expires;
    private int _failures;

    /// <summary>Set once a phone has paired through the last opened window.</summary>
    public bool Succeeded { get; private set; }

    public string Open()
    {
        lock (_gate)
        {
            _code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            (_expires, _failures, Succeeded) = (_now() + Lifetime, 0, false);
            return _code;
        }
    }

    public void Close()
    {
        lock (_gate) _code = null;
    }

    /// <summary>The current code and how long it stays valid, or null while closed.</summary>
    public (string Code, TimeSpan Left)? Current
    {
        get
        {
            lock (_gate)
            {
                if (_code is not null && _now() >= _expires) _code = null;
                return _code is null ? null : (_code, _expires - _now());
            }
        }
    }

    /// <summary>Checks one proof. Failures are counted here, so parallel connections share the limit.</summary>
    public (byte[] M2, byte[] Key)? Verify(Srp.Server attempt, string code, byte[] a, byte[] m1)
    {
        lock (_gate)
        {
            // A new or closed window invalidates attempts started before.
            if (Current is not { } open || open.Code != code) return null;
            if (attempt.Verify(a, m1) is { } ok)
            {
                _code = null;
                Succeeded = true;
                return ok;
            }
            if (++_failures >= MaxFailures) _code = null;
            return null;
        }
    }
}
