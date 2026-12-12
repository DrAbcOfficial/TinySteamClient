using SteamKit2;
using System.Diagnostics;
using TinySteamClient.Native;

namespace TinySteamClient.Steam;

/// <summary>
/// One dedicated server instance: its ISteamGameServer state. The server-browser query responder is
/// in GameServerSession.A2S.cs, the Steam side lives in <see cref="SteamBackend"/> on its own thread
/// and reports back through the methods in GameServerSession.Steam.cs. CoreApi.cs is the only caller
/// of the engine-facing methods.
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
/// filling or draining that queue never waits for the description. It is declared with the responder
/// in GameServerSession.A2S.cs.</description></item>
/// <item><description><c>backendLock</c> guards creating and releasing <c>backend</c>: constructing
/// one touches SteamKit, the CM list cache and the log.</description></item>
/// </list>
/// A member whose name ends in nothing in particular may still require <c>sync</c> to be held; the
/// ones that do say so.
/// </remarks>
internal sealed partial class GameServerSession
{
    private const int StatusSettleMilliseconds = 5000;

    /// <summary>How long a game connect token is remembered after it was used once.</summary>
    private const int TokenMemoryMilliseconds = BuildConstants.TokenMemoryMinutes * 60_000;
    private const int MaxRememberedTokens = BuildConstants.MaxRememberedTokens;

    /// <summary>Largest blob the engine may hand over in a single call: a connect blob or a server browser query.</summary>
    public const int MaxBlobBytes = BuildConstants.MaxBlobBytes;

    /// <summary>Largest ticket handed to BeginAuthSession.</summary>
    public const int MaxTicketBytes = BuildConstants.MaxTicketBytes;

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

    /// <summary>Creating and releasing <see cref="backend"/>.</summary>
    private readonly Lock backendLock = new();

    private readonly Dictionary<ulong, Player> players = [];
    private readonly List<(string Name, string Value)> keyValues = [];
    private readonly HashSet<(ulong Nonce, ulong SteamId)> usedTokens = [];
    private readonly Queue<((ulong Nonce, ulong SteamId) Token, long UsedAt)> usedTokenOrder = new();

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

    /// <summary>A heartbeat was asked for and none has gone out since. Requires <see cref="sync"/>.</summary>
    private bool statusForced;

    // Identity and description as the engine reports them
    private uint appId;
    private uint gameIp;
    private ushort gamePort;
    private ushort queryPort;
    private bool dedicated = true;

    /// <summary>The flags of InitGameServer. They go into every heartbeat as the engine handed them.</summary>
    private uint engineFlags;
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
            engineFlags = flags;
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

    /// <summary>
    /// Whether the engine wants the server on the master server's list. Turning it on puts it
    /// back with the next heartbeat; turning it off takes it off at once, the way the real client
    /// does in SetAdvertiseServerActive(false), and no heartbeat goes out until it is on again
    /// but the ones asked for.
    /// </summary>
    public void SetAdvertiseServerActive(bool value)
    {
        lock (sync)
        {
            if (advertiseActive == value)
            {
                return;
            }

            advertiseActive = value;
            statusDirtySince = -1;
            if (value)
            {
                statusForced = true;
            }
        }

        // Outside the lock: a log line is a write to the file.
        Runtime.Log("SetAdvertiseServerActive(" + value + ")");
        if (!value)
        {
            Volatile.Read(ref backend)?.RemoveFromMasterServer();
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
            // (UserNotConnectedToSteam). Queued outside the lock: posting one allocates and takes
            // the callback queue's own lock.
            PostValidateAuthTicket(steamId, EAuthSessionResponse.UserNotConnectedToSteam, 0);
            return EBeginAuthSessionResultOK;
        }

        if (target == null || !target.SubmitRawTicket(steamId, ticket.ToArray(), app))
        {
            // The backend went away between the check above and the hand-over: nobody will ask
            // Steam about this ticket, so the caller gets the verdict a ticket dropped while not
            // logged on gets. The session itself stays the engine's to close, as the SDK has it.
            PostVerdict(steamId, EAuthSessionResponse.UserNotConnectedToSteam, 0);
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
            // Universe and account type in their fields, instance 1 (SteamKit has no enum for it)
            // and the sequential account number in the low 32 bits.
            ulong steamId = ((ulong)EUniverse.Public << 56)
                | ((ulong)EAccountType.AnonGameServer << 52)
                | (1ul << 32)
                | nextBotAccount++;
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

    /// <summary>
    /// The engine asks for a heartbeat now. One goes out as soon as the pump thread gets round to
    /// it, advertised or not: the real client's does the same, it looks at the logon state and
    /// nothing else.
    /// </summary>
    public void ForceMasterServerHeartbeat()
    {
        lock (sync)
        {
            statusForced = true;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Internals shared with GameServerSession.Steam.cs and GameServerSession.A2S.cs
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
