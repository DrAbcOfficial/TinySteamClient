using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SteamKit2;
using TinySteamClient.Native;

namespace TinySteamClient.Steam;

/// <summary>
/// One dedicated server instance: its ISteamGameServer state and the server-browser query responder.
/// The Steam side lives in <see cref="SteamBackend"/> on its own thread and reports back through the
/// methods in GameServerSession.Steam.cs. CoreApi.cs is the only caller of the engine-facing methods.
/// </summary>
internal sealed partial class GameServerSession
{
    private const int InitFlagSecure = 0x2;
    private const int MaxQueuedPackets = 256;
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

    private readonly object sync = new();
    private readonly Dictionary<ulong, Player> players = new();
    private readonly List<(string Name, string Value)> keyValues = new();
    private readonly Queue<(byte[] Data, uint Ip, ushort Port)> outgoing = new();
    private readonly HashSet<(ulong Nonce, ulong SteamId)> usedTokens = new();
    private readonly Queue<((ulong Nonce, ulong SteamId) Token, long UsedAt)> usedTokenOrder = new();

    /// <summary>What A2S challenges are made of: nobody but this process can compute one for a sender.</summary>
    private readonly byte[] challengeKey = RandomNumberGenerator.GetBytes(32);

    private SteamBackend? backend;
    private bool disposed;

    // Steam session state
    private volatile bool loggedOn;
    private bool secure;
    private bool policyReported;
    private ulong steamID;
    private uint publicIP;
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
    private bool advertiseActive;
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
        lock (sync)
        {
            gameIp = ip;
            gamePort = port;
            queryPort = query;
            secureRequested = (flags & InitFlagSecure) != 0;
            appId = app != 0 ? app : AppIdentity.Current;
            if (versionText is { Length: > 0 })
            {
                version = versionText;
            }
        }

        AppIdentity.Set(appId);
        Runtime.Log($"InitGameServer: appid={appId} game={FormatAddress(gameIp)}:{gamePort} query={(query == 0xFFFF ? "shared" : query)} flags=0x{flags:X} version={version}");

        SteamBackend created;
        lock (sync)
        {
            backend ??= new SteamBackend(this, appId);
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
        SteamBackend? target;
        lock (sync)
        {
            loggedOn = false;
            steamID = 0;
            secure = false;
            target = backend;
        }

        target?.SetWantLogOn(false);
    }

    public bool LoggedOn => loggedOn;

    public bool Secure
    {
        get
        {
            lock (sync)
            {
                return secure;
            }
        }
    }

    public ulong SteamId => Volatile.Read(ref steamID);

    /// <summary>Public IPv4 address in host order, as reported by Steam at logon; 0 until then.</summary>
    public uint PublicIP
    {
        get
        {
            lock (sync)
            {
                return publicIP;
            }
        }
    }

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
        lock (sync)
        {
            if (advertiseActive != value)
            {
                advertiseActive = value;
                MarkStatusDirty();
                Runtime.Log("SetAdvertiseServerActive(" + value + ")");
            }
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
        SteamBackend? target = backend;
        lock (sync)
        {
            if (!loggedOn)
            {
                // The SDK has no "not connected" result here; the verdict callback carries it instead
                // (k_EAuthSessionResponseUserNotConnectedToSteam).
                PostValidateAuthTicket(steamId, 1, 0);
                return EBeginAuthSessionResultOK;
            }

            // A session of this user is still open: only EndAuthSession closes it.
            if (!authSessions.Add(steamId))
            {
                return EBeginAuthSessionResultDuplicateRequest;
            }

            verdictSubscribers.Add(steamId);
        }

        try
        {
            target?.SubmitRawTicket(steamId, ticket.ToArray(), app);
        }
        catch (Exception)
        {
            EndAuthSession(steamId);
            throw;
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
        SteamBackend? target = backend;
        if (target == null)
        {
            return false;
        }

        target.RequestGroupStatus(user, group);
        return true;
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

        SteamBackend? target = backend;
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
        target?.SubmitTicket(ticket);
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
    public bool HandleIncomingPacket(ReadOnlySpan<byte> data, uint srcIp, ushort srcPort)
    {
        // The connectionless header. Byte by byte: a "\xFF" in a C# string is U+00FF, which as a
        // UTF-8 literal comes out as two bytes.
        if (data.Length < 5 || data.Length > MaxBlobBytes || data[0] != 0xFF || data[1] != 0xFF || data[2] != 0xFF || data[3] != 0xFF)
        {
            return false;
        }

        lock (sync)
        {
            if (disposed || outgoing.Count >= MaxQueuedPackets || (!advertiseActive && !s_a2sAlways))
            {
                return false;
            }

            return Answer(new Packet(data, srcIp, srcPort));
        }
    }

    public int GetNextOutgoingPacket(Span<byte> buffer, out uint ip, out ushort port)
    {
        ip = 0;
        port = 0;
        if (buffer.IsEmpty)
        {
            return 0;
        }

        lock (sync)
        {
            if (!outgoing.TryDequeue(out (byte[] Data, uint Ip, ushort Port) packet))
            {
                return 0;
            }

            // A reply cut short is not a reply: drop it rather than send a malformed one.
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
    }

    private readonly ref struct Packet(ReadOnlySpan<byte> data, uint ip, ushort port)
    {
        public readonly ReadOnlySpan<byte> Data = data;
        public readonly uint Ip = ip;
        public readonly ushort Port = port;
    }

    private bool Answer(in Packet request)
    {
        byte type = request.Data[4];
        ReadOnlySpan<byte> payload = request.Data[5..];
        switch (type)
        {
            case ServerQuery.A2S_INFO:
                // A bare 'T' is the pre-Source request; the real client ignores it. Whatever
                // follows the key (its null terminator, a challenge) does not matter: like the
                // real client, every query is answered outright.
                if (payload.Length < ServerQuery.InfoRequest.Length
                    || !payload[..ServerQuery.InfoRequest.Length].SequenceEqual(ServerQuery.InfoRequest))
                {
                    return false;
                }

                Enqueue(ServerQuery.InfoReply(CaptureInfo(), s_a2sLegacy), request.Ip, request.Port);
                return true;

            case ServerQuery.A2S_PLAYER:
            case ServerQuery.A2S_RULES:
                if (s_a2sChallenge)
                {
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
                    Enqueue(ServerQuery.PlayerReply(CapturePlayers()), request.Ip, request.Port);
                }
                else
                {
                    foreach (byte[] packet in ServerQuery.RuleReplies(CollectionsMarshal.AsSpan(keyValues)))
                    {
                        Enqueue(packet, request.Ip, request.Port);
                    }
                }

                return true;

            default:
                return false;
        }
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
    /// source address.
    /// </summary>
    private Challenge CheckChallenge(in Packet request)
    {
        long slice = NowMilliseconds / ChallengeLifetimeMilliseconds;
        uint offered = request.Data.Length >= 9
            ? BinaryPrimitives.ReadUInt32LittleEndian(request.Data[5..])
            : ServerQuery.NoChallenge;

        if (offered == ServerQuery.NoChallenge)
        {
            Enqueue(ServerQuery.ChallengeReply(ChallengeFor(request.Ip, request.Port, slice)), request.Ip, request.Port);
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

    private void Enqueue(byte[] packet, uint ip, ushort port)
    {
        if (outgoing.Count < MaxQueuedPackets)
        {
            outgoing.Enqueue((packet, ip, port));
        }
    }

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
        SteamBackend? target;
        lock (sync)
        {
            backend ??= new SteamBackend(this, appId);
            target = backend;
        }

        target?.Start();
        return target;
    }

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

    /// <summary>Tokens are issued once: a second connection presenting the same one is a replay.</summary>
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
