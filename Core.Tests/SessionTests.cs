using System.Buffers.Binary;
using TinySteamClient.Steam;
using TinySteamClient.Steam.A2S;
using TinySteamClient.Steam.Network;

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
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, "DE");
            Check.True(session.LoggedOn, "logged on");
            Check.Equal(0, session.BeginAuthSession([1, 2, 3], Player), "BeginAuthSession");
            Check.Equal(2, session.BeginAuthSession([1, 2, 3], Player), "a second BeginAuthSession");
            session.EndAuthSession(Player);
            Check.Equal(0, session.BeginAuthSession([1, 2, 3], Player), "BeginAuthSession after EndAuthSession");
            Check.Equal(1, session.BeginAuthSession([], Player), "an empty ticket");
            Check.Equal(1, session.BeginAuthSession(new byte[GameServerSession.MaxTicketBytes + 1], Player), "an oversized ticket");

            // Connect blobs: nothing here carries a signature by Valve.
            Check.False(session.SendUserConnectAndAuthenticate(Sender, [], out _, steamIdWanted: true), "an empty blob");
            Check.False(session.SendUserConnectAndAuthenticate(Sender, new byte[GameServerSession.MaxBlobBytes + 1], out _, steamIdWanted: true), "an oversized blob");
            Check.False(session.SendUserConnectAndAuthenticate(Sender, new byte[202], out ulong id, steamIdWanted: true), "an unsigned blob");
            Check.Equal(0ul, id, "no SteamID for a rejected blob");
        });
    }

    /// <summary>
    /// The description: what the core keeps of what the engine sets is what the real client keeps
    /// - the real client's buffer sizes - and a burst of changes is one revision, reported by
    /// one heartbeat; players coming and going are no change at all.
    /// </summary>
    public static void Description()
    {
        WithSession(session =>
        {
            session.SetServerName("Tiny");
            HeartbeatStatus before = session.CaptureHeartbeat();
            Check.Equal(string.Empty, before.Version, "no version until the engine names one");
            Check.Equal(0, before.MaxPlayers, "no max players yet");

            // The strings the real client keeps in a buffer lose everything past it; one that is
            // not ASCII is cut after a whole character where the real client cuts where the byte is.
            session.SetServerName(new string('n', 100));
            session.SetGameDescription(new string('d', 100));
            session.SetModDir(new string('m', 100));
            session.SetMapName(new string('a', 100));
            session.SetGameTags(new string('t', 300));
            session.SetGameData(new string('g', 3000));
            session.SetSpectatorServerName(new string('s', 100));
            session.SetRegion("eu");
            HeartbeatStatus cut = session.CaptureHeartbeat();
            Check.Equal(GameServerSession.MaxServerNameBytes - 1, cut.ServerName.Length, "the server name");
            Check.Equal(GameServerSession.MaxGameDescriptionBytes - 1, cut.GameDescription.Length, "the game description");
            Check.Equal(GameServerSession.MaxModDirBytes - 1, cut.GameDirectory.Length, "the mod directory");
            Check.Equal(GameServerSession.MaxMapNameBytes - 1, cut.Map.Length, "the map name");
            Check.Equal(GameServerSession.MaxGameTagsBytes - 1, cut.GameType.Length, "the game tags");
            Check.Equal(GameServerSession.MaxGameDataBytes - 1, cut.GameData.Length, "the game data");
            Check.Equal(GameServerSession.MaxSpectatorServerNameBytes - 1, cut.SpectatorServerName.Length, "the spectator server name");
            Check.Equal("eu", cut.Region, "the region, as long as it comes");

            const string cjk = "名字名字名字名字名字名字名字名字名字名字名字名字名字名字";
            session.SetServerName(cjk);
            string name = session.CaptureHeartbeat().ServerName;
            Check.Equal(21, name.Length, "21 of 30 characters of a CJK name fit in 63 bytes");
            Check.True(cjk.StartsWith(name, StringComparison.Ordinal), "cut after a whole character");

            // An empty product, game description or server name is ignored, as the real client
            // ignores it; the rest take an empty string, and a null is one.
            session.SetProduct("svencoop");
            session.SetProduct(string.Empty);
            session.SetGameDescription(string.Empty);
            session.SetServerName(null);
            session.SetServerName(string.Empty);
            session.SetModDir(null);
            session.SetMapName(string.Empty);
            HeartbeatStatus kept = session.CaptureHeartbeat();
            Check.Equal("svencoop", kept.Product, "an empty product leaves the product");
            Check.Equal(cut.GameDescription, kept.GameDescription, "an empty game description leaves the game description");
            Check.Equal(name, kept.ServerName, "an empty server name leaves the server name");
            Check.Equal(string.Empty, kept.GameDirectory, "a null mod directory is an empty one");
            Check.Equal(string.Empty, kept.Map, "an empty map name is an empty one");

            // The counts: a negative maximum is none, a bot count is what it says.
            session.SetMaxPlayerCount(-5);
            Check.Equal(0, session.CaptureHeartbeat().MaxPlayers, "a negative max player count");
            session.SetMaxPlayerCount(32);
            session.SetBotPlayerCount(4);
            Check.Equal(32, session.CaptureHeartbeat().MaxPlayers, "the max player count");
            Check.Equal(4, session.CaptureHeartbeat().BotCount, "the bot count");

            // The revision: every burst of changes bumps it once, a value set to what it already
            // was is no change, and what a heartbeat reported starts the next burst.
            long now = 1_700_000_000_000L;
            session.Clock = () => now;
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, "DE");
            Check.True(session.TakeHeartbeatRequest(), "the heartbeat that reports all of the above");
            uint revision = session.CaptureHeartbeat().Revision;
            session.SetMapName("crossfire");
            session.SetMapName("de_dust2");
            session.SetBotPlayerCount(9);
            session.SetPasswordProtected(true);
            Check.Equal(revision + 1, session.CaptureHeartbeat().Revision, "a burst of changes is one revision");
            session.SetMapName("de_dust2");
            session.SetBotPlayerCount(9);
            session.SetPasswordProtected(true);
            Check.Equal(revision + 1, session.CaptureHeartbeat().Revision, "and setting the same values again is no change");
            now += 9_999;
            Check.False(session.TakeHeartbeatRequest(), "the burst is not reported before ten seconds");
            now++;
            Check.True(session.TakeHeartbeatRequest(), "the burst is reported ten seconds after it began");
            session.SetMapName("crossfire");
            Check.Equal(revision + 2, session.CaptureHeartbeat().Revision, "a change after that is the next burst");

            // Players are in every heartbeat as it goes out; they do not bring one forward.
            ulong bot = session.CreateUnauthenticatedUserConnection();
            session.SendUserDisconnect(bot);
            Check.Equal(revision + 2, session.CaptureHeartbeat().Revision, "a bot coming and going is no change");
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
