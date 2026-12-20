using System.Numerics;
using System.Security.Cryptography;

namespace TinySteamClient.Steam;

/// <summary>
/// Checks the signature of an App Ownership Certificate, the signed part of every Steam connect
/// ticket. Valve signs the certificate - from its length field up to the signature - with its
/// "System" key: RSA-1024, public exponent 17, PKCS#1 v1.5 with SHA-1. The key is public (it is in
/// open-source Steam libraries such as node-steam-crypto's system.pem). The arithmetic is done
/// directly so that the module needs no crypto library from the system.
/// </summary>
internal static class CertificateVerifier
{
    /// <summary>Modulus, big-endian.</summary>
    private const string ModulusHex =
        "dfec1ad62c10662c17353a14b07c59117f9dd3d82b7ae3e015cd191e46e87b8774a2184631a9031479828ee945a24912a92368"
        + "7389cf69a1b16146bdc1bebfd6011bd881d4dc90fbfe4f527366cb9570d7c58eba1c7a3375a1623446bb60b78068fa13a77a8a3"
        + "74b9ec6f45d5f3a99f99ec43ae963a2bb881928e0e714c04289";

    private const int PublicExponent = 17;
    private const int ModulusBytes = 128;

    /// <summary>DER DigestInfo for SHA-1, without the digest itself.</summary>
    private static readonly byte[] s_sha1DigestInfo = Convert.FromHexString("3021300906052b0e03021a05000414");

    private static readonly BigInteger s_modulus = ReadBigEndian(Convert.FromHexString(ModulusHex));
    private static readonly BigInteger s_exponent = new(PublicExponent);

    /// <summary>What stands in for Valve's key while the offline checks run: they sign their
    /// certificates with a key of their own, as nothing they can build is signed by Valve's.
    /// Null for the real check.</summary>
    internal static CheckSignature? Check { get; set; }

    internal delegate bool CheckSignature(ReadOnlySpan<byte> signedData, ReadOnlySpan<byte> signature, out string? reason);

    public static bool Verify(ReadOnlySpan<byte> signedData, ReadOnlySpan<byte> signature, out string? reason)
    {
        CheckSignature? check = Check;
        return check != null
            ? check(signedData, signature, out reason)
            : Verify(signedData, signature, s_modulus, ModulusBytes, s_exponent, out reason);
    }

    /// <summary>The same check against a key named by the caller; the tests bring their own.</summary>
    internal static bool Verify(ReadOnlySpan<byte> signedData, ReadOnlySpan<byte> signature, BigInteger modulus, int modulusBytes,
        BigInteger exponent, out string? reason)
    {
        if (signature.Length != modulusBytes)
        {
            reason = $"certificate signature is {signature.Length} bytes, expected {modulusBytes}";
            return false;
        }

        BigInteger value = ReadBigEndian(signature);
        if (value >= modulus)
        {
            reason = "certificate signature is out of range";
            return false;
        }

        // RSASSA-PKCS1-v1_5: EM = 0x00 0x01 PS 0x00 DigestInfo || hash, with PS being 0xFF bytes.
        int padding = modulusBytes - 3 - s_sha1DigestInfo.Length - SHA1.HashSizeInBytes;
        byte[] expected = new byte[modulusBytes];
        expected[1] = 0x01;
        expected.AsSpan(2, padding).Fill(0xFF);
        s_sha1DigestInfo.CopyTo(expected.AsSpan(3 + padding));
        SHA1.HashData(signedData).CopyTo(expected.AsSpan(3 + padding + s_sha1DigestInfo.Length));

        byte[] encoded = BigInteger.ModPow(value, exponent, modulus)
            .ToByteArray(isUnsigned: true, isBigEndian: true);
        Span<byte> block = stackalloc byte[modulusBytes];
        block.Clear();
        encoded.CopyTo(block[(modulusBytes - encoded.Length)..]);

        if (!CryptographicOperations.FixedTimeEquals(block, expected))
        {
            reason = "certificate signature does not verify against Valve's key";
            return false;
        }

        reason = null;
        return true;
    }

    private static BigInteger ReadBigEndian(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
}
