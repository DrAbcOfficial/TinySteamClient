using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using System.Collections.Concurrent;
using System.IO.Hashing;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Steam;

/// <summary>
/// The Steam side of one game server: an anonymous logon to the Steam network through SteamKit,
/// status heartbeats and ticket checks. The pump thread owns the connection state and does the
/// work the engine queues. SteamKit delivers messages on its own connection thread, so what
/// HandleMsg reports into the session has to stay thread-safe: it posts callbacks and logs.
/// </summary>
internal sealed class SteamBackend : ClientMsgHandler
{
    private enum Phase
    {
        Idle,
        Connecting,
        Connected,
        LoggedOn,
        LoggingOff,
        Disconnecting,
    }

    private const int PumpIntervalMilliseconds = 20;
    private const int IdlePumpIntervalMilliseconds = 250;
    /// <summary>TINYSTEAM_CONNECT_BUDGET: how long a connection attempt may take before the pump gives up on it.</summary>
    private static readonly int s_connectBudgetMilliseconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_CONNECT_BUDGET", 30), 1, 600) * 1000;
    /// <summary>TINYSTEAM_LOGON_BUDGET: how long a logon may take before the pump gives up on it.</summary>
    private static readonly int s_logOnBudgetMilliseconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_LOGON_BUDGET", 30), 1, 600) * 1000;
    /// <summary>
    /// How long a logoff may wait for Steam's acknowledgement. The engine closes the Steam session
    /// on every map change, on its main thread, so this is kept short.
    /// </summary>
    private const int LogOffGraceMilliseconds = 300;

    /// <summary>What the heartbeat reports as the operating system, the way the real client reports its own platform.</summary>
    private static readonly string s_os = OperatingSystem.IsWindows() ? "w" : OperatingSystem.IsMacOS() ? "m" : "l";

    /// <summary>TINYSTEAM_CONNECT_TIMEOUT: how long SteamKit may take to connect to a CM.</summary>
    private static readonly int s_connectTimeoutSeconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_CONNECT_TIMEOUT", 10), 1, 120);

    /// <summary>
    /// How long the real client holds a ClientAuthList back after BeginAuthSession handed it a
    /// ticket, to gather the tickets of everyone joining in the same moment.
    /// </summary>
    private const int AuthListDelayMilliseconds = 1000;

    /// <summary>How often the real client looks for users that connected with a connect blob and that Steam has not ruled on.</summary>
    private const int VerdictCheckMilliseconds = 10_000;

    /// <summary>TINYSTEAM_TRACE_MSGS=1 logs every message Steam sends, for investigating protocol questions.</summary>
    private static readonly bool s_traceMessages = Runtime.GetEnvInt("TINYSTEAM_TRACE_MSGS", 0) != 0;

    private readonly GameServerSession _owner;
    private readonly uint _appId;
    private readonly SteamClient _client;
    private readonly SteamGameServer _gameServer;
    private readonly CmServerList _serverList = CmServerList.Instance;
    private Action<string, string>? _logListener;
    private readonly BlockingCollection<Action> _inbox = [];
    private readonly Lock _startLock = new();
    private Thread? _thread;
    private volatile bool _stopping;
    private volatile bool _wantLogOn;
    private volatile bool _retryRequested;
    private string? _logOnToken;

    /// <summary>How many pieces of work wait for the pump thread. The offline checks watch it: a
    /// backend that was never started keeps what the session hands it.</summary>
    internal int PendingWork => _inbox.Count;

    // Pump-thread state.
    private Phase _phase;
    private ServerRecord? _currentServer;
    private int _failures;
    private long _phaseEnteredAt;
    private long _retryAt;
    private bool _logOnPending;

    /// <summary>
    /// Whether the attempt going on is settled with the engine already: one failed attempt is one
    /// SteamServerConnectFailure_t, however many of SteamKit's callbacks it ends in, and a logon
    /// that succeeded is not a failed attempt when its connection goes.
    /// </summary>
    private bool _attemptSettled;

    /// <summary>
    /// Steam refused the logon for good, by the real client's list (<see cref="IsFinalRefusal"/>):
    /// nothing more is tried until the engine asks for the logon again.
    /// </summary>
    private bool _gaveUp;

    /// <summary>True when disconnecting as a result of a clean engine LogOff(), so a server-side close is not penalized.</summary>
    private bool _disconnectingFromLogOff;

    /// <summary>All currently active BeginAuthSession tickets on this connection; ClientAuthList sends the full snapshot.</summary>
    private readonly OrderedDictionary<ulong, CMsgAuthTicket> _activeTickets = [];

    /// <summary>Every app id the engine began a session for: every ClientAuthList names them all.</summary>
    private readonly List<uint> _authApps = [];

    /// <summary>When the next ClientAuthList goes out, on the pump's clock; -1 while none waits.</summary>
    private long _authListDueAt = -1;

    /// <summary>Exposes the scheduled auth-list send deadline for offline checks.</summary>
    internal long AuthListDueAt => _authListDueAt;

    /// <summary>Exposes the current retry deadline for offline checks.</summary>
    internal long RetryAt => _retryAt;

    /// <summary>message_sequence of the last ClientAuthList. The real client counts from one.</summary>
    private uint _authListSequence;

    /// <summary>The highest ticket_sequence Steam has answered with, which the real client reports back as last_request_seq_from_server.</summary>
    private uint _lastAuthSequenceFromServer;

    /// <summary>When the pump next looks for users Steam has not ruled on.</summary>
    private long _nextVerdictCheckAt;

    public SteamBackend(GameServerSession owner, uint appId)
    {
        _owner = owner;
        _appId = appId;

        // TCP preferred with WebSocket fallback so the server keeps working even behind strict
        // firewalls or if legacy netfilter CM listings shrink. The CM list is ours (CmServerList):
        // SteamKit must not query the Web API itself on the pump thread.
        SteamConfiguration configuration = SteamConfiguration.Create(b => b
            .WithDirectoryFetch(false)
            .WithProtocolTypes(CmServerList.SupportedProtocols)
            .WithConnectionTimeout(TimeSpan.FromSeconds(s_connectTimeoutSeconds))
            .WithServerListProvider(CmServerList.Instance));

        _client = new SteamClient(configuration);
        // A refresh that completes later installs its list through the inbox, on the pump thread.
        _serverList.Updated += OnServerListUpdated;
        // The constructor registers SteamKit's own handlers (SteamUser, SteamGameServer, ...).
        _gameServer = _client.GetRequiredHandler<SteamGameServer>();
        _client.AddHandler(this);

        if (Runtime.LoggingEnabled)
        {
            // SteamKit's log is process-wide: the listener has to go again when this backend stops,
            // or the next session logs every line twice.
            DebugLog.Enabled = true;
            _logListener = (category, message) => Runtime.Log($"[steamkit:{category}] {message}");
            DebugLog.AddListener(_logListener);
        }

        Runtime.Log($"Steam: connect timeout {s_connectTimeoutSeconds}s, connect budget {s_connectBudgetMilliseconds / 1000}s, logon budget {s_logOnBudgetMilliseconds / 1000}s, retry cap {SteamProtocolMapper.RetryMaxSeconds}s");
    }

    // ---------------------------------------------------------------------------------------
    // Called from the engine's threads
    // ---------------------------------------------------------------------------------------

    public void Start()
    {
        lock (_startLock)
        {
            if (_stopping || _thread != null)
            {
                return;
            }

            _thread = new Thread(Run) { IsBackground = true, Name = "TinySteamClient pump" };
            _thread.Start();
        }

        // Off the pump thread: the logon does not wait for this.
        CmServerList.Instance.StartRefresh();
    }

    private void OnServerListUpdated()
    {
        IReadOnlyCollection<ServerRecord> records = _serverList.Current;
        DateTime at = _serverList.LastServerListRefresh;
        // A refresh that lands after this backend stopped is dropped: the list itself is in the
        // provider every session shares, and the next one picks it up.
        TrySubmit(() => _client.Servers.ReplaceList(records, writeProvider: false, at));
    }

    public void SetWantLogOn(bool value, string? token = null)
    {
        Volatile.Write(ref _logOnToken, value ? token : null);
        _wantLogOn = value;
        if (value)
        {
            // The timers belong to the pump thread: it picks this up on its next round.
            _retryRequested = true;
        }

        // Wake the pump immediately when it is running and waiting on the inbox.
        if (Volatile.Read(ref _thread) != null)
        {
            TrySubmit(static () => { });
        }
    }

    internal uint CurrentLogOnAppId()
    {
        uint appId = _owner.ResolveAppId();
        return appId != 0 ? appId : _appId;
    }

    internal string? CurrentLogOnToken => Volatile.Read(ref _logOnToken);

    /// <summary>
    /// Queues work for the pump thread and reports whether it was queued. False once this backend
    /// is shutting down: the inbox is closed and the pump will not run it.
    /// </summary>
    /// <remarks>
    /// The engine hands work over at any moment, including while the session is being released, so
    /// a closed inbox is a normal answer and not an exception - the caller undoes what it did
    /// instead of catching. The collection is unbounded, so the add never waits for the pump.
    /// </remarks>
    private bool TrySubmit(Action work)
    {
        try
        {
            _inbox.Add(work);
            return true;
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding() got there first. ObjectDisposedException, the other way an add can
            // fail here, is one of these.
            return false;
        }
    }

    /// <summary>
    /// A user that connected with a connect blob. GSUserPlaying tells Steam of it at once while
    /// Steam is on the line; off the line it is the GSPlayerList after the next logon that does.
    /// </summary>
    public bool SubmitConnect(ulong steamId, uint ip, byte[] token)
    {
        return TrySubmit(() => SendUserPlaying(steamId, ip, token));
    }

    /// <summary>A user that connected with a connect blob left: GSDisconnectNotice tells Steam.</summary>
    public bool SubmitDisconnect(ulong steamId) => TrySubmit(() => SendUserDisconnect(steamId));

    /// <summary>
    /// A ticket handed to BeginAuthSession. It goes out in the next ClientAuthList, which the real
    /// client holds back a second to gather more; Steam expects the ticket back verbatim, with
    /// its CRC.
    /// </summary>
    public bool SubmitRawTicket(ulong steamId, byte[] ticket, uint app)
    {
        return TrySubmit(() => QueueAuthTicket(steamId, ticket, app, Environment.TickCount64));
    }

    /// <summary>Removes an ended auth session from the active ClientAuthList snapshot.</summary>
    public bool SubmitCancelAuthTicket(ulong steamId)
    {
        return TrySubmit(() => CancelAuthTicket(steamId, Environment.TickCount64));
    }

    public bool RequestGroupStatus(ulong user, ulong group)
    {
        return TrySubmit(() =>
        {
            ClientMsg<MsgGSGetUserGroupStatus> request = new()
            {
                Body = { SteamIdUser = new SteamID(user), SteamIdGroup = new SteamID(group) },
            };
            _client.Send(request);
        });
    }

    /// <summary>
    /// Takes the server off the master server's list, for an engine that stops advertising while
    /// the session is logged on: what the real client does in SetAdvertiseServerActive(false).
    /// The message names nothing, Steam knows the connection it comes on - so its body is empty.
    /// </summary>
    public bool RemoveFromMasterServer() => TrySubmit(SendGameServerRemove);

    /// <summary>
    /// Logs off if needed, then stops the pump. The caller waits for a moment, not for the
    /// network: a pump that is in the middle of a connection attempt is left to finish on its
    /// own (SteamKit gives a connect ten seconds), and this returns without it.
    /// </summary>
    public void Shutdown()
    {
        _wantLogOn = false;

        // Whatever becomes of the pump thread, this backend takes no more work: from here on
        // TrySubmit answers false. Done before the early return below as well, so that a backend
        // that was built but never started refuses work just the same.
        _inbox.CompleteAdding();
        _serverList.Updated -= OnServerListUpdated;

        Thread? worker;
        lock (_startLock)
        {
            _stopping = true;
            worker = _thread;
        }

        if (worker == null)
        {
            RemoveLogListener();
            return;
        }

        _serverList.CancelRefresh();
        if (worker == Thread.CurrentThread)
        {
            return;
        }

        // An idle pump is out within one round and the logoff grace. Anything still running after
        // that finishes in the background: calling client.Disconnect() from here instead would
        // make the engine wait out the connection attempt it is trying to abandon.
        worker.Join(TimeSpan.FromSeconds(2));

        lock (_startLock)
        {
            _thread = null;
        }
    }

    private void RemoveLogListener()
    {
        Action<string, string>? listener = Interlocked.Exchange(ref _logListener, null);
        if (listener != null)
        {
            DebugLog.RemoveListener(listener);
        }
    }

    // ---------------------------------------------------------------------------------------
    // Pump thread
    // ---------------------------------------------------------------------------------------

    private void Run()
    {
        try
        {
            while (!_stopping)
            {
                bool worked = Drain();
                try
                {
                    CallbackMsg? callback = _client.GetCallback();
                    if (callback != null)
                    {
                        HandleCallback(callback);
                        worked = true;
                    }
                }
                catch (Exception e)
                {
                    Runtime.Log("Steam callback failed: " + e);
                }

                try
                {
                    Tick();
                }
                catch (Exception e)
                {
                    Runtime.Log("Steam tick failed: " + e);
                }

                if (!worked && !_stopping)
                {
                    int waitMs = _phase == Phase.Idle && !_wantLogOn
                        ? IdlePumpIntervalMilliseconds
                        : PumpIntervalMilliseconds;
                    if (_inbox.TryTake(out Action? next, waitMs))
                    {
                        RunWork(next);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Runtime.Log($"Steam pump crashed: {e}");
        }
        finally
        {
            if (_phase is Phase.LoggedOn or Phase.LoggingOff)
            {
                // Give the logoff a moment to be acknowledged, as the real client does. When the
                // engine already asked for a logoff, the request is out and only the reply is pending.
                if (_phase == Phase.LoggedOn)
                {
                    _gameServer.LogOff();
                }

                long deadline = Environment.TickCount64 + LogOffGraceMilliseconds;
                while (_phase != Phase.Idle && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(20);
                    Drain();
                    CallbackMsg? callback;
                    while ((callback = _client.GetCallback()) != null)
                    {
                        HandleCallback(callback);
                    }
                }
            }

            _client.Disconnect();
            RemoveLogListener();

            Runtime.Log("Steam pump stopped");
        }
    }

    private bool Drain()
    {
        bool worked = false;
        while (_inbox.TryTake(out Action? action))
        {
            RunWork(action);
            worked = true;
        }

        return worked;
    }

    private static void RunWork(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Runtime.Log($"Steam queued work failed: {e}");
        }
    }

    private void Tick() => TickAt(Environment.TickCount64);

    internal void TickAt(long now)
    {
        if (_retryRequested)
        {
            // A LogOn from the engine starts over, also after a refusal that was taken for good.
            _retryRequested = false;
            _retryAt = 0;
            _gaveUp = false;
        }

        // The real client's ten-second look for users Steam has not ruled on runs whatever the logon state is.
        if (now >= _nextVerdictCheckAt)
        {
            _nextVerdictCheckAt = now + VerdictCheckMilliseconds;
            _owner.ReportStalledVerdicts();
        }

        if (!_wantLogOn)
        {
            switch (_phase)
            {
                case Phase.LoggedOn:
                    BeginLogOff(now);
                    break;
                case Phase.LoggingOff when now - _phaseEnteredAt > LogOffGraceMilliseconds:
                    BeginDisconnect(now, fromLogOff: true);
                    break;
                case Phase.Connecting or Phase.Connected:
                    BeginDisconnect(now, fromLogOff: false);
                    break;
                case Phase.Disconnecting when now - _phaseEnteredAt > LogOffGraceMilliseconds && !_client.IsConnected:
                    _phase = Phase.Idle;
                    _disconnectingFromLogOff = false;
                    break;
            }

            return;
        }

        switch (_phase)
        {
            case Phase.LoggingOff when now - _phaseEnteredAt > LogOffGraceMilliseconds:
                // The engine logged on again before Steam had closed the connection of the logoff.
                // It is closed here, as after any logoff, and the logon starts over.
                BeginDisconnect(now, fromLogOff: true);
                break;

            case Phase.Disconnecting when now - _phaseEnteredAt > LogOffGraceMilliseconds && !_client.IsConnected:
                // Safety valve if SteamKit already considers the connection closed and will not emit DisconnectedCallback.
                _phase = Phase.Idle;
                _disconnectingFromLogOff = false;
                break;

            case Phase.Idle when !_gaveUp && now >= _retryAt:
                BeginAttempt();
                _currentServer = PickServer();
                Runtime.Log($"Steam: connecting{(_currentServer != null ? " to " + ServerMemory.Describe(_currentServer) : "")}");
                _client.Connect(_currentServer);
                _phase = Phase.Connecting;
                _phaseEnteredAt = now;
                break;

            case Phase.Connecting when !_attemptSettled && now - _phaseEnteredAt > s_connectBudgetMilliseconds:
                // No CM was reached within the budget: a connection that did not come about.
                ReportFailure(EResult.NoConnection, now: now);
                BeginDisconnect(now, fromLogOff: false);
                break;

            case Phase.Connected when !_gaveUp && !_logOnPending && !_attemptSettled && now >= _retryAt:
                BeginLogOn(now);
                break;

            case Phase.Connected when _logOnPending && !_attemptSettled && now - _phaseEnteredAt > s_logOnBudgetMilliseconds:
                // Steam has not answered the logon within the budget. The attempt is given up on
                // as one whose connection was lost.
                _logOnPending = false;
                ReportFailure(EResult.NoConnection, now: now);
                BeginDisconnect(now, fromLogOff: false);
                break;

            case Phase.LoggedOn:
                if (_owner.TakeHeartbeatRequest())
                {
                    SendHeartbeat();
                }

                if (_authListDueAt >= 0 && now >= _authListDueAt)
                {
                    _authListDueAt = -1;
                    SendAuthList();
                }

                break;
        }
    }

    private void BeginDisconnect(long now, bool fromLogOff)
    {
        _logOnPending = false;
        _disconnectingFromLogOff = fromLogOff;
        _phase = Phase.Disconnecting;
        _phaseEnteredAt = now;
        _client.Disconnect();
    }

    private void BeginLogOn(long now)
    {
        uint appId = CurrentLogOnAppId();
        string? token = Volatile.Read(ref _logOnToken);
        _logOnPending = true;
        _phaseEnteredAt = now;
        if (!string.IsNullOrEmpty(token))
        {
            Runtime.Log($"Steam: logging on with login token for app {appId}");
            _gameServer.LogOn(new SteamGameServer.LogOnDetails { AppID = appId, Token = token });
        }
        else
        {
            Runtime.Log($"Steam: logging on anonymously for app {appId}");
            _gameServer.LogOnAnonymous(appId);
        }
    }

    /// <summary>
    /// The engine asked to leave. Its LogOff has cleared the logon of the session already, as the
    /// real client's does; the logon is still reported as ended, with OK, and any active auth
    /// sessions are notified that Steam is gone.
    /// </summary>
    /// <remarks>Apart from telling Steam, so that the checks can end a logon the way the pump does.</remarks>
    internal void BeginLogOff() => BeginLogOff(Environment.TickCount64);

    private void BeginLogOff(long now)
    {
        _logOnPending = false;
        _phase = Phase.LoggingOff;
        _phaseEnteredAt = now;
        DropActiveTickets();
        _owner.OnLoggedOff(EResult.OK);
        _gameServer.LogOff();
    }

    /// <summary>The next CM to try: one that has not failed recently, if the list offers any.</summary>
    private ServerRecord? PickServer()
    {
        try
        {
            // In memory already, see CmServerList: this never waits on the network.
            return ServerMemory.Pick(_client.Servers.GetAllEndPoints());
        }
        catch (Exception e)
        {
            Runtime.Log("Steam: could not choose a CM, leaving it to SteamKit: " + e.Message);
            return null;
        }
    }

    /// <summary>Forwards to <see cref="SteamProtocolMapper.RetryDelayMilliseconds"/>.</summary>
    internal static long RetryDelayMilliseconds(int failures) => SteamProtocolMapper.RetryDelayMilliseconds(failures);

    /// <param name="refused">Steam answered the logon with an error, so the server itself is fine.</param>
    private void ReportFailure(EResult result, bool refused = false, long? now = null)
    {
        // One attempt, one report: the disconnect that follows a refused logon is not a second one.
        _attemptSettled = true;

        // The real client goes on trying after a connection that did not come about, and after
        // every refusal but those on its list; the engine hears of each failure as it happens.
        _gaveUp = refused && IsFinalRefusal(result, _failures);
        _failures++;
        if (_currentServer != null && !refused)
        {
            ServerMemory.MarkBad(_currentServer);
        }

        _retryAt = (now ?? Environment.TickCount64) + RetryDelayMilliseconds(_failures);
        _owner.OnLogOnAttemptFailed(result, stillRetrying: !_gaveUp);
        Runtime.Log($"Steam: attempt {_failures} failed with {Describe(result)}{(_gaveUp ? "; not trying again until the engine logs on" : string.Empty)}");
    }

    internal static bool IsFinalRefusal(EResult result, int attempts) => SteamProtocolMapper.IsFinalRefusal(result, attempts);

    internal static EResult RefusalOf(EResult result, EResult extended) => SteamProtocolMapper.RefusalOf(result, extended);

    internal static string Describe(EResult result) => SteamProtocolMapper.Describe(result);

    private void HandleCallback(CallbackMsg callback)
    {
        long now = Environment.TickCount64;
        switch (callback)
        {
            case SteamClient.ConnectedCallback:
                OnConnected(now);
                break;

            case SteamClient.DisconnectedCallback disconnected:
                OnDisconnected(now, disconnected.UserInitiated);
                break;

            case SteamUser.LoggedOnCallback logOn:
                if (logOn.Result == EResult.OK && logOn.CellID != 0)
                {
                    _serverList.SetCellId(logOn.CellID);
                }

                EResult result = RefusalOf(logOn.Result, logOn.ExtendedResult);
                OnLoggedOn(now, result, logOn.ClientSteamID?.ConvertToUInt64() ?? 0, SteamProtocolMapper.ToUInt32(logOn.PublicIP), logOn.IPCountryCode ?? string.Empty);
                break;

            case SteamUser.LoggedOffCallback loggedOff:
                OnLoggedOff(now, loggedOff.Result);
                break;

            case SteamGameServer.StatusReplyCallback policy:
                // GSPolicyResponse_t for every answer, as the real client's handler posts it.
                _owner.OnPolicyResponse(policy.IsSecure);
                break;
        }
    }

    // ---------------------------------------------------------------------------------------
    // What the pump makes of SteamKit's callbacks. Without SteamKit's types, so that the offline
    // checks can drive them on a backend that was never started. Pump-thread state throughout.
    // ---------------------------------------------------------------------------------------

    /// <summary>An attempt begins. Apart from reaching for a CM, so that the checks can begin one.</summary>
    internal void BeginAttempt()
    {
        _attemptSettled = false;
        _disconnectingFromLogOff = false;
    }

    /// <summary>Starts a connecting attempt at <paramref name="now"/> without opening a socket, for offline checks.</summary>
    internal void BeginConnectingForTest(long now, ServerRecord? server = null)
    {
        BeginAttempt();
        _currentServer = server;
        _phase = Phase.Connecting;
        _phaseEnteredAt = now;
    }

    internal void OnConnected(long now)
    {
        Runtime.Log("Steam: connected to a CM");
        _phase = Phase.Connected;
        _phaseEnteredAt = now;
        _retryAt = 0;
        if (_wantLogOn)
        {
            BeginLogOn(now);
        }
    }

    internal void OnDisconnected(long now, bool userInitiated)
    {
        bool wasLoggingOff = _phase == Phase.LoggingOff || (_phase == Phase.Disconnecting && _disconnectingFromLogOff);
        bool wasLoggedOn = _phase is Phase.LoggedOn or Phase.LoggingOff;
        _logOnPending = false;
        _disconnectingFromLogOff = false;
        _phase = Phase.Idle;
        if (!userInitiated || wasLoggedOn)
        {
            Runtime.Log($"Steam: disconnected (initiated by us: {userInitiated})");
        }

        if (!userInitiated && !wasLoggingOff && _currentServer != null)
        {
            ServerMemory.MarkBad(_currentServer);
        }

        DropActiveTickets();

        if (wasLoggedOn)
        {
            // A connection lost while logged on is SteamServersDisconnected_t, with NoConnection
            // (or OK if the engine had already requested LogOff() before BeginLogOff ran).
            EResult reason = (wasLoggingOff || !_wantLogOn) ? EResult.OK : EResult.NoConnection;
            _owner.OnLoggedOff(reason);

            // The disconnect of a logoff the engine asked for is no failure to wait out, whichever
            // side closed the connection: with a logon asked for behind it, the next attempt is at once.
            if (_wantLogOn && !userInitiated && !wasLoggingOff)
            {
                _failures++;
                _retryAt = now + RetryDelayMilliseconds(_failures);
            }
        }
        else if (_wantLogOn && !userInitiated && !wasLoggingOff && !_attemptSettled)
        {
            // A connection that did not come about: NoConnection, and the attempts go on.
            ReportFailure(EResult.NoConnection, now: now);
        }
    }

    /// <param name="steamId">The SteamID the logon was granted; 0 when it was refused.</param>
    internal void OnLoggedOn(long now, EResult result, ulong steamId, uint publicIp, string country)
    {
        _logOnPending = false;
        if (result == EResult.OK)
        {
            if (_currentServer != null)
            {
                ServerMemory.MarkGood(_currentServer);
            }

            _failures = 0;
            _attemptSettled = true;
            _phase = Phase.LoggedOn;
            _phaseEnteredAt = now;
            Runtime.Log($"Steam: logged on, game server SteamID {new SteamID(steamId)} public IP {publicIp.ToIPv4String()}");
            _owner.OnLogOnSucceeded(steamId, publicIp, country);

            // What the real client sends from its SteamServersConnected handler, and from nowhere else.
            SendStatus();
            SendConnectedUsers();
        }
        else
        {
            Runtime.Log($"Steam: logon refused: {Describe(result)}");
            ReportFailure(result, refused: true, now: now);
            BeginDisconnect(now, fromLogOff: false);
        }
    }

    /// <summary>Steam logged the server off: it was logged on, so the engine is told that and no more.</summary>
    internal void OnLoggedOff(long now, EResult result)
    {
        _logOnPending = false;
        Runtime.Log($"Steam: logged off by Steam: {Describe(result)}");

        DropActiveTickets();

        // The real client still counts as logged on until the connection is gone after a logoff,
        // so what it reports is SteamServersDisconnected_t and not SteamServerConnectFailure_t; it
        // reconnects on its own unless the result is one it does not reconnect after.
        _owner.OnLoggedOff(result);
        _gaveUp = IsFinalRefusal(result, _failures);
        if (_wantLogOn && !_gaveUp)
        {
            _failures++;
            _retryAt = now + RetryDelayMilliseconds(_failures);
        }

        BeginDisconnect(now, fromLogOff: false);
    }

    /// <summary>
    /// The logon status, GSServerType: what the real client sends from its SteamServersConnected
    /// handler, once per logon and from nowhere else. It tells Steam what kind of server this is;
    /// the listing in the server browser comes from the heartbeats.
    /// </summary>
    private void SendStatus()
    {
        ServerStatus status = _owner.CaptureStatus();
        SteamGameServer.StatusDetails details = DescribeStatus(status, OperatingSystem.IsLinux());
        _gameServer.SendStatus(details);
        string named = details.QueryPort == status.QueryPort ? string.Empty : $" (the engine named {status.QueryPort})";
        Runtime.Log($"Steam: -> GSServerType: flags 0x{(uint)details.ServerFlags:X}, game port {details.Port}, query port {details.QueryPort}{named}");
    }

    /// <summary>
    /// GSPlayerList, right behind it: the users that connected by a connect blob while Steam was
    /// not on the line. Steam has not been told they are playing, as it is told of each one at
    /// the time while it is. Nothing goes out when there are none, as in the real client.
    /// </summary>
    private void SendConnectedUsers()
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            return;
        }

        (ulong SteamId, uint Ip, byte[] Token)[] users = _owner.CaptureConnectedUsers();
        if (users.Length == 0)
        {
            return;
        }

        ClientMsgProtobuf<CMsgGSPlayerList> list = new(EMsg.GSPlayerList, SteamKitProtobuf.Model);
        foreach ((ulong steamId, uint ip, byte[] token) in users)
        {
            list.Body.players.Add(new CMsgGSPlayerList.Player
            {
                steam_id = steamId,
                token = token,
                public_ip = new CMsgIPAddress { v4 = ip },
            });
        }

        _client.Send(list);
        Runtime.Log($"Steam: -> GSPlayerList: {users.Length} user(s)");
    }

    /// <summary>
    /// The heartbeat, AMGameServerUpdate: the one thing that puts a server on the master server's
    /// list and keeps it there. The session has already counted this one as sent, as the real
    /// client counts its whether or not the send comes to anything.
    /// </summary>
    private void SendHeartbeat()
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            Runtime.Log("Steam: heartbeat dropped, not logged on");
            return;
        }

        ClientMsgProtobuf<CMsgGameServerData> update = new(EMsg.AMGameServerUpdate, SteamKitProtobuf.Model);
        DescribeHeartbeat(update.Body, _owner.CaptureHeartbeat(), s_os);
        _client.Send(update);
        Runtime.Log($"Steam: -> AMGameServerUpdate: revision {update.Body.revision}, app {update.Body.app_id}, {update.Body.players.Count} player(s), "
            + $"game port {update.Body.game_port}, query port {update.Body.query_port}");
    }

    internal static uint AdvertisedQueryPort(ushort gamePort, ushort queryPort, ushort spectatorPort)
        => SteamProtocolMapper.AdvertisedQueryPort(gamePort, queryPort, spectatorPort);

    internal static SteamGameServer.StatusDetails DescribeStatus(in ServerStatus status, bool linux)
        => SteamProtocolMapper.DescribeStatus(in status, linux);

    internal static void DescribeHeartbeat(CMsgGameServerData data, HeartbeatStatus status, string os)
        => SteamProtocolMapper.DescribeHeartbeat(data, status, os);

    private void SendGameServerRemove()
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            Runtime.Log("Steam: server removal dropped, not logged on");
            return;
        }

        ClientMsgProtobuf<CMsgGameServerRemove> remove = new(EMsg.AMGameServerRemove, SteamKitProtobuf.Model);
        _client.Send(remove);
        Runtime.Log("Steam: -> AMGameServerRemove");
    }

    /// <summary>
    /// GSUserPlaying, what the real client sends from SendUserConnectAndAuthenticate while it is
    /// logged on: who is playing, where the user connected from, and the user's game connect
    /// token - the token alone, not the certificate behind it; Steam judges the token.
    /// </summary>
    private void SendUserPlaying(ulong steamId, uint ip, byte[] token)
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            // Off the line nothing is sent; the user is in the GSPlayerList that follows the next logon.
            Runtime.Log($"Steam: GSUserPlaying for {steamId} waits for a logon");
            return;
        }

        ClientMsgProtobuf<CMsgGSUserPlaying> playing = new(EMsg.GSUserPlaying, SteamKitProtobuf.Model);
        playing.Body.steam_id = steamId;
        playing.Body.token = token;
        playing.Body.public_ip = new CMsgIPAddress { v4 = ip };
        _client.Send(playing);
        Runtime.Log($"Steam: -> GSUserPlaying: {steamId}, token {token.Length} bytes");
    }

    /// <summary>
    /// GSDisconnectNotice, what the real client sends from SendUserDisconnect for a user that
    /// connected with a connect blob: Steam is to stop counting the user as playing here.
    /// </summary>
    private void SendUserDisconnect(ulong steamId)
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            return;
        }

        ClientMsgProtobuf<CMsgGSDisconnectNotice> notice = new(EMsg.GSDisconnectNotice, SteamKitProtobuf.Model);
        notice.Body.steam_id = steamId;
        _client.Send(notice);
        Runtime.Log($"Steam: -> GSDisconnectNotice: {steamId}");
    }

    /// <summary>
    /// A ticket as the real client's BeginAuthSession enters it for its ClientAuthList: a session
    /// that is new (estate 1), with no result yet, for the pipe the engine was handed, and of the
    /// type BeginAuthSession hands over. The send is held back by <see cref="AuthListDelayMilliseconds"/>
    /// from the first change in a batch so bursts coalesce without starving under continuous joins.
    /// </summary>
    internal void QueueAuthTicket(ulong steamId, byte[] ticket, uint app, long now)
    {
        if (_phase != Phase.LoggedOn)
        {
            _owner.OnTicketDropped(steamId);
            return;
        }

        _activeTickets[steamId] = new CMsgAuthTicket
        {
            estate = 1,
            eresult = 0xFFFFFFFF,
            steamid = steamId,
            gameid = app,
            h_steam_pipe = (uint)_owner.Pipe,
            ticket_crc = Crc32.HashToUInt32(ticket),
            ticket = ticket,
            ticket_type = 3,
        };

        if (!_authApps.Contains(app))
        {
            _authApps.Add(app);
        }

        if (_authListDueAt < 0)
        {
            _authListDueAt = now + AuthListDelayMilliseconds;
        }
    }

    internal void CancelAuthTicket(ulong steamId, long now)
    {
        if (_activeTickets.Remove(steamId) && _phase == Phase.LoggedOn && _authListDueAt < 0)
        {
            _authListDueAt = now + AuthListDelayMilliseconds;
        }
    }

    /// <summary>Builds the full-snapshot CMsgClientAuthList payload representing all active sessions.</summary>
    internal CMsgClientAuthList BuildAuthList()
    {
        CMsgClientAuthList body = new()
        {
            tokens_left = 0,
            last_request_seq_from_server = Volatile.Read(ref _lastAuthSequenceFromServer),
            message_sequence = ++_authListSequence,
        };
        foreach (CMsgAuthTicket ticket in _activeTickets.Values)
        {
            body.tickets.Add(ticket);
        }

        body.app_ids.AddRange(_authApps);
        return body;
    }

    private void DropActiveTickets()
    {
        _authListDueAt = -1;
        if (_activeTickets.Count == 0)
        {
            return;
        }

        Runtime.Log($"Steam: {_activeTickets.Count} active auth ticket(s) dropped, not logged on");
        ulong[] dropped = [.. _activeTickets.Keys];
        _activeTickets.Clear();
        foreach (ulong steamId in dropped)
        {
            _owner.OnTicketDropped(steamId);
        }
    }

    /// <summary>
    /// The message a game server sends to have Steam judge all currently active auth tickets.
    /// ClientAuthList is a full state snapshot (not an incremental delta), so active tickets remain
    /// tracked until EndAuthSession or disconnect.
    /// </summary>
    private void SendAuthList()
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            DropActiveTickets();
            return;
        }

        CMsgClientAuthList snapshot = BuildAuthList();
        ClientMsgProtobuf<CMsgClientAuthList> auth = new(EMsg.ClientAuthList, SteamKitProtobuf.Model);
        auth.Body.tokens_left = snapshot.tokens_left;
        auth.Body.last_request_seq_from_server = snapshot.last_request_seq_from_server;
        auth.Body.message_sequence = snapshot.message_sequence;
        auth.Body.tickets.AddRange(snapshot.tickets);
        auth.Body.app_ids.AddRange(snapshot.app_ids);
        _client.Send(auth);
        Runtime.Log($"Steam: -> ClientAuthList: {snapshot.tickets.Count} ticket(s), sequence {snapshot.message_sequence}, type 3, game(s) [{string.Join(", ", _authApps)}]");
    }

    // ---------------------------------------------------------------------------------------
    // Steam messages without a SteamKit handler
    // ---------------------------------------------------------------------------------------

    public override void HandleMsg(IPacketMsg packetMsg)
    {
        if (s_traceMessages)
        {
            Runtime.Log($"Steam: <- {packetMsg.MsgType} ({(uint)packetMsg.MsgType}){(packetMsg.IsProto ? " proto" : "")}");
        }

        switch (packetMsg.MsgType)
        {
            case EMsg.ClientTicketAuthComplete:
                {
                    // Read here rather than through SteamKit's callback, which does not carry the
                    // owner. The real client reports the ticket's state to the game only once it
                    // has left its pending states, and keeps the highest sequence it has seen.
                    CMsgClientTicketAuthComplete body = new ClientMsgProtobuf<CMsgClientTicketAuthComplete>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: ticket auth complete for {body.steam_id}: {(EAuthSessionResponse)body.eauth_session_response} (state {body.estate}, sequence {body.ticket_sequence})");
                    UpdateLastAuthSequence(body.ticket_sequence);
                    _owner.OnTicketVerdict(body.steam_id, (EAuthSessionResponse)body.eauth_session_response, body.estate, body.owner_steam_id);
                    break;
                }

            case EMsg.ClientAuthListAck:
                {
                    // Steam's receipt of the tickets: the CRCs it now holds for this connection.
                    CMsgClientAuthListAck ack = new ClientMsgProtobuf<CMsgClientAuthListAck>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: ClientAuthListAck holds {ack.ticket_crc.Count} ticket(s): [{string.Join(", ", ack.ticket_crc.Select(crc => crc.ToString("X8")))}]");
                    break;
                }

            case EMsg.GSApprove:
                {
                    CMsgGSApprove body = new ClientMsgProtobuf<CMsgGSApprove>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: GSApprove {body.steam_id} (owner {body.owner_steam_id})");
                    _owner.OnClientApproved(body.steam_id, body.owner_steam_id);
                    break;
                }

            case EMsg.GSDeny:
                {
                    CMsgGSDeny body = new ClientMsgProtobuf<CMsgGSDeny>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: GSDeny {body.steam_id} reason {body.edeny_reason} '{body.deny_string}'");
                    _owner.OnClientDenied(body.steam_id, (EDenyReason)body.edeny_reason, body.deny_string);
                    break;
                }

            case EMsg.GSKick:
                {
                    CMsgGSKick body = new ClientMsgProtobuf<CMsgGSKick>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: GSKick {body.steam_id} reason {body.edeny_reason}");
                    _owner.OnClientKicked(body.steam_id, (EDenyReason)body.edeny_reason);
                    break;
                }

            case EMsg.GSDisconnectNotice:
                {
                    CMsgGSDisconnectNotice body = new ClientMsgProtobuf<CMsgGSDisconnectNotice>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: user {body.steam_id} lost its Steam connection");
                    break;
                }

            case EMsg.GameServerOutOfDate:
                {
                    CMsgGameServerOutOfDate body = new ClientMsgProtobuf<CMsgGameServerOutOfDate>(packetMsg, SteamKitProtobuf.Model).Body;
                    _owner.OnRestartRequested(body.message);
                    break;
                }

            case EMsg.GSGetUserGroupStatusResponse:
                {
                    MsgGSGetUserGroupStatusResponse body = new ClientMsg<MsgGSGetUserGroupStatusResponse>(packetMsg).Body;
                    _owner.OnGroupStatus(body.SteamIdUser.ConvertToUInt64(), body.SteamIdGroup.ConvertToUInt64(), body.ClanRelationship == EClanRelationship.Member, body.ClanRank is EClanRank.Owner or EClanRank.Officer);
                    break;
                }
        }
    }

    private void UpdateLastAuthSequence(uint sequence)
    {
        uint current = Volatile.Read(ref _lastAuthSequenceFromServer);
        while (sequence > current)
        {
            uint previous = Interlocked.CompareExchange(ref _lastAuthSequenceFromServer, sequence, current);
            if (previous == current)
            {
                break;
            }

            current = previous;
        }
    }
}
