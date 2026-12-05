using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using TinySteamClient.Native;

namespace TinySteamClient.Steam;

/// <summary>
/// One dedicated server instance: its ISteamGameServer state and the server-browser query responder.
/// The Steam side lives in <see cref="SteamBackend"/> on its own thread and reports back through the
/// methods in GameServerSession.Steam.cs. CoreApi.cs is the only caller of the engine-facing methods.
/// </summary>
/// <remarks>
/// Three locks. None is ever held while another is, and none is ever held across I/O, a log line, a
/// callback or a call into SteamKit:
/// <list type="bullet">
/// <item><description><c>sync</c> guards the server description, the players, the key/values, the
/// ticket and auth-session bookkeeping and the heartbeat schedule. The engine, the pump thread and
/// SteamKit's connection thread all take it, so under it there is field access and copying out the
/// state a reply describes - nothing else. A server-browser reply is built after the lock is gone.</description></item>
/// <item><description><c>outgoingLock</c> guards the queued server-browser replies alone, so that
/// filling or draining that queue never waits for the description.</description></item>
/// <item><description><c>backendLock</c> guards creating and releasing <c>backend</c>: constructing
/// one touches SteamKit, the CM list cache and the log.</description></item>
/// </list>
/// A member whose name ends in nothing in particular may still require <c>sync</c> to be held; the
/// ones that do say so.
/// </remarks>
internal sealed partial class GameServerSession
{
    private const int InitFlagSecure = 0x2;

    /// <summary>How many server-browser replies may wait for the engine; a flood beyond that is dropped.</summary>
    internal const int MaxQueuedPackets = 256;

    private const int StatusSettleMilliseconds = 5000;

    /// <summary>How long a game connect token is remembered after it was used once.</summary>
    private const int TokenMemoryMilliseconds = 30 * 60_000;
    private const int MaxRememberedTokens = 4096;

    /// <summary>How long an A2S challenge stays valid; a request is accepted in the slice it was issued in and the next.</summary>
    private const long ChallengeLifetimeMilliseconds = 30_000;

    /// <summary>Largest blob the engine may hand over in a single call: a connect blob or a server browser query.</summary>
    public const int MaxBlobBytes = 1024;

    /// <summary>Largest ticket handed to BeginAuthSession.</summary>
    public const int MaxTicketBytes = 4096;

    private static readonly bool s_a2sAlways = Runtime.GetEnv("TINYSTEAM_A2S_ALWAYS") != null;
    private static readonly bool s_a2sLegacy = Runtime.GetEnv("TINYSTEAM_A2S_LEGACY") != null;
    private static readonly bool s_a2sChallenge = Runtime.GetEnv("TINYSTEAM_A2S_CHALLENGE") != null;
    private static readonly byte s_protocol = (byte)Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_PROTOCOL", 48), 0, 255);

    /// <summary>The player record behind each SteamID the game told us about.</summary>
    private sealed class Player
    {
        public long ConnectedAt;
        public string Name = string.Empty;
        public int Score;
    }

    public CallbackQueue Callbacks { get; } = new(Runtime.HSteamUser);

    /// <summary>The server description, the players, the key/values, the ticket and auth-session
    /// bookkeeping and the heartbeat schedule. See the remarks on the class for what may happen
    /// under it.</summary>
    private readonly Lock sync = new();

    /// <summary>The queued server-browser replies.</summary>
    private readonly Lock outgoingLock = new();

    /// <summary>Creating and releasing <see cref="backend"/>.</summary>
    private readonly Lock backendLock = new();

    private readonly Dictionary<ulong, Player> players = [];
    private readonly List<(string Name, string Value)> keyValues = [];
    private readonly Queue<(byte[] Data, uint Ip, ushort Port)> outgoing = new();
    private readonly HashSet<(ulong Nonce, ulong SteamId)> usedTokens = [];
    private readonly Queue<((ulong Nonce, ulong SteamId) Token, long UsedAt)> usedTokenOrder = new();

    /// <summary>What A2S challenges are made of: nobody but this process can compute one for a sender.</summary>
    private readonly byte[] challengeKey = RandomNumberGenerator.GetBytes(32);

    private SteamBackend? backend;

    /// <summary>Written under <see cref="sync"/>, read without it by the server-browser path.</summary>
    private volatile bool disposed;

    // Steam session state
    private volatile bool loggedOn;

    /// <summary>Written under <see cref="sync"/>, read without it by <see cref="Secure"/>.</summary>
    private volatile bool secure;
    private bool policyReported;
    private ulong steamID;

    /// <summary>Written under <see cref="sync"/>, read without it by <see cref="PublicIP"/>.</summary>
    private volatile uint publicIP;
    private int heartbeatSeconds;
    private long nextStatusSendAt;
    private long statusDirtySince = -1;

    // Identity and description as the engine reports them
    private uint appId;
    private uint gameIp;
    private ushort gamePort;
    private ushort queryPort;
    private bool dedicated = true;
    private bool secureRequested;
    private string version = "1.0.0.0";
    private string gameDescription = string.Empty;
    private string modDir = string.Empty;
    private string serverName = string.Empty;
    private string mapName = string.Empty;
    private string gameTags = string.Empty;
    private string spectatorServerName = string.Empty;
    private bool passwordProtected;

    /// <summary>Written under <see cref="sync"/>, read without it by the server-browser path.</summary>
    private volatile bool advertiseActive;
    private ushort spectatorPort;
    private int maxPlayers;
    private int botPlayers;
    private uint nextBotAccount;
    private volatile bool restartRequested;

    // ---------------------------------------------------------------------------------------
    // What the engine calls, via the C ABI in CoreApi.cs
    // ---------------------------------------------------------------------------------------

    private static long NowMilliseconds => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    /// <summary>
    /// unIP is in host byte order (192.0.2.10 is 0xC000020A), which is how the engine passes every
    /// address: it hands Steam BigLong() of the raw four bytes, for the server address and for
    /// clients alike. IPv4 values are kept in that order throughout the core.
    /// </summary>
    public bool InitGameServer(uint ip, ushort port, ushort query, uint flags, uint app, string? versionText)
    {
        // Resolving the AppID may read steam_appid.txt, and the log line below writes a file:
        // neither belongs under sync.
        uint resolved = app != 0 ? app : AppIdentity.Current;

        string effectiveVersion;
        lock (sync)
        {
            if (disposed)
            {
                // A released session stays released: no backend is brought back for it.
                return false;
            }

            gameIp = ip;
            gamePort = port;
            queryPort = query;
            secureRequested = (flags & InitFlagSecure) != 0;
            appId = resolved;
            if (versionText is { Length: > 0 })
            {
                version = versionText;
            }

            effectiveVersion = version;
        }

        AppIdentity.Set(resolved);
        Runtime.Log($"InitGameServer: appid={resolved} game={FormatAddress(ip)}:{port} query={(query == 0xFFFF ? "shared" : query)} flags=0x{flags:X} version={effectiveVersion}");

        SteamBackend created;
        lock (backendLock)
        {
            // Constructing a backend touches SteamKit, the CM list cache and the log: under its
            // own lock, never under sync.
            backend ??= new SteamBackend(this, resolved);
            created = backend;
        }

        created.Start();
        return true;
    }

    public void LogOn(string? token)
    {
        if (!string.IsNullOrEmpty(token))
        {
            Runtime.Log("LogOn(token): this core cannot redeem login tokens, logging on anonymously");
        }

        EnsureBackend()?.SetWantLogOn(true);
    }

    public void LogOff()
    {
        lock (sync)
        {
            loggedOn = false;
            steamID = 0;
            secure = false;
        }

        Volatile.Read(ref backend)?.SetWantLogOn(false);
    }

    public bool LoggedOn => loggedOn;

    public bool Secure => secure;

    public ulong SteamId => Volatile.Read(ref steamID);

    /// <summary>Public IPv4 address in host order, as reported by Steam at logon; 0 until then.</summary>
    public uint PublicIP => publicIP;

    public bool RestartRequested => restartRequested;

    public void SetGameDescription(string? text) => SetDescription(ref gameDescription, text);
    public void SetModDir(string? text) => SetDescription(ref modDir, text);
    public void SetServerName(string? text) => SetDescription(ref serverName, text);
    public void SetMapName(string? text) => SetDescription(ref mapName, text);
    public void SetSpectatorServerName(string? text) => SetDescription(ref spectatorServerName, text);
    public void SetGameTags(string? text) => SetDescription(ref gameTags, text);

    public void SetDedicatedServer(bool value)
    {
        lock (sync)
        {
            dedicated = value;
            MarkStatusDirty();
        }
    }

    public void SetMaxPlayerCount(int count)
    {
        lock (sync)
        {
            maxPlayers = count;
            MarkStatusDirty();
        }
    }

    public void SetBotPlayerCount(int count)
    {
        lock (sync)
        {
            botPlayers = count;
            MarkStatusDirty();
        }
    }

    public void SetPasswordProtected(bool value)
    {
        lock (sync)
        {
            passwordProtected = value;
            MarkStatusDirty();
        }
    }

    public void SetSpectatorPort(ushort port)
    {
        lock (sync)
        {
            spectatorPort = port;
        }
    }

    public void ClearAllKeyValues()
    {
        lock (sync)
        {
            keyValues.Clear();
        }
    }

    public void SetKeyValue(string? key, string? value)
    {
        string name = key ?? string.Empty;
        string text = value ?? string.Empty;
        lock (sync)
        {
            for (int i = 0; i < keyValues.Count; i++)
            {
                if (keyValues[i].Name == name)
                {
                    keyValues[i] = (name, text);
                    return;
                }
            }

            keyValues.Add((name, text));
        }
    }

    public void SetAdvertiseServerActive(bool value)
    {
        bool changed;
        lock (sync)
        {
            changed = advertiseActive != value;
            if (changed)
            {
                advertiseActive = value;
                MarkStatusDirty();
            }
        }

        // Outside the lock: a log line is a write to the file.
        if (changed)
        {
            Runtime.Log("SetAdvertiseServerActive(" + value + ")");
        }
    }

    /// <summary>Returns EBeginAuthSessionResult; the verdict arrives as ValidateAuthTicketResponse_t.</summary>
    public int BeginAuthSession(ReadOnlySpan<byte> ticket, ulong steamId)
    {
        if (ticket.IsEmpty || ticket.Length > MaxTicketBytes)
        {
            return EBeginAuthSessionResultInvalidTicket;
        }

        uint app = AppIdentity.Current;
        SteamBackend? target = Volatile.Read(ref backend);

        bool connected;
        lock (sync)
        {
            connected = loggedOn;
            if (connected)
            {
                // A session of this user is still open: only EndAuthSession closes it.
                if (!authSessions.Add(steamId))
                {
                    return EBeginAuthSessionResultDuplicateRequest;
                }

                verdictSubscribers.Add(steamId);
            }
        }

        if (!connected)
        {
            // The SDK has no "not connected" result here; the verdict callback carries it instead
            // (k_EAuthSessionResponseUserNotConnectedToSteam). Queued outside the lock: posting one
            // allocates and takes the callback queue's own lock.
            PostValidateAuthTicket(steamId, 1, 0);
            return EBeginAuthSessionResultOK;
        }

        if (target == null || !target.SubmitRawTicket(steamId, ticket.ToArray(), app))
        {
            // The backend went away between the check above and the hand-over: nobody will ask
            // Steam about this ticket, so the caller gets the verdict a ticket dropped while not
            // logged on gets. The session itself stays the engine's to close, as the SDK has it.
            PostVerdict(steamId, 1, 0); // k_EAuthSessionResponseUserNotConnectedToSteam
        }

        return EBeginAuthSessionResultOK;
    }

    public void EndAuthSession(ulong steamId)
    {
        lock (sync)
        {
            authSessions.Remove(steamId);
            verdictSubscribers.Remove(steamId);
        }
    }

    public bool RequestUserGroupStatus(ulong user, ulong group)
    {
        SteamBackend? target = Volatile.Read(ref backend);
        return target != null && target.RequestGroupStatus(user, group);
    }

    /// <summary>
    /// The GoldSrc / Source connect blob. On success the SteamID is trusted for the connection and
    /// the ticket goes to Steam, whose verdict arrives as GSClientApprove_t or GSClientDeny_t.
    /// </summary>
    public bool SendUserConnectAndAuthenticate(uint clientIp, ReadOnlySpan<byte> blob, out ulong steamId)
    {
        steamId = 0;
        if (blob.IsEmpty || blob.Length > MaxBlobBytes)
        {
            return false;
        }

        if (!LegacyTicket.TryParse(blob, out LegacyTicket ticket, out string error))
        {
            Runtime.Log($"SendUserConnectAndAuthenticate: rejected ({error})");
            return false;
        }

        string? rejection = CheckTicket(ticket);
        if (rejection == null && IsReplayedToken(ticket))
        {
            rejection = "token was already used";
        }

        if (rejection != null)
        {
            Runtime.Log($"SendUserConnectAndAuthenticate: rejected ({rejection}) steamID={ticket.SteamID:X17}");
            return false;
        }

        SteamBackend? target = Volatile.Read(ref backend);
        lock (sync)
        {
            if (disposed)
            {
                return false;
            }

            steamId = ticket.SteamID;
            players[ticket.SteamID] = new Player { ConnectedAt = Stopwatch.GetTimestamp() };
            MarkStatusDirty();
        }

        Runtime.Log($"SendUserConnectAndAuthenticate: steamID={ticket.SteamID:X17} app={ticket.AppId} from {FormatAddress(clientIp)}, handing ticket to Steam");
        if (target == null || !target.SubmitTicket(ticket))
        {
            // The backend went away between the check above and the hand-over. Take the connection
            // back out: nothing would ever disconnect it, and the player count would keep it.
            SendUserDisconnect(ticket.SteamID);
            steamId = 0;
            return false;
        }

        return true;
    }

    /// <summary>Same shape the real client hands out: universe Public, AnonGameServer, instance 1, sequential account.</summary>
    public ulong CreateUnauthenticatedUserConnection()
    {
        lock (sync)
        {
            ulong steamId = (1ul << 56) | (4ul << 52) | (1ul << 32) | nextBotAccount++;
            players[steamId] = new Player { ConnectedAt = Stopwatch.GetTimestamp() };
            MarkStatusDirty();
            return steamId;
        }
    }

    public void SendUserDisconnect(ulong steamId)
    {
        lock (sync)
        {
            if (players.Remove(steamId))
            {
                MarkStatusDirty();
            }
        }
    }

    public bool UpdateUserData(ulong steamId, string? name, uint score)
    {
        string value = name ?? string.Empty;
        lock (sync)
        {
            if (!players.TryGetValue(steamId, out Player? player))
            {
                return false;
            }

            player.Name = value;
            player.Score = unchecked((int)score);
            return true;
        }
    }

    public void ForceMasterServerHeartbeat()
    {
        lock (sync)
        {
            nextStatusSendAt = 0;
        }
    }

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

    // ---------------------------------------------------------------------------------------
    // Internals shared with GameServerSession.Steam.cs
    // ---------------------------------------------------------------------------------------

    private SteamBackend? EnsureBackend()
    {
        uint app;
        lock (sync)
        {
            if (disposed)
            {
                // A released session stays released: no backend is brought back for it.
                return null;
            }

            app = appId;
        }

        SteamBackend? target;
        lock (backendLock)
        {
            // Constructing a backend touches SteamKit, the CM list cache and the log: under its own
            // lock, never under sync.
            backend ??= new SteamBackend(this, app);
            target = backend;
        }

        target?.Start();
        return target;
    }

    /// <summary>
    /// Sets one description field and marks the status dirty when it changed. Takes
    /// <see cref="sync"/> itself, so that the six engine setters cannot forget to: a setter that
    /// wrote the field without it would race the snapshot a server browser reply is built from.
    /// </summary>
    private void SetDescription(ref string field, string? text)
    {
        string value = text ?? string.Empty;
        lock (sync)
        {
            if (field != value)
            {
                field = value;
                MarkStatusDirty();
            }
        }
    }

    /// <summary>Requires <see cref="sync"/>: the first change of a burst is what starts the settle time.</summary>
    private void MarkStatusDirty()
    {
        if (statusDirtySince < 0)
        {
            statusDirtySince = NowMilliseconds;
        }
    }

    private static string FormatAddress(uint ip)
    {
        return ip == 0 ? "0.0.0.0" : $"{ip >> 24}.{(ip >> 16) & 0xFF}.{(ip >> 8) & 0xFF}.{ip & 0xFF}";
    }

    /// <summary>The checks the real client makes before it even talks to Steam.</summary>
    private string? CheckTicket(LegacyTicket ticket)
    {
        uint app = AppIdentity.Current;
        if (ticket.AppId != app)
        {
            return $"ticket is for app {ticket.AppId}, server runs {app}";
        }

        if (!CertificateVerifier.Verify(ticket.CertificateHeader, ticket.Signature, out string? reason))
        {
            return reason;
        }

        uint now = Utils.ServerRealTime;
        if (now > ticket.TimeExpires)
        {
            return $"certificate expired at {ticket.TimeExpires} (now {now})";
        }

        if (ticket.TokenSteamID != ticket.SteamID)
        {
            return $"token names {ticket.TokenSteamID:X17} but its certificate {ticket.SteamID:X17}";
        }

        return null;
    }

    /// <summary>Tokens are issued once: a second connection presenting the same one is a replay.
    /// Takes <see cref="sync"/> itself; nothing in it touches anything but the two containers.</summary>
    private bool IsReplayedToken(LegacyTicket ticket)
    {
        (ulong, ulong) key = (ticket.TokenNonce, ticket.SteamID);
        lock (sync)
        {
            long cutoff = NowMilliseconds - TokenMemoryMilliseconds;
            while (usedTokenOrder.TryPeek(out var oldest) && oldest.UsedAt < cutoff)
            {
                usedTokens.Remove(usedTokenOrder.Dequeue().Token);
            }

            if (usedTokens.Contains(key))
            {
                return true;
            }

            while (usedTokenOrder.Count >= MaxRememberedTokens)
            {
                usedTokens.Remove(usedTokenOrder.Dequeue().Token);
            }

            usedTokens.Add(key);
            usedTokenOrder.Enqueue((key, NowMilliseconds));
            return false;
        }
    }
}
