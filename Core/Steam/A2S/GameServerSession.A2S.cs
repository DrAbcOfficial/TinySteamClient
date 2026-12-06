using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Steam;

/// <summary>
/// The server-browser query responder of the session: A2S_INFO, A2S_PLAYER and A2S_RULES in, the
/// replies the engine sends out queued for GetNextOutgoingPacket. The replies themselves are built
/// by <see cref="ServerQuery"/>; the session state they describe is copied out under <c>sync</c>.
/// </summary>
/// <remarks>
/// <c>outgoingLock</c> is the third of the session's three locks and lives here with the queue it
/// guards. Like the other two it is never held while another is, and never across I/O, a log line,
/// a callback or a call into SteamKit: a reply is built once <c>sync</c> is gone and queued under
/// <c>outgoingLock</c> alone.
/// </remarks>
internal sealed partial class GameServerSession
{
    /// <summary>How many server-browser replies may wait for the engine; a flood beyond that is dropped.</summary>
    internal const int MaxQueuedPackets = BuildConstants.A2SMaxQueuedPackets;

    /// <summary>How long an A2S challenge stays valid; a request is accepted in the slice it was issued in and the next.</summary>
    private const long ChallengeLifetimeMilliseconds = BuildConstants.A2SChallengeSeconds * 1000L;

    private static readonly bool s_a2sAlways = Runtime.GetEnv("TINYSTEAM_A2S_ALWAYS") != null;
    private static readonly bool s_a2sLegacy = Runtime.GetEnv("TINYSTEAM_A2S_LEGACY") != null;
    private static readonly bool s_a2sChallenge = Runtime.GetEnv("TINYSTEAM_A2S_CHALLENGE") != null;
    private static readonly byte s_protocol = (byte)Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_PROTOCOL", 48), 0, 255);

    /// <summary>The queued server-browser replies.</summary>
    private readonly Lock outgoingLock = new();

    private readonly Queue<(byte[] Data, uint Ip, ushort Port)> outgoing = new();

    /// <summary>What A2S challenges are made of: nobody but this process can compute one for a sender.</summary>
    private readonly byte[] challengeKey = RandomNumberGenerator.GetBytes(32);

    // ---------------------------------------------------------------------------------------
    // Server browser queries
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// A server browser query. Any reply is queued for GetNextOutgoingPacket, addressed to the
    /// sender exactly as the engine named it: srcIp in host order, srcPort as handed over.
    /// </summary>
    /// <remarks>
    /// The state a reply describes is copied out under <c>sync</c>; the reply itself is built once
    /// that lock is gone and queued under <c>outgoingLock</c>. A burst of queries therefore holds up
    /// neither the heartbeat, nor the setters, nor SteamKit's connection thread - and the two locks
    /// are never held at the same time.
    /// </remarks>
    public bool HandleIncomingPacket(ReadOnlySpan<byte> data, uint srcIp, ushort srcPort)
    {
        // The connectionless header. Byte by byte: a "\xFF" in a C# string is U+00FF, which as a
        // UTF-8 literal comes out as two bytes.
        if (data.Length < 5 || data.Length > MaxBlobBytes || data[0] != 0xFF || data[1] != 0xFF || data[2] != 0xFF || data[3] != 0xFF)
        {
            return false;
        }

        // A cheap early-out for a flooded queue; EnqueueReply enforces the bound again.
        if (QueueIsFull())
        {
            return false;
        }

        Packet request = new(data, srcIp, srcPort);
        byte type = request.Data[4];
        switch (type)
        {
            case ServerQuery.A2S_INFO:
                {
                    // A bare 'T' is the pre-Source request; the real client ignores it. Whatever
                    // follows the key (its null terminator, a challenge) does not matter: like the
                    // real client, every query is answered outright.
                    ReadOnlySpan<byte> payload = request.Data[5..];
                    if (payload.Length < ServerQuery.InfoRequest.Length
                        || !payload[..ServerQuery.InfoRequest.Length].SequenceEqual(ServerQuery.InfoRequest))
                    {
                        return false;
                    }

                    ServerQuery.Info info;
                    lock (sync)
                    {
                        if (!AnsweringQueries)
                        {
                            return false;
                        }

                        info = CaptureInfo();
                    }

                    EnqueueReply(ServerQuery.InfoReply(in info, s_a2sLegacy), srcIp, srcPort);
                    return true;
                }

            case ServerQuery.A2S_PLAYER:
            case ServerQuery.A2S_RULES:
                if (!AnsweringQueries)
                {
                    return false;
                }

                if (s_a2sChallenge)
                {
                    // Ahead of the copy: a request that has to be refused must not cost one.
                    switch (CheckChallenge(in request))
                    {
                        case Challenge.Issued:
                            return true;
                        case Challenge.Refused:
                            return false;
                    }
                }

                if (type == ServerQuery.A2S_PLAYER)
                {
                    ServerQuery.Player[] list;
                    lock (sync)
                    {
                        if (!AnsweringQueries)
                        {
                            return false;
                        }

                        list = CapturePlayers();
                    }

                    EnqueueReply(ServerQuery.PlayerReply(list), srcIp, srcPort);
                }
                else
                {
                    (string Name, string Value)[] rules;
                    lock (sync)
                    {
                        if (!AnsweringQueries)
                        {
                            return false;
                        }

                        // A copy: the span RuleReplies takes must not outlive the lock.
                        rules = keyValues.ToArray();
                    }

                    foreach (byte[] packet in ServerQuery.RuleReplies(rules))
                    {
                        EnqueueReply(packet, srcIp, srcPort);
                    }
                }

                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a server browser query is answered at all. Two volatile fields, so no lock: the
    /// state a reply describes is still taken under <c>sync</c>, which is where consistency matters.
    /// </summary>
    private bool AnsweringQueries => !disposed && (advertiseActive || s_a2sAlways);

    public int GetNextOutgoingPacket(Span<byte> buffer, out uint ip, out ushort port)
    {
        ip = 0;
        port = 0;
        if (buffer.IsEmpty)
        {
            return 0;
        }

        (byte[] Data, uint Ip, ushort Port) packet;
        lock (outgoingLock)
        {
            if (!outgoing.TryDequeue(out packet))
            {
                return 0;
            }
        }

        // Outside the lock: a reply cut short is not a reply: drop it rather than send a malformed
        // one. Neither the drop nor the copy into the engine's buffer needs to hold anything.
        if (packet.Data.Length > buffer.Length)
        {
            Runtime.Log($"outgoing packet of {packet.Data.Length} bytes dropped, the engine offers {buffer.Length}");
            return 0;
        }

        packet.Data.CopyTo(buffer);
        ip = packet.Ip;
        port = packet.Port;
        return packet.Data.Length;
    }

    private readonly ref struct Packet(ReadOnlySpan<byte> data, uint ip, ushort port)
    {
        public readonly ReadOnlySpan<byte> Data = data;
        public readonly uint Ip = ip;
        public readonly ushort Port = port;
    }

    private enum Challenge
    {
        /// <summary>The request echoes a challenge of this sender: it gets its reply.</summary>
        Accepted,

        /// <summary>The request has no challenge yet: it was answered with one.</summary>
        Issued,

        /// <summary>The request carries a challenge that is not this sender's: it gets nothing.</summary>
        Refused,
    }

    /// <summary>
    /// With TINYSTEAM_A2S_CHALLENGE set, A2S_PLAYER and A2S_RULES answer only a request that echoes
    /// the challenge sent for it (S2A_CHALLENGE); a request without one gets the challenge, a
    /// request with a wrong one nothing. The real client does not ask for a challenge. The
    /// handshake is what keeps a nine-byte query from turning into a kilobyte reply for a forged
    /// source address. Needs nothing from the session - the key is fixed for the life of the
    /// process - so the HMAC runs without a lock.
    /// </summary>
    private Challenge CheckChallenge(in Packet request)
    {
        long slice = NowMilliseconds / ChallengeLifetimeMilliseconds;
        uint offered = request.Data.Length >= 9
            ? BinaryPrimitives.ReadUInt32LittleEndian(request.Data[5..])
            : ServerQuery.NoChallenge;

        if (offered == ServerQuery.NoChallenge)
        {
            EnqueueReply(ServerQuery.ChallengeReply(ChallengeFor(request.Ip, request.Port, slice)), request.Ip, request.Port);
            return Challenge.Issued;
        }

        // The slice may have rolled over since the challenge was handed out.
        return SameChallenge(offered, ChallengeFor(request.Ip, request.Port, slice))
            || SameChallenge(offered, ChallengeFor(request.Ip, request.Port, slice - 1))
            ? Challenge.Accepted
            : Challenge.Refused;
    }

    /// <summary>The challenge of a sender in a time slice: it takes the key of this process to compute it.</summary>
    private uint ChallengeFor(uint ip, ushort port, long slice)
    {
        Span<byte> input = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(input, ip);
        BinaryPrimitives.WriteUInt16LittleEndian(input[4..], port);
        BinaryPrimitives.WriteInt64LittleEndian(input[8..], slice);

        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(challengeKey, input, hash);
        uint challenge = BinaryPrimitives.ReadUInt32LittleEndian(hash);

        // 0xFFFFFFFF is the protocol's "no challenge yet", and never one that is handed out.
        return challenge == ServerQuery.NoChallenge ? challenge - 1 : challenge;
    }

    private static bool SameChallenge(uint offered, uint expected)
    {
        Span<byte> left = stackalloc byte[4];
        Span<byte> right = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(left, offered);
        BinaryPrimitives.WriteUInt32LittleEndian(right, expected);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    /// <summary>Queues a reply for GetNextOutgoingPacket. This bound is the authoritative one.</summary>
    private void EnqueueReply(byte[] packet, uint ip, ushort port)
    {
        lock (outgoingLock)
        {
            if (outgoing.Count < MaxQueuedPackets)
            {
                outgoing.Enqueue((packet, ip, port));
            }
        }
    }

    private bool QueueIsFull()
    {
        lock (outgoingLock)
        {
            return outgoing.Count >= MaxQueuedPackets;
        }
    }

    /// <summary>How many replies wait for the engine. The checks watch the bound with it: the
    /// early-out and the enqueue are two separate critical sections, and every enqueue re-checks
    /// the bound under <see cref="outgoingLock"/>, so the queue cannot grow past it.</summary>
    internal int QueuedPackets
    {
        get
        {
            lock (outgoingLock)
            {
                return outgoing.Count;
            }
        }
    }

    /// <summary>What an A2S_INFO reply describes. Requires <see cref="sync"/> to be held.</summary>
    private ServerQuery.Info CaptureInfo()
    {
        return new ServerQuery.Info
        {
            Protocol = s_protocol,
            Address = $"{FormatAddress(gameIp == 0 ? publicIP : gameIp)}:{gamePort}",
            Name = serverName,
            Map = mapName,
            Folder = modDir,
            Game = gameDescription,
            AppId = appId,
            Players = players.Count,
            MaxPlayers = maxPlayers,
            Bots = botPlayers,
            Dedicated = dedicated,
            Passworded = passwordProtected,
            Secure = secure,
            Version = version,
            Tags = gameTags,
            SpectatorName = spectatorServerName,
            GamePort = gamePort,
            SpectatorPort = spectatorPort,
            SteamId = steamID,
        };
    }

    /// <summary>A copy of the player list an A2S_PLAYER reply describes. Requires <see cref="sync"/>.</summary>
    private ServerQuery.Player[] CapturePlayers()
    {
        long now = Stopwatch.GetTimestamp();
        ServerQuery.Player[] list = new ServerQuery.Player[players.Count];
        int i = 0;
        foreach (Player player in players.Values)
        {
            list[i++] = new ServerQuery.Player
            {
                Name = player.Name,
                Score = player.Score,
                Duration = (float)((now - player.ConnectedAt) / (double)Stopwatch.Frequency),
            };
        }

        return list;
    }
}
