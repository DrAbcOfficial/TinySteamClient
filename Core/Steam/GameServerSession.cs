using SteamKit2;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using TinySteamClient.Native;
using TinySteamClient.Steam.A2S;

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
    /// <summary>
    /// How long after the first change of the description a heartbeat reports it. The real client's
    /// master server updater waits this long (10 s) for the rest of a burst.
    /// </summary>
    private const int StatusSettleMilliseconds = 10_000;

    /// <summary>The heartbeat interval until the engine sets another: the one the real client starts with.</summary>
    public const int DefaultHeartbeatSeconds = 300;

    // What the real client keeps each part of the description in, and so how much of it it keeps:
    // a string copied into a buffer of this many bytes loses everything past the byte before the
    // last. These are the lengths of the real client.
    public const int MaxServerNameBytes = 64;
    public const int MaxGameDescriptionBytes = 64;
    public const int MaxModDirBytes = 32;
    public const int MaxMapNameBytes = 32;
    public const int MaxSpectatorServerNameBytes = 64;
    public const int MaxGameTagsBytes = 128;
    public const int MaxGameDataBytes = 2048;

    /// <summary>How long a game connect token is remembered after it was used once.</summary>
    private const int TokenMemoryMilliseconds = BuildConstants.TokenMemoryMinutes * 60_000;
    private const int MaxRememberedTokens = BuildConstants.MaxRememberedTokens;

    /// <summary>Largest blob the engine may hand over in a single call: a connect blob or a server browser query.</summary>
    public const int MaxBlobBytes = BuildConstants.MaxBlobBytes;

    /// <summary>Largest ticket handed to BeginAuthSession.</summary>
    public const int MaxTicketBytes = BuildConstants.MaxTicketBytes;

    /// <summary>
    /// How long Steam has to rule on a user that connected with a connect blob. The real client
    /// looks every ten seconds, and reports every user still without a verdict after five minutes.
    /// </summary>
    public const int LegacyVerdictMilliseconds = 300_000;

    /// <summary>Where Steam is on a user that connected with a connect blob.</summary>
    internal enum ConnectVerdict
    {
        /// <summary>Not a user with a connect blob: a bot.</summary>
        None,

        /// <summary>Waiting for GSClientApprove_t or GSClientDeny_t.</summary>
        Pending,

        /// <summary>Approved: the user is playing.</summary>
        Approved,

        /// <summary>Reported to the engine as SteamValidationStalled; its disconnect is what removes the user.</summary>
        Stalled,
    }

    /// <summary>The player record behind each SteamID the game told us about.</summary>
    private sealed class Player
    {
        public long ConnectedAt;
        public string Name = string.Empty;
        public int Score;

        /// <summary>A user that connected with a connect blob: where it connected from and the token
        /// it brought, which GSUserPlaying and GSPlayerList carry; when it connected, in
        /// milliseconds of the session's clock; and where Steam is on it.</summary>
        public uint Ip;
        public byte[] Token = [];
        public long ConnectedAtMilliseconds;
        public ConnectVerdict Verdict;
    }

    public CallbackQueue Callbacks { get; } = new(Runtime.HSteamUser);

    /// <summary>The server description, the players, the key/values, the ticket and auth-session
    /// bookkeeping and the heartbeat schedule. See the remarks on the class for what may happen
    /// under it.</summary>
    private readonly Lock _sync = new();

    /// <summary>Creating and releasing <see cref="_backend"/>.</summary>
    private readonly Lock _backendLock = new();

    private readonly Dictionary<ulong, Player> _players = [];
    private readonly OrderedDictionary<string, string> _keyValues = new(StringComparer.Ordinal);
    private readonly HashSet<(ulong Nonce, ulong SteamId)> _usedTokens = [];
    private readonly Queue<((ulong Nonce, ulong SteamId) Token, long UsedAt)> _usedTokenOrder = new();

    private SteamBackend? _backend;

    /// <summary>Written under <see cref="_sync"/>, read without it by the server-browser path.</summary>
    private volatile bool _disposed;

    // Steam session state
    private volatile bool _loggedOn;

    /// <summary>Written under <see cref="_sync"/>, read without it by <see cref="Secure"/>.</summary>
    private volatile bool _secure;
    private ulong _steamID;

    /// <summary>Written under <see cref="_sync"/>, read without it by <see cref="PublicIP"/>.</summary>
    private volatile uint _publicIP;

    // The heartbeat schedule, as the real client keeps it
    /// <summary>Seconds between two heartbeats. Requires <see cref="_sync"/>.</summary>
    private int _heartbeatIntervalSeconds = DefaultHeartbeatSeconds;

    /// <summary>When the last heartbeat went out, 0 while none has since the server was last taken
    /// off the list. Requires <see cref="_sync"/>.</summary>
    private long _lastHeartbeatAt;

    /// <summary>Whether at least one heartbeat has announced the server since advertising last
    /// turned off. ForceMasterServerHeartbeat backdates <see cref="_lastHeartbeatAt"/> without
    /// announcing the server. Requires <see cref="_sync"/>.</summary>
    private bool _announcedOnMasterServer;

    /// <summary>When the description changed for the first time since it was last reported, -1
    /// while it is up to date. Requires <see cref="_sync"/>.</summary>
    private long _statusDirtySince = -1;

    /// <summary>What the heartbeat reports as its revision. Every burst of description changes
    /// bumps it. Requires <see cref="_sync"/>.</summary>
    private uint _revision = (uint)RandomNumberGenerator.GetInt32(1 << 24) + 2;

    // Identity and description as the engine reports them
    private uint _appId;
    private uint _gameIp;
    private ushort _gamePort;
    private ushort _queryPort;
    private bool _dedicated = true;

    /// <summary>The flags of InitGameServer. They go into the logon status as the engine handed them.</summary>
    private uint _engineFlags;

    /// <summary>k_ESteamServerFlagPrivate of the engine's flags: a server named so is not told of the users Steam denies.</summary>
    private const uint PrivateFlag = 0x20;
    private string _version = string.Empty;
    private string _gameDescription = string.Empty;
    private string _modDir = string.Empty;
    private string _serverName = string.Empty;
    private string _mapName = string.Empty;
    private string _gameTags = string.Empty;
    private string _gameData = string.Empty;
    private string _product = string.Empty;
    private string _region = string.Empty;
    private string _spectatorServerName = string.Empty;
    private bool _passwordProtected;

    /// <summary>Written under <see cref="_sync"/>, read without it by the server-browser path.</summary>
    private volatile bool _advertiseActive;
    private ushort _spectatorPort;
    private int _maxPlayers;
    private int _botPlayers;
    private uint _nextBotAccount;
    private volatile bool _restartRequested;

    // ---------------------------------------------------------------------------------------
    // What the engine calls, via the C ABI in CoreApi.cs
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The session's clock, in Unix milliseconds. The real client times its heartbeats on its clock,
    /// which is the wall clock as Steam corrects it, and so this is the wall clock too; a clock
    /// that goes backwards is dealt with where the real client deals with it. The offline checks
    /// give it a clock of their own.
    /// </summary>
    internal Func<long> Clock { get; set; } = static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private long NowMilliseconds => Clock();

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

        // A released session stays released: no backend is brought back for it.
        if (!Init(ip, port, query, flags, resolved, versionText))
        {
            return false;
        }

        AppIdentity.Set(resolved);
        Runtime.Log($"InitGameServer: appid={resolved} game={ip.ToIPv4String()}:{port} query={(query == 0xFFFF ? "shared" : query)} flags=0x{flags:X} version={versionText ?? string.Empty}");

        SteamBackend? created;
        lock (_backendLock)
        {
            if (_disposed)
            {
                return false;
            }

            // Constructing a backend touches SteamKit, the CM list cache and the log: under its
            // own lock, never under sync.
            _backend ??= new SteamBackend(this, resolved);
            created = _backend;
        }

        created.Start();
        return true;
    }

    /// <summary>
    /// What InitGameServer tells of the server, kept as the real client keeps it. False once the
    /// session was released. Apart from starting the pump, so that the offline checks can name a
    /// server - private, for one - without one.
    /// </summary>
    internal bool Init(uint ip, ushort port, ushort query, uint flags, uint app, string? versionText)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            _gameIp = ip;
            _gamePort = port;
            _queryPort = query;
            _engineFlags = flags;
            _appId = app;

            // The real client keeps what it is given, nothing standing in for an empty one.
            _version = versionText ?? string.Empty;
        }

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
        lock (_sync)
        {
            _loggedOn = false;
            _steamID = 0;
            _secure = false;
        }

        Volatile.Read(ref _backend)?.SetWantLogOn(false);
    }

    public bool LoggedOn => _loggedOn;

    public bool Secure => _secure;

    public ulong SteamId => Volatile.Read(ref _steamID);

    /// <summary>Public IPv4 address in host order, as reported by Steam at logon; 0 until then.</summary>
    public uint PublicIP => _publicIP;

    public bool RestartRequested => _restartRequested;

    // ---------------------------------------------------------------------------------------
    // The description, as the engine sets it
    // ---------------------------------------------------------------------------------------

    public void SetProduct(string? text) => SetDescription(ref _product, text, 0, ignoreEmpty: true);
    public void SetGameDescription(string? text) => SetDescription(ref _gameDescription, text, MaxGameDescriptionBytes, ignoreEmpty: true);
    public void SetModDir(string? text) => SetDescription(ref _modDir, text, MaxModDirBytes, ignoreEmpty: false);
    public void SetServerName(string? text) => SetDescription(ref _serverName, text, MaxServerNameBytes, ignoreEmpty: true);
    public void SetMapName(string? text) => SetDescription(ref _mapName, text, MaxMapNameBytes, ignoreEmpty: false);
    public void SetSpectatorServerName(string? text) => SetDescription(ref _spectatorServerName, text, MaxSpectatorServerNameBytes, ignoreEmpty: false);
    public void SetGameTags(string? text) => SetDescription(ref _gameTags, text, MaxGameTagsBytes, ignoreEmpty: false);
    public void SetGameData(string? text) => SetDescription(ref _gameData, text, MaxGameDataBytes, ignoreEmpty: false);
    public void SetRegion(string? text) => SetDescription(ref _region, text, 0, ignoreEmpty: false);

    /// <summary>
    /// Sets one part of the description the way the real client's setters do: a null is an empty
    /// string; an empty string is ignored where they ignore it (the product, the game description
    /// and the server name, each with a warning there); what they keep in a buffer keeps only as
    /// much of it as fits, 0 being no limit; and a change starts a burst of changes, which the next
    /// heartbeat reports. Takes <see cref="_sync"/> itself, so that no setter can forget to: one
    /// that wrote the field without it would race the snapshot a heartbeat is built from.
    /// </summary>
    private void SetDescription(ref string field, string? text, int maxBytes, bool ignoreEmpty)
    {
        string value = text ?? string.Empty;
        if (ignoreEmpty && value.Length == 0)
        {
            return;
        }

        if (maxBytes != 0)
        {
            value = LimitUtf8(value, maxBytes - 1);
        }

        lock (_sync)
        {
            if (field != value)
            {
                field = value;
                MarkStatusDirty();
            }
        }
    }

    /// <summary>
    /// The first <paramref name="maxBytes"/> bytes of the text in UTF-8, cut after a whole
    /// character. The real client cuts where the byte is, and can halve one.
    /// </summary>
    private static string LimitUtf8(string text, int maxBytes)
    {
        int byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= maxBytes)
        {
            return text;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return Encoding.UTF8.GetString(ServerQuery.TruncateUtf8(bytes, maxBytes));
    }

    public void SetDedicatedServer(bool value)
    {
        lock (_sync)
        {
            if (_dedicated != value)
            {
                _dedicated = value;
                MarkStatusDirty();
            }
        }
    }

    public void SetMaxPlayerCount(int count)
    {
        lock (_sync)
        {
            // A negative count is none, as in the real client.
            count = Math.Max(count, 0);
            if (_maxPlayers != count)
            {
                _maxPlayers = count;
                MarkStatusDirty();
            }
        }
    }

    public void SetBotPlayerCount(int count)
    {
        lock (_sync)
        {
            if (_botPlayers != count)
            {
                _botPlayers = count;
                MarkStatusDirty();
            }
        }
    }

    public void SetPasswordProtected(bool value)
    {
        lock (_sync)
        {
            if (_passwordProtected != value)
            {
                _passwordProtected = value;
                MarkStatusDirty();
            }
        }
    }

    public void SetSpectatorPort(ushort port)
    {
        lock (_sync)
        {
            if (_spectatorPort != port)
            {
                _spectatorPort = port;
                MarkStatusDirty();
            }
        }
    }

    public void ClearAllKeyValues()
    {
        lock (_sync)
        {
            _keyValues.Clear();
        }
    }

    public void SetKeyValue(string? key, string? value)
    {
        string name = key ?? string.Empty;
        string text = value ?? string.Empty;
        lock (_sync)
        {
            _keyValues[name] = text;
        }
    }

    /// <summary>A copy of the rules for A2S_RULES. Requires <see cref="_sync"/>.</summary>
    private (string Name, string Value)[] CaptureRules()
    {
        if (_keyValues.Count == 0)
        {
            return [];
        }

        (string Name, string Value)[] rules = new (string Name, string Value)[_keyValues.Count];
        int i = 0;
        foreach (KeyValuePair<string, string> entry in _keyValues)
        {
            rules[i++] = (entry.Key, entry.Value);
        }

        return rules;
    }

    // ---------------------------------------------------------------------------------------
    // The heartbeat
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the engine wants the server on the master server's list. Turning it on is what
    /// starts the heartbeats: the first goes out as soon as the pump gets round to it, for a
    /// logged-on server with a name. Turning it off takes the server off the list at once, the way
    /// the real client does in SetAdvertiseServerActive(false) - but only after a heartbeat has
    /// put it there - and no heartbeat goes out until it is on again.
    /// </summary>
    public void SetAdvertiseServerActive(bool value)
    {
        bool remove;
        lock (_sync)
        {
            if (_advertiseActive == value)
            {
                return;
            }

            _advertiseActive = value;

            // The real client forgets the heartbeat that is on the list, and sends AMGameServerRemove for it.
            remove = !value && _announcedOnMasterServer;
            if (!value)
            {
                _lastHeartbeatAt = 0;
                _announcedOnMasterServer = false;
            }
        }

        // Outside the lock: a log line is a write to the file.
        Runtime.Log($"SetAdvertiseServerActive({value})");
        if (remove)
        {
            Volatile.Read(ref _backend)?.RemoveFromMasterServer();
        }
    }

    /// <summary>
    /// True when a heartbeat is due, and it is the caller's to send. This is the real client's
    /// check, which runs all the while the engine advertises the server: it sends when one
    /// interval has passed since the last heartbeat, or when the description changed and
    /// <see cref="StatusSettleMilliseconds"/> have passed since the first of those changes - a
    /// burst of changes is reported once, and changes that keep coming every ten seconds. It
    /// needs the engine to advertise the server and the server to have a name: a heartbeat is
    /// what puts a server on the master server's list.
    /// </summary>
    public bool TakeHeartbeatRequest()
    {
        long now = NowMilliseconds;
        lock (_sync)
        {
            if (!_advertiseActive || !_loggedOn || _serverName.Length == 0)
            {
                return false;
            }

            long sinceLast = now - _lastHeartbeatAt;
            if (sinceLast < 0)
            {
                // The clock went backwards. Start counting from now rather than send at once.
                _lastHeartbeatAt = now;
                return false;
            }

            bool due = sinceLast >= _heartbeatIntervalSeconds * 1000L
                || (_statusDirtySince >= 0 && now - _statusDirtySince >= StatusSettleMilliseconds);
            if (!due)
            {
                return false;
            }

            // Whether or not the send comes to anything, as in the real client: the next one is
            // due after an interval.
            _lastHeartbeatAt = now;
            _announcedOnMasterServer = true;
            _statusDirtySince = -1;
            return true;
        }
    }

    /// <summary>
    /// The engine asks for a heartbeat now. The real client's whole body for it backdates the last
    /// heartbeat by one interval, so that its next check finds one due - and that check still
    /// needs the server advertised, logged on and named.
    /// </summary>
    public void ForceMasterServerHeartbeat()
    {
        lock (_sync)
        {
            _lastHeartbeatAt = NowMilliseconds - (_heartbeatIntervalSeconds * 1000L);
        }
    }

    /// <summary>
    /// The interval between two heartbeats, in seconds. The real client keeps a negative one from
    /// doing harm by taking 300 for it; a zero one has a heartbeat go out on every check.
    /// </summary>
    public void SetMasterServerHeartbeatInterval(int seconds)
    {
        lock (_sync)
        {
            _heartbeatIntervalSeconds = seconds >= 0 ? seconds : DefaultHeartbeatSeconds;
        }
    }

    /// <summary>Requires <see cref="_sync"/>: the first change of a burst is what starts the settle
    /// time, and what bumps the revision the next heartbeat reports.</summary>
    private void MarkStatusDirty()
    {
        if (_statusDirtySince < 0)
        {
            _revision++;
            _statusDirtySince = NowMilliseconds;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Tickets
    // ---------------------------------------------------------------------------------------

    /// <summary>Returns EBeginAuthSessionResult; the verdict arrives as ValidateAuthTicketResponse_t.</summary>
    public int BeginAuthSession(ReadOnlySpan<byte> ticket, ulong steamId)
    {
        if (ticket.IsEmpty || ticket.Length > MaxTicketBytes)
        {
            return EBeginAuthSessionResultInvalidTicket;
        }

        uint app = AppIdentity.Current;
        SteamBackend? target = Volatile.Read(ref _backend);

        bool connected;
        lock (_sync)
        {
            connected = _loggedOn;
            if (connected)
            {
                // A session of this user is still open: only EndAuthSession closes it.
                if (!_authSessions.Add(steamId))
                {
                    return EBeginAuthSessionResultDuplicateRequest;
                }

                _verdictSubscribers.Add(steamId);
            }
        }

        if (!connected)
        {
            // The SDK has no "not connected" result here; the verdict callback carries it instead
            // (UserNotConnectedToSteam).
            PostValidateAuthTicket(steamId, EAuthSessionResponse.UserNotConnectedToSteam, 0);
            return EBeginAuthSessionResultOK;
        }

        if (target == null || !target.SubmitRawTicket(steamId, ticket.ToArray(), app))
        {
            // The backend went away between the check above and the hand-over: nobody will ask
            // Steam about this ticket, so the caller gets the verdict a ticket dropped while not
            // logged on gets. The session itself stays the engine's to close, as the SDK has it.
            OnTicketDropped(steamId);
        }

        return EBeginAuthSessionResultOK;
    }

    public void EndAuthSession(ulong steamId)
    {
        lock (_sync)
        {
            _authSessions.Remove(steamId);
            _verdictSubscribers.Remove(steamId);
        }

        // An anonymous game server account is a bot, and for a bot the real client's EndAuthSession is its SendUserDisconnect.
        if (((steamId >> 52) & 0xF) == (uint)EAccountType.AnonGameServer)
        {
            SendUserDisconnect(steamId);
        }
    }

    public bool RequestUserGroupStatus(ulong user, ulong group)
    {
        SteamBackend? target = Volatile.Read(ref _backend);
        return target != null && target.RequestGroupStatus(user, group);
    }

    /// <summary>
    /// The GoldSrc / Source connect blob. On success the SteamID is trusted for the connection and
    /// the token goes to Steam as GSUserPlaying, whose verdict arrives as GSClientApprove_t or
    /// GSClientDeny_t. The engine may hand the blob over without asking for the SteamID
    /// (<paramref name="steamIdWanted"/> false): the real client then reports a blob whose
    /// certificate is at fault to the engine itself, as GSClientDeny_t with reason NotLoggedOn.
    /// </summary>
    public bool SendUserConnectAndAuthenticate(uint clientIp, ReadOnlySpan<byte> blob, out ulong steamId, bool steamIdWanted)
    {
        steamId = 0;
        if (blob.IsEmpty || blob.Length > MaxBlobBytes)
        {
            return false;
        }

        if (!LegacyTicket.TryParseView(blob, out LegacyTicket.View ticket, out string error, out LegacyTicket.Rejection rejection))
        {
            Runtime.Log($"SendUserConnectAndAuthenticate: rejected ({error})");
            if (rejection == LegacyTicket.Rejection.Certificate)
            {
                PostConnectDenied(steamIdWanted);
            }

            return false;
        }

        string? rejectionText = CheckTicket(in ticket);
        if (rejectionText == null && IsReplayedToken(ticket.TokenNonce, ticket.SteamID))
        {
            rejectionText = "token was already used";
        }

        if (rejectionText != null)
        {
            Runtime.Log($"SendUserConnectAndAuthenticate: rejected ({rejectionText}) steamID={ticket.SteamID:X17}");
            PostConnectDenied(steamIdWanted);
            return false;
        }

        byte[] token = ticket.Token.ToArray();
        SteamBackend? target = Volatile.Read(ref _backend);
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            steamId = ticket.SteamID;

            // The real client keeps the address and the token with the user: both go to Steam for it.
            _players[ticket.SteamID] = new Player
            {
                ConnectedAt = Stopwatch.GetTimestamp(),
                Ip = clientIp,
                Token = token,
                ConnectedAtMilliseconds = NowMilliseconds,
                Verdict = ConnectVerdict.Pending,
            };
        }

        Runtime.Log($"SendUserConnectAndAuthenticate: steamID={ticket.SteamID:X17} app={ticket.AppId} from {clientIp.ToIPv4String()}, handing token to Steam");
        if (target == null || !target.SubmitConnect(ticket.SteamID, clientIp, token))
        {
            // The backend went away between the check above and the hand-over. Take the connection
            // back out: nothing would ever disconnect it, and the player count would keep it.
            SendUserDisconnect(ticket.SteamID);
            steamId = 0;
            return false;
        }

        return true;
    }

    /// <summary>
    /// The users Steam has not ruled on although it has had <see cref="LegacyVerdictMilliseconds"/>
    /// to, as the real client's ten-second check finds them: each is reported to the engine as
    /// SteamValidationStalled, once - its record is marked, and stays until the engine lets the
    /// user go.
    /// </summary>
    public void ReportStalledVerdicts()
    {
        long now = NowMilliseconds;
        List<ulong>? stalledList = null;
        lock (_sync)
        {
            foreach (KeyValuePair<ulong, Player> entry in _players)
            {
                if (entry.Value.Verdict == ConnectVerdict.Pending && entry.Value.ConnectedAtMilliseconds + LegacyVerdictMilliseconds < now)
                {
                    entry.Value.Verdict = ConnectVerdict.Stalled;
                    stalledList ??= [];
                    stalledList.Add(entry.Key);
                }
            }
        }

        if (stalledList == null)
        {
            return;
        }

        // Outside the lock: posting one allocates and takes the callback queue's own lock.
        foreach (ulong steamId in stalledList)
        {
            PostDeny(steamId, EDenyReason.SteamValidationStalled, string.Empty);
        }
    }

    /// <summary>
    /// What the real client does about a connect blob it refuses when the engine handed it over
    /// without asking for a SteamID: the engine is told through GSClientDeny_t, with no SteamID to
    /// name and NotLoggedOn for the reason. An engine that asked gets its answer from the return.
    /// </summary>
    private void PostConnectDenied(bool steamIdWanted)
    {
        if (!steamIdWanted)
        {
            PostDeny(0, EDenyReason.NotLoggedOn, string.Empty);
        }
    }

    /// <summary>Same shape the real client hands out: universe Public, AnonGameServer, instance 1, sequential account.</summary>
    public ulong CreateUnauthenticatedUserConnection()
    {
        lock (_sync)
        {
            // Universe and account type in their fields, instance 1 (SteamKit has no enum for it)
            // and the sequential account number in the low 32 bits.
            ulong steamId = ((ulong)EUniverse.Public << 56)
                | ((ulong)EAccountType.AnonGameServer << 52)
                | (1ul << 32)
                | _nextBotAccount++;
            _players[steamId] = new Player { ConnectedAt = Stopwatch.GetTimestamp() };
            return steamId;
        }
    }

    /// <summary>
    /// A user leaves. One that connected with a connect blob is reported to Steam as gone
    /// (GSDisconnectNotice); a user with an open auth session is let go as EndAuthSession lets it
    /// go, which is what the real client does for it here while telling the engine it should have.
    /// </summary>
    public void SendUserDisconnect(ulong steamId)
    {
        bool wasUser;
        lock (_sync)
        {
            _authSessions.Remove(steamId);
            _verdictSubscribers.Remove(steamId);
            wasUser = _players.Remove(steamId, out Player? player) && player.Token.Length != 0;
        }

        if (wasUser)
        {
            Volatile.Read(ref _backend)?.SubmitDisconnect(steamId);
        }
    }

    public bool UpdateUserData(ulong steamId, string? name, uint score)
    {
        string value = name ?? string.Empty;
        lock (_sync)
        {
            if (!_players.TryGetValue(steamId, out Player? player))
            {
                return false;
            }

            player.Name = value;
            player.Score = unchecked((int)score);
            return true;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Internals shared with GameServerSession.Steam.cs and GameServerSession.A2S.cs
    // ---------------------------------------------------------------------------------------

    private SteamBackend? EnsureBackend()
    {
        uint app;
        lock (_sync)
        {
            if (_disposed)
            {
                // A released session stays released: no backend is brought back for it.
                return null;
            }

            app = _appId;
        }

        SteamBackend? target;
        lock (_backendLock)
        {
            if (_disposed)
            {
                return null;
            }

            // Constructing a backend touches SteamKit, the CM list cache and the log: under its
            // own lock, never under sync.
            _backend ??= new SteamBackend(this, app);
            target = _backend;
        }

        target?.Start();
        return target;
    }

    /// <summary>
    /// Hands the session a backend that was built but not started, for the offline checks: what
    /// the session asks of Steam is queued on it, and nothing reaches the network.
    /// </summary>
    internal void UseBackend(SteamBackend target)
    {
        lock (_backendLock)
        {
            _backend = target;
        }
    }

    /// <summary>The checks the real client makes before it even talks to Steam.</summary>
    private static string? CheckTicket(in LegacyTicket.View ticket)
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
    /// Takes <see cref="_sync"/> itself; nothing in it touches anything but the two containers.</summary>
    private bool IsReplayedToken(ulong nonce, ulong steamId)
    {
        (ulong, ulong) key = (nonce, steamId);
        lock (_sync)
        {
            long cutoff = NowMilliseconds - TokenMemoryMilliseconds;
            while (_usedTokenOrder.TryPeek(out ((ulong Nonce, ulong SteamId) Token, long UsedAt) oldest) && oldest.UsedAt < cutoff)
            {
                _usedTokens.Remove(_usedTokenOrder.Dequeue().Token);
            }

            if (_usedTokens.Contains(key))
            {
                return true;
            }

            while (_usedTokenOrder.Count >= MaxRememberedTokens)
            {
                _usedTokens.Remove(_usedTokenOrder.Dequeue().Token);
            }

            _usedTokens.Add(key);
            _usedTokenOrder.Enqueue((key, NowMilliseconds));
            return false;
        }
    }
}
