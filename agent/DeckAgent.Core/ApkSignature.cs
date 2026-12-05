using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DeckAgent.Core;

/// <summary>
/// Checks that an APK is intact and signed with the DeskPanel release key (APK Signature Scheme v2),
/// before the agent offers it to the phone as an update. Android checks again when installing.
/// </summary>
public static class ApkSignature
{
    /// <summary>SHA-256 of the certificate of the published releases (public information).</summary>
    public const string ReleaseCertificate = "68e13d0936f37a5bc25bb56231d1d29d48e2fd8c4033604d4f6c39f745b9fa57";

    /// <summary>
    /// A file of this name next to the agent holds the SHA-256 of another certificate, for people who
    /// build and sign the app themselves. The program folder is writable by administrators only.
    /// </summary>
    public const string CertificateFile = "apk-cert.sha256";

    private const uint V2 = 0x7109871a, V3 = 0xf05368c0, RsaSha256 = 0x0103, RsaSha512 = 0x0104;
    private const int Chunk = 1 << 20;

    /// <summary>The release certificate, or the one named in <see cref="CertificateFile"/>.</summary>
    /// <returns>Lower case hex; empty (nothing matches) if the file exists but is not a fingerprint.</returns>
    public static string TrustedCertificate(string programDir)
    {
        var file = Path.Combine(programDir, CertificateFile);
        if (!File.Exists(file)) return ReleaseCertificate;
        // keytool and apksigner print the fingerprint with or without colons.
        var text = File.ReadAllText(file).Trim().Replace(":", "").ToLowerInvariant();
        return text.Length == 64 && text.All(char.IsAsciiHexDigit) ? text : "";
    }

    public static bool IsSignedWith(byte[] apk, string certificateSha256)
    {
        try { return Check(apk, certificateSha256); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException or CryptographicException)
        {
            return false;
        }
    }

    private static bool Check(byte[] apk, string expected)
    {
        var end = apk.Length - 22;
        while (end >= 0 && BinaryPrimitives.ReadUInt32LittleEndian(apk.AsSpan(end)) != 0x06054b50) end--;
        if (end < 0) return false;
        var directory = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(apk.AsSpan(end + 16)));
        if (!apk.AsSpan(directory - 16, 16).SequenceEqual("APK Sig Block 42"u8)) return false;
        var size = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(apk.AsSpan(directory - 24)));
        var block = directory - size - 8;

        ReadOnlyMemory<byte>? v2 = null;
        for (var at = block + 8; at < directory - 24;)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(apk.AsSpan(at)));
            var id = BinaryPrimitives.ReadUInt32LittleEndian(apk.AsSpan(at + 8));
            if (id == V2) v2 = apk.AsMemory(at + 12, length - 4);
            // Android would prefer a v3 signature; our builds have none, so one is not accepted.
            if (id == V3) return false;
            at = checked(at + 8 + length);
        }
        if (v2 is null) return false;

        var signers = Items(Prefixed(v2.Value, out _)).ToList();
        if (signers.Count != 1) return false;
        var signedData = Prefixed(signers[0], out var rest);
        var signatures = Prefixed(rest, out rest);
        var publicKey = Prefixed(rest, out _);

        var digests = Prefixed(signedData, out var afterDigests);
        var certificates = Items(Prefixed(afterDigests, out _)).ToList();
        if (certificates.Count == 0) return false;
        using var certificate = X509CertificateLoader.LoadCertificate(certificates[0].Span);
        if (Convert.ToHexStringLower(SHA256.HashData(certificate.RawData)) != expected) return false;
        if (!certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey.Span)) return false;

        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is null) return false;
        foreach (var entry in Items(signatures))
        {
            var algorithm = BinaryPrimitives.ReadUInt32LittleEndian(entry.Span);
            if (algorithm is not (RsaSha256 or RsaSha512)) continue;
            var hash = algorithm == RsaSha256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA512;
            if (!rsa.VerifyData(signedData.Span, Prefixed(entry[4..], out _).Span, hash, RSASignaturePadding.Pkcs1)) return false;
            // The signature covers the digest; the digest covers everything outside the signing block.
            var tail = apk.AsSpan(end).ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(tail.AsSpan(16), (uint)block);
            var actual = ContentDigest(hash, apk.AsMemory(0, block), apk.AsMemory(directory, end - directory), tail);
            return Items(digests).Any(d => BinaryPrimitives.ReadUInt32LittleEndian(d.Span) == algorithm &&
                                           Prefixed(d[4..], out _).Span.SequenceEqual(actual));
        }
        return false;
    }

    private static byte[] ContentDigest(HashAlgorithmName name, params ReadOnlyMemory<byte>[] sections)
    {
        var chunks = new List<byte[]>();
        using var hash = IncrementalHash.CreateHash(name);
        var header = new byte[5];
        foreach (var section in sections)
            for (var at = 0; at < section.Length; at += Chunk)
            {
                var part = section.Slice(at, Math.Min(Chunk, section.Length - at));
                header[0] = 0xa5;
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), part.Length);
                hash.AppendData(header);
                hash.AppendData(part.Span);
                chunks.Add(hash.GetHashAndReset());
            }
        header[0] = 0x5a;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), chunks.Count);
        hash.AppendData(header);
        foreach (var chunk in chunks) hash.AppendData(chunk);
        return hash.GetHashAndReset();
    }

    /// <summary>A uint32 length followed by that many bytes.</summary>
    private static ReadOnlyMemory<byte> Prefixed(ReadOnlyMemory<byte> data, out ReadOnlyMemory<byte> rest)
    {
        var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Span));
        var value = data.Slice(4, length);
        rest = data[(4 + length)..];
        return value;
    }

    private static IEnumerable<ReadOnlyMemory<byte>> Items(ReadOnlyMemory<byte> sequence)
    {
        while (sequence.Length > 0)
        {
            yield return Prefixed(sequence, out var rest);
            sequence = rest;
        }
    }
}
