using System.Numerics;
using System.Security.Cryptography;
using TinySteamClient.Steam;

namespace TinySteamClient.Tests;

internal static class CertificateVerifierTests
{
    public static void Run()
    {
        // A signature made by the platform's own crypto library, over a key of the test's own:
        // what is checked here is the padding and the comparison, not Valve's key.
        using RSA rsa = RSA.Create(1024);
        RSAParameters key = rsa.ExportParameters(includePrivateParameters: false);
        BigInteger modulus = new(key.Modulus, isUnsigned: true, isBigEndian: true);
        BigInteger exponent = new(key.Exponent, isUnsigned: true, isBigEndian: true);

        byte[] header = new byte[46];
        RandomNumberGenerator.Fill(header);
        byte[] signature = rsa.SignData(header, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
        Check.Equal(128, signature.Length, "signature length");

        Check.True(CertificateVerifier.Verify(header, signature, modulus, 128, exponent, out string? reason), "a valid signature: " + reason);

        byte[] tampered = (byte[])header.Clone();
        tampered[20] ^= 0x01;
        Check.False(CertificateVerifier.Verify(tampered, signature, modulus, 128, exponent, out reason), "a tampered header");

        byte[] broken = (byte[])signature.Clone();
        broken[64] ^= 0x01;
        Check.False(CertificateVerifier.Verify(header, broken, modulus, 128, exponent, out reason), "a tampered signature");

        Check.False(CertificateVerifier.Verify(header, signature.AsSpan(1), modulus, 128, exponent, out reason), "a signature one byte short");
        Check.False(CertificateVerifier.Verify(header, new byte[129], modulus, 128, exponent, out reason), "a signature one byte long");
        Check.False(CertificateVerifier.Verify(header, new byte[128], modulus, 128, exponent, out reason), "an all-zero signature");

        // s = n and s > n are not signatures of anything.
        byte[] modulusBytes = modulus.ToByteArray(isUnsigned: true, isBigEndian: true);
        Check.False(CertificateVerifier.Verify(header, modulusBytes, modulus, 128, exponent, out reason), "the modulus as a signature");
        byte[] beyond = (byte[])modulusBytes.Clone();
        beyond[0] |= 0x80;
        Check.False(CertificateVerifier.Verify(header, beyond, modulus, 128, exponent, out reason), "a signature beyond the modulus");

        // SHA-256 where SHA-1 belongs is not accepted either: a signature over the same header
        // with another digest algorithm has another DigestInfo.
        byte[] sha256 = rsa.SignData(header, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Check.False(CertificateVerifier.Verify(header, sha256, modulus, 128, exponent, out reason), "a SHA-256 signature");

        // The key this module really checks against: RSA-1024, exponent 17. Nothing signed with
        // the test's key can pass it.
        Check.False(CertificateVerifier.Verify(header, signature, out reason), "the test key against Valve's");
        Check.True(reason is { Length: > 0 }, "a reason is given");
    }
}
