using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Steam;

/// <summary>
/// The server-browser query responder of the session: A2S_INFO, A2S_PLAYER and A2S_RULES in, the
/// replies the engine sends out queued for GetNextOutgoingPacket. Which query is answered, and
/// the challenge handshake, are the real client's; the replies
/// themselves are built by <see cref="ServerQuery"/>; the session state they describe is copied
/// out under <c>sync</c>.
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

    /// <summary>
    /// How long the secret behind the challenges stays the same; a request is accepted in the
    /// slice its challenge was issued in and the next, as the real client still takes the secret
    /// before the current one.
    /// </summary>
    private const long ChallengeLifetimeMilliseconds = BuildConstants.A2SChallengeSeconds * 1000L;

    private static readonly bool s_a2sAlways = Runtime.GetEnv("TINYSTEAM_A2S_ALWAYS") != null;
    private static readonly bool s_a2sLegacy = Runtime.GetEnv("TINYSTEAM_A2S_LEGACY") != null;

    /// <summary>
    /// The real client's own switch, STEAM_GAMESERVER_A2S_INFO_STRICT_LEGACY_PROTOCOL: set, an
    /// A2S_INFO is answered outright, without the challenge the protocol asks for first, and the
    /// heartbeat (<see cref="Network.SteamBackend.DescribeHeartbeat"/>) carries no revision.
    /// </summary>
    internal static readonly bool StrictLegacyProtocol = Runtime.GetEnvInt("STEAM_GAMESERVER_A2S_INFO_STRICT_LEGACY_PROTOCOL", 0) != 0;

    /// <summary>
    /// Per-IP query spacing in milliseconds: TINYSTEAM_A2S_RATE_LIMIT_MS (0..60000), or 200ms when
    /// Valve's STEAM_GAMESERVER_RATE_LIMIT_200MS is non-zero; 0 disables per-IP rate limiting.
    /// </summary>
    private static readonly int s_defaultRateLimitMilliseconds = ResolveDefaultRateLimitMilliseconds();

    private static int ResolveDefaultRateLimitMilliseconds()
    {
        if (Runtime.GetEnv("TINYSTEAM_A2S_RATE_LIMIT_MS") != null)
        {
            return Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_A2S_RATE_LIMIT_MS", 0), 0, 60_000);
        }

        return Runtime.GetEnvInt("STEAM_GAMESERVER_RATE_LIMIT_200MS", 0) != 0 ? 200 : 0;
    }

    /// <summary>
    /// The least the real client's dispatcher looks at: the connectionless header, a type byte
    /// and a challenge. Anything shorter is not a query.
    /// </summary>
    private const int MinQueryBytes = 9;

    /// <summary>The queued server-browser replies.</summary>
    private readonly Lock _outgoingLock = new();

    private readonly Queue<(byte[] Data, uint Ip, ushort Port)> _outgoing = new();

    /// <summary>What A2S challenges are made of: nobody but this process can compute one for a sender.</summary>
    private readonly A2SChallengeGuard _challenges = new(ChallengeLifetimeMilliseconds);

    /// <summary>Bounded per-IP rate limiter protecting the outgoing reply queue from single-source floods.</summary>
    private readonly A2SRateLimiter _rateLimiter = new();

    /// <summary>Per-IP minimum spacing between accepted queries in milliseconds; 0 disables rate limiting.</summary>
    internal int RateLimitMilliseconds { get; set; } = s_defaultRateLimitMilliseconds;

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
        // The connectionless header, and the least the real client looks at. Byte by byte: a "\xFF"
        // in a C# string is U+00FF, which as a UTF-8 literal comes out as two bytes.
        if (data.Length < MinQueryBytes || data.Length > MaxIncomingPacketBytes
            || data[0] != 0xFF || data[1] != 0xFF || data[2] != 0xFF || data[3] != 0xFF)
        {
            return false;
        }

        // The real client answers nothing unless the engine advertises the server and it has a name.
        if (!AnsweringQueries || !HasServerName())
        {
            return false;
        }

        // A cheap early-out for a flooded queue; EnqueueReply enforces the bound again.
        if (QueueIsFull())
        {
            return false;
        }

        // Optional per-IP spacing (STEAM_GAMESERVER_RATE_LIMIT_200MS / TINYSTEAM_A2S_RATE_LIMIT_MS)
        // keeps a single sender from saturating the shared reply queue.
        int rateLimit = RateLimitMilliseconds;
        if (rateLimit > 0 && !_rateLimiter.Allow(srcIp, NowMilliseconds, rateLimit))
        {
            return false;
        }

        Packet request = new(data, srcIp, srcPort);
        switch (request.Data[4])
        {
            case ServerQuery.A2S_INFO:
                {
                    // The key and its NUL, case-insensitively; then the challenge.
                    ReadOnlySpan<byte> payload = request.Data[5..];
                    int keyLength = ServerQuery.InfoRequest.Length;
                    if (payload.Length <= keyLength || payload[keyLength] != 0 || !IsInfoRequest(payload[..keyLength]))
                    {
                        return false;
                    }

                    payload = payload[(keyLength + 1)..];
                    uint offered = ChallengeOf(payload);
                    bool outright = data.Length - 4 > 999 || StrictLegacyProtocol;
                    if (!outright && !CheckChallenge(in request, offered))
                    {
                        // Answered with the challenge instead.
                        return true;
                    }

                    // What the request carries behind its challenge: a word whose low bit says a
                    // revision follows. The real client leaves out what that revision already
                    // knows - the server's SteamID and game ID among it - and a request by the
                    // protocol carries the challenge and nothing else.
                    ReadOnlySpan<byte> rest = payload.Length > 4 ? payload[4..] : default;
                    uint behind = (ChallengeOf(rest) & 1) != 0 ? ChallengeOf(rest[4..]) : 0;

                    ServerQuery.Info info;
                    lock (_sync)
                    {
                        info = CaptureInfo(includeAddress: s_a2sLegacy);
                    }

                    EnqueueReply(ServerQuery.InfoReply(in info, s_a2sLegacy, identity: behind == 0), srcIp, srcPort);
                    return true;
                }

            case ServerQuery.A2S_PLAYER:
            case ServerQuery.A2S_RULES:
                {
                    if (!CheckChallenge(in request, ChallengeOf(request.Data[5..])))
                    {
                        // Answered with the challenge instead.
                        return true;
                    }

                    if (request.Data[4] == ServerQuery.A2S_PLAYER)
                    {
                        ServerQuery.Player[] list;
                        lock (_sync)
                        {
                            list = CapturePlayers();
                        }

                        EnqueueReply(ServerQuery.PlayerReply(list), srcIp, srcPort);
                    }
                    else
                    {
                        (string Name, string Value)[] rules;
                        lock (_sync)
                        {
                            // A copy: the span RuleReply takes must not outlive the lock.
                            rules = CaptureRules();
                        }

                        // No rules, nothing to reply: as the real client keeps quiet.
                        if (ServerQuery.RuleReply(rules) is byte[] packet)
                        {
                            EnqueueReply(packet, srcIp, srcPort);
                        }
                    }

                    return true;
                }

            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a server browser query is answered at all. Two volatile fields, so no lock: the
    /// state a reply describes is still taken under <c>sync</c>, which is where consistency matters.
    /// </summary>
    private bool AnsweringQueries => !_disposed && (_advertiseActive || s_a2sAlways);

    private bool HasServerName()
    {
        lock (_sync)
        {
            return _serverName.Length != 0;
        }
    }

    /// <summary>
    /// The challenge a request carries after its first five bytes, as the real client reads it:
    /// nothing left to read is none.
    /// </summary>
    private static uint ChallengeOf(ReadOnlySpan<byte> bytes)
    {
        return bytes.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
    }

    private static bool IsInfoRequest(ReadOnlySpan<byte> key)
    {
        // "Source Engine Query" without regard to case, SIMD-accelerated on ASCII bytes.
        return Ascii.EqualsIgnoreCase(key, ServerQuery.InfoRequest);
    }

    public int GetNextOutgoingPacket(Span<byte> buffer, out uint ip, out ushort port)
    {
        ip = 0;
        port = 0;
        if (buffer.IsEmpty)
        {
            return 0;
        }

        (byte[] Data, uint Ip, ushort Port) packet;
        lock (_outgoingLock)
        {
            if (!_outgoing.TryDequeue(out packet))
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

    /// <summary>
    /// Whether a request echoes the challenge of its sender. A sender on loopback needs none.
    /// The challenge is keyed on a secret that changes every <see cref="ChallengeLifetimeMilliseconds"/>
    /// - the one before it still counts, for a sender that got its challenge just before a change -
    /// and a request that echoes neither gets the current one back (S2A_CHALLENGE) and no reply
    /// to its query, as the real client's does. The handshake is what keeps a nine-byte query from
    /// turning into a kilobyte reply for a forged source address.
    /// Needs nothing from the session - the key is fixed for the life of the process - so the HMAC
    /// runs without a lock.
    /// </summary>
    private bool CheckChallenge(in Packet request, uint offered)
    {
        if (_challenges.Verify(request.Ip, request.Port, offered, NowMilliseconds, out uint current))
        {
            return true;
        }

        EnqueueReply(ServerQuery.ChallengeReply(current), request.Ip, request.Port);
        return false;
    }

    /// <summary>Queues a reply for GetNextOutgoingPacket. This bound is the authoritative one.</summary>
    private void EnqueueReply(byte[] packet, uint ip, ushort port)
    {
        lock (_outgoingLock)
        {
            if (_outgoing.Count < MaxQueuedPackets)
            {
                _outgoing.Enqueue((packet, ip, port));
            }
        }
    }

    private bool QueueIsFull()
    {
        lock (_outgoingLock)
        {
            return _outgoing.Count >= MaxQueuedPackets;
        }
    }

    /// <summary>How many replies wait for the engine. The checks watch the bound with it: the
    /// early-out and the enqueue are two separate critical sections, and every enqueue re-checks
    /// the bound under <see cref="_outgoingLock"/>, so the queue cannot grow past it.</summary>
    internal int QueuedPackets
    {
        get
        {
            lock (_outgoingLock)
            {
                return _outgoing.Count;
            }
        }
    }

    /// <summary>What an A2S_INFO reply describes. Requires <see cref="_sync"/> to be held.</summary>
    private ServerQuery.Info CaptureInfo(bool includeAddress)
    {
        return new ServerQuery.Info
        {
            Address = includeAddress ? $"{(_gameIp == 0 ? _publicIP : _gameIp).ToIPv4String()}:{_gamePort}" : string.Empty,
            Name = _serverName,
            Map = _mapName,
            Folder = _modDir,
            Game = _gameDescription,
            AppId = _appId,
            Players = _players.Count,
            MaxPlayers = _maxPlayers,
            Bots = _botPlayers,
            Dedicated = _dedicated,
            Passworded = _passwordProtected,
            Secure = _secure,
            Tags = _gameTags,
            SpectatorName = _spectatorServerName,
            GamePort = _gamePort,
            SpectatorPort = _spectatorPort,
            SteamId = _steamID,
        };
    }

    /// <summary>A copy of the player list an A2S_PLAYER reply describes. Requires <see cref="_sync"/>.</summary>
    private ServerQuery.Player[] CapturePlayers()
    {
        long now = Stopwatch.GetTimestamp();
        ServerQuery.Player[] list = new ServerQuery.Player[_players.Count];
        int i = 0;
        foreach (Player player in _players.Values)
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
