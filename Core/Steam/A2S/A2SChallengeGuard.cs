using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TinySteamClient.Steam.A2S;

/// <summary>
/// Stateless HMAC-SHA256 challenge generator and verifier for A2S server browser queries.
/// Loopback senders bypass the challenge; remote senders are accepted during the slice a
/// challenge was issued in and the immediately following slice.
/// </summary>
internal sealed class A2SChallengeGuard(long lifetimeMilliseconds)
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Verifies <paramref name="offered"/> for the sender at <paramref name="nowMilliseconds"/>.
    /// When false, <paramref name="currentChallenge"/> holds the challenge to echo back in S2A_CHALLENGE.
    /// </summary>
    public bool Verify(uint ip, ushort port, uint offered, long nowMilliseconds, out uint currentChallenge)
    {
        if ((ip >> 24) == 127)
        {
            currentChallenge = 0;
            return true;
        }

        long slice = nowMilliseconds / lifetimeMilliseconds;
        currentChallenge = Compute(ip, port, slice);
        return Same(offered, currentChallenge) || Same(offered, Compute(ip, port, slice - 1));
    }

    private uint Compute(uint ip, ushort port, long slice)
    {
        Span<byte> input = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(input, ip);
        BinaryPrimitives.WriteUInt16LittleEndian(input[4..], port);
        BinaryPrimitives.WriteInt64LittleEndian(input[8..], slice);

        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_key, input, hash);
        uint challenge = BinaryPrimitives.ReadUInt32LittleEndian(hash);

        // 0xFFFFFFFF is the protocol's "no challenge yet", and never one that is handed out.
        return challenge == ServerQuery.NoChallenge ? challenge - 1 : challenge;
    }

    private static bool Same(uint offered, uint expected)
    {
        Span<byte> left = stackalloc byte[4];
        Span<byte> right = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(left, offered);
        BinaryPrimitives.WriteUInt32LittleEndian(right, expected);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }
}
