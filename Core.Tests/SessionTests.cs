using SteamKit2;
using System.Buffers.Binary;
using System.Text;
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
        int user = Runtime.CreateLocalUser(out int pipe, 3);
        Check.True(user > 0, "CreateLocalUser returns a positive user handle");
        Check.Equal(user, pipe, "the pipe handed out matches the session handle");
        try
        {
            GameServerSession session = Runtime.GameServer ?? throw new Exception("no session");
            session.SetAdvertiseServerActive(true);
            body(session);
        }
        finally
        {
            Runtime.ReleaseUser(pipe, user);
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
            (int id, byte[] payload)? offlineVerdict = ConnectTests.Next(session);
            Check.True(offlineVerdict != null, "offline BeginAuthSession posts ValidateAuthTicketResponse_t");
            Check.Equal(143, offlineVerdict!.Value.id, "ValidateAuthTicketResponse_t id");
            Check.Bytes(
                [.. BitConverter.GetBytes(Player), .. BitConverter.GetBytes((int)EAuthSessionResponse.UserNotConnectedToSteam), .. new byte[8]],
                offlineVerdict.Value.payload,
                "offline BeginAuthSession carries UserNotConnectedToSteam");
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

            const string Cjk = "名字名字名字名字名字名字名字名字名字名字名字名字名字名字";
            session.SetServerName(Cjk);
            string name = session.CaptureHeartbeat().ServerName;
            Check.Equal(21, name.Length, "21 of 30 characters of a CJK name fit in 63 bytes");
            Check.True(Cjk.StartsWith(name, StringComparison.Ordinal), "cut after a whole character");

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

            // The counts: negative max and bot counts are clamped to zero so heartbeats never wrap to uint.MaxValue.
            session.SetMaxPlayerCount(-5);
            session.SetBotPlayerCount(-3);
            Check.Equal(0, session.CaptureHeartbeat().MaxPlayers, "a negative max player count");
            Check.Equal(0, session.CaptureHeartbeat().BotCount, "a negative bot count is clamped to zero");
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

    /// <summary>
    /// Server browser queries, as the real client's dispatcher takes them: nothing for a server
    /// the engine does not advertise or that has no name, nothing shorter than nine bytes, and
    /// a reply only to a request that echoes the challenge of its sender - loopback excepted.
    /// </summary>
    public static void Queries()
    {
        byte[] players = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', 0, 0, 0, 0];
        byte[] rules = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'V', 0, 0, 0, 0];
        byte[] info = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. ServerQuery.InfoRequest, 0, 0, 0, 0, 0];
        const uint Local = 0x7F000001;

        WithSession(session =>
        {
            session.SetServerName("Tiny");
            session.SetKeyValue("coop", "0");

            // A2S_PLAYER without a challenge is answered with one.
            Check.True(session.HandleIncomingPacket(players, Sender, SenderPort), "a request without a challenge is answered with one");
            byte[] challengeReply = Next(session);
            Check.Equal(9, challengeReply.Length, "the challenge reply is nine bytes");
            Check.Equal((byte)'A', challengeReply[4], "and an S2A_CHALLENGE");
            uint challenge = BinaryPrimitives.ReadUInt32LittleEndian(challengeReply.AsSpan(5));
            Check.True(challenge != ServerQuery.NoChallenge, "the challenge is never the 'none' marker");

            // A wrong challenge gets the right one back, and nothing else.
            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', 1, 2, 3, 4], Sender, SenderPort), "a wrong challenge is answered too");
            Check.Bytes(challengeReply, Next(session), "with the challenge it should echo");

            byte[] echo = challengeReply.AsSpan(5).ToArray();
            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', .. echo], Sender, SenderPort), "the challenge is accepted");
            Check.Equal((byte)'D', Next(session)[4], "and the players follow");

            // Another sender echoing the first one's challenge gets one of its own: a challenge is
            // keyed on the sender.
            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', .. echo], Sender + 1, SenderPort), "another sender is answered");
            byte[] other = Next(session, Sender + 1);
            Check.Equal(9, other.Length, "with a challenge");
            Check.Equal((byte)'A', other[4], "with a challenge");
            Check.True(BinaryPrimitives.ReadUInt32LittleEndian(other.AsSpan(5)) != challenge, "of its own, not this one");

            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'V', .. echo], Sender, SenderPort), "the same challenge serves A2S_RULES");
            Check.Equal((byte)'E', Next(session)[4], "and the rules follow");

            // A2S_INFO goes the same way: the challenge first, as the protocol has it, then the reply.
            Check.True(session.HandleIncomingPacket(info, Sender, SenderPort), "A2S_INFO without the challenge");
            Check.Bytes(challengeReply, Next(session), "gets it");
            Check.True(session.HandleIncomingPacket([.. info[..^4], .. echo], Sender, SenderPort), "A2S_INFO with it");
            byte[] whole = Next(session);
            Check.Equal((byte)'I', whole[4], "is answered");
            Check.Equal(34, whole.Length, "name, keywords and game ID");
            Check.Equal((byte)0x21, whole[24], "the extra-data flags: keywords, game ID");

            // Behind the challenge may come a word whose low bit says a revision follows. A request
            // that names one is not told the game ID again; one with the word alone is.
            Check.True(session.HandleIncomingPacket([.. info[..^4], .. echo, 1, 0, 0, 0, 9, 0, 0, 0], Sender, SenderPort), "A2S_INFO with a revision");
            byte[] delta = Next(session);
            Check.Equal(26, delta.Length, "name and keywords");
            Check.Equal((byte)0x20, delta[24], "the extra-data flags: keywords");
            Check.True(session.HandleIncomingPacket([.. info[..^4], .. echo, 2, 0, 0, 0], Sender, SenderPort), "A2S_INFO with the word alone");
            Check.Equal((byte)0x21, Next(session)[24], "and the game ID again");

            // The key is matched without regard to case.
            Check.True(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. Encoding.UTF8.GetBytes("source engine query"), 0, 0, 0, 0, 0], Sender, SenderPort), "the key in lower case");
            Check.Equal((byte)'A', Next(session)[4], "is a query");

            // A2S_INFO padded beyond 999 bytes (e.g. 1200 bytes) skips the challenge handshake and
            // must not be rejected by the smaller connect-blob size cap.
            byte[] paddedInfo = new byte[1200];
            info.CopyTo(paddedInfo, 0);
            Check.True(session.HandleIncomingPacket(paddedInfo, Sender, SenderPort), "1200-byte padded A2S_INFO is accepted");
            Check.Equal((byte)'I', Next(session)[4], "padded A2S_INFO is answered outright without challenge");

            // Loopback needs no challenge.
            Check.True(session.HandleIncomingPacket(players, Local, SenderPort), "A2S_PLAYER from loopback");
            Check.Equal((byte)'D', Next(session, Local)[4], "is answered outright");
            Check.True(session.HandleIncomingPacket(info, Local, SenderPort), "A2S_INFO from loopback");
            Check.Equal((byte)'I', Next(session, Local)[4], "is answered outright");

            // Per-IP rate limiting blocks rapid repeats from one remote sender while allowing
            // other senders and loopback through.
            long rateNow = 2_000_000L;
            session.Clock = () => rateNow;
            session.RateLimitMilliseconds = 200;
            Check.True(session.HandleIncomingPacket(info, Sender, SenderPort), "first query under rate limit accepted");
            _ = Next(session);
            Check.False(session.HandleIncomingPacket(info, Sender, SenderPort), "immediate repeat from same IP rate-limited");
            Check.True(session.HandleIncomingPacket(info, Sender + 1, SenderPort), "distinct IP still answered under rate limit");
            _ = Next(session, Sender + 1);
            Check.True(session.HandleIncomingPacket(info, Local, SenderPort), "loopback bypasses rate limit");
            _ = Next(session, Local);
            rateNow += 200;
            Check.True(session.HandleIncomingPacket(info, Sender, SenderPort), "sender accepted again after 200ms");
            _ = Next(session);
            session.RateLimitMilliseconds = 0;

            // What is not a query.
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF], Sender, SenderPort), "four bytes");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', 0, 0, 0], Sender, SenderPort), "eight bytes: shorter than the real client's dispatcher looks at");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFE, .. players.AsSpan(4)], Sender, SenderPort), "no connectionless header");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'W', 0, 0, 0, 0], Sender, SenderPort), "an unknown query");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. ServerQuery.InfoRequest, (byte)'s', 0, 0, 0, 0], Sender, SenderPort), "no NUL behind the key");
            Check.False(session.HandleIncomingPacket([0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. Encoding.UTF8.GetBytes("Source Engine Querx"), 0, 0, 0, 0, 0], Sender, SenderPort), "another key");
            Check.Equal(0, session.QueuedPackets, "and nothing was queued for any of them");
        });

        // A server the engine does not advertise answers nothing, not even with a challenge.
        WithSession(session =>
        {
            session.SetServerName("Tiny");
            session.SetAdvertiseServerActive(false);
            Check.False(session.HandleIncomingPacket(players, Sender, SenderPort), "nothing for a server that is not advertised");
            Check.False(session.HandleIncomingPacket(info, Local, SenderPort), "not on loopback either");
            Check.Equal(0, session.QueuedPackets, "and nothing is queued");
        });

        // Nor one without a name: the heartbeat wants one, and so does the real client's dispatcher.
        WithSession(session =>
        {
            Check.False(session.HandleIncomingPacket(players, Sender, SenderPort), "nothing for a server without a name");
            Check.False(session.HandleIncomingPacket(info, Local, SenderPort), "not on loopback either");
            Check.Equal(0, session.QueuedPackets, "and nothing is queued");
        });
    }

    private static byte[] Next(GameServerSession session, uint sender = Sender)
    {
        byte[] buffer = new byte[2048];
        int length = session.GetNextOutgoingPacket(buffer, out uint ip, out ushort port);
        Check.True(length > 0, "a packet is queued");
        Check.Equal(sender, ip, "addressed to the sender");
        Check.Equal(SenderPort, port, "on the sender's port");
        return buffer[..length];
    }
}
