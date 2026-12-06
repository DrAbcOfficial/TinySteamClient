using System.Buffers.Binary;
using TinySteamClient.Steam;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Tests;

internal static class SessionTests
{
    private const uint Sender = 0x0A000001;
    private const ushort SenderPort = 27015;
    private const ulong Player = 76561198000000000;

    /// <summary>The one session the core hands out, advertised, for the duration of a check.</summary>
    public static void WithSession(Action<GameServerSession> body)
    {
        Check.Equal(1, Runtime.CreateLocalUser(out int pipe, 3), "CreateLocalUser");
        Check.Equal(Runtime.HSteamPipe, pipe, "the pipe handed out");
        try
        {
            GameServerSession session = Runtime.GameServer ?? throw new Exception("no session");
            session.SetAdvertiseServerActive(true);
            body(session);
        }
        finally
        {
            Runtime.ReleaseUser(Runtime.HSteamPipe, Runtime.HSteamUser);
        }
    }

    public static void Run()
    {
        WithSession(session =>
        {
            // Unauthenticated connections: universe Public, AnonGameServer, instance 1, sequential accounts.
            ulong first = session.CreateUnauthenticatedUserConnection();
            ulong second = session.CreateUnauthenticatedUserConnection();
            Check.Equal((1ul << 56) | (4ul << 52) | (1ul << 32), first, "the first unauthenticated user");
            Check.Equal(first + 1, second, "the second one");
            Check.True(session.UpdateUserData(first, "bot", 3), "UpdateUserData of a known user");
            Check.False(session.UpdateUserData(12345, "nobody", 0), "UpdateUserData of an unknown user");
            session.SendUserDisconnect(first);
            Check.False(session.UpdateUserData(first, "bot", 3), "UpdateUserData after SendUserDisconnect");

            // BeginAuthSession: while not logged on the verdict is the callback's; a second session
            // of the same user is refused until EndAuthSession.
            Check.Equal(0, session.BeginAuthSession([1, 2, 3], Player), "BeginAuthSession while not logged on");
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, 240, "DE");
            Check.True(session.LoggedOn, "logged on");
            Check.Equal(0, session.BeginAuthSession([1, 2, 3], Player), "BeginAuthSession");
            Check.Equal(2, session.BeginAuthSession([1, 2, 3], Player), "a second BeginAuthSession");
            session.EndAuthSession(Player);
            Check.Equal(0, session.BeginAuthSession([1, 2, 3], Player), "BeginAuthSession after EndAuthSession");
            Check.Equal(1, session.BeginAuthSession([], Player), "an empty ticket");
            Check.Equal(1, session.BeginAuthSession(new byte[GameServerSession.MaxTicketBytes + 1], Player), "an oversized ticket");

            // Connect blobs: nothing here carries a signature by Valve.
            Check.False(session.SendUserConnectAndAuthenticate(Sender, [], out _), "an empty blob");
            Check.False(session.SendUserConnectAndAuthenticate(Sender, new byte[GameServerSession.MaxBlobBytes + 1], out _), "an oversized blob");
            Check.False(session.SendUserConnectAndAuthenticate(Sender, new byte[202], out ulong id), "an unsigned blob");
            Check.Equal(0ul, id, "no SteamID for a rejected blob");
        });
    }

    /// <summary>With TINYSTEAM_A2S_CHALLENGE set (see Program), A2S_PLAYER and A2S_RULES take the handshake.</summary>
    public static void Challenge()
    {
        WithSession(session =>
        {
            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'U'], Sender, SenderPort), "a request without a challenge is answered with one");
            byte[] challengeReply = Next(session);
            Check.Equal(9, challengeReply.Length, "the challenge reply is nine bytes");
            Check.Equal((byte)'A', challengeReply[4], "and an S2A_CHALLENGE");
            uint challenge = BinaryPrimitives.ReadUInt32LittleEndian(challengeReply.AsSpan(5));
            Check.True(challenge != ServerQuery.NoChallenge, "the challenge is never the 'none' marker");

            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', 1, 2, 3, 4], Sender, SenderPort), "a wrong challenge is not answered");
            Check.Equal(0, session.GetNextOutgoingPacket(new byte[64], out _, out _), "and nothing is queued for it");

            byte[] withChallenge = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', .. challengeReply.AsSpan(5)];
            Check.True(session.HandleIncomingPacket(withChallenge, Sender, SenderPort), "the challenge is accepted");
            Check.Equal((byte)'D', Next(session)[4], "and the players follow");

            Check.False(session.HandleIncomingPacket(withChallenge, Sender + 1, SenderPort), "another sender cannot use this challenge");

            byte[] rules = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'V', .. challengeReply.AsSpan(5)];
            Check.True(session.HandleIncomingPacket(rules, Sender, SenderPort), "the same challenge serves A2S_RULES");
            Check.Equal((byte)'E', Next(session)[4], "and the rules follow");

            // A2S_INFO needs none, like in the protocol.
            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. ServerQuery.InfoRequest, 0], Sender, SenderPort), "A2S_INFO");
            Check.Equal((byte)'I', Next(session)[4], "is answered outright");

            // What is not a query.
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF], Sender, SenderPort), "four bytes");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFE, (byte)'T'], Sender, SenderPort), "no connectionless header");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'T'], Sender, SenderPort), "a bare 'T'");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'W'], Sender, SenderPort), "an unknown query");
        });
    }

    private static byte[] Next(GameServerSession session)
    {
        byte[] buffer = new byte[2048];
        int length = session.GetNextOutgoingPacket(buffer, out uint ip, out ushort port);
        Check.True(length > 0, "a packet is queued");
        Check.Equal(Sender, ip, "addressed to the sender");
        Check.Equal(SenderPort, port, "on the sender's port");
        return buffer[..length];
    }
}
