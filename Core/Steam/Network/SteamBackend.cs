using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Net;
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

    private static readonly int[] s_retryDelaySeconds = [2, 5, 15, 30, 60, 120, 300];

    /// <summary>TINYSTEAM_RETRY_MAX: the longest wait between two attempts; the sequence above is cut off there.</summary>
    private static readonly int s_retryMaxSeconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_RETRY_MAX", 300), 1, 3600);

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

    /// <summary>The tickets handed to BeginAuthSession that have not gone out yet.</summary>
    private readonly List<CMsgAuthTicket> _pendingTickets = [];

    /// <summary>Every app id the engine began a session for: every ClientAuthList names them all.</summary>
    private readonly List<uint> _authApps = [];

    /// <summary>When the next ClientAuthList goes out, on the pump's clock; -1 while none waits.</summary>
    private long _authListDueAt = -1;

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

        // TCP only: no websocket upgrade and therefore no TLS stack to depend on. The CM list is
        // ours (CmServerList): SteamKit must not query the Web API itself, that would block the
        // pump thread for as long as the request takes.
        SteamConfiguration configuration = SteamConfiguration.Create(b => b
            .WithDirectoryFetch(false)
            .WithProtocolTypes(ProtocolTypes.Tcp)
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

        Runtime.Log($"Steam: connect timeout {s_connectTimeoutSeconds}s, connect budget {s_connectBudgetMilliseconds / 1000}s, logon budget {s_logOnBudgetMilliseconds / 1000}s, retry cap {s_retryMaxSeconds}s");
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

    public void SetWantLogOn(bool value)
    {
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
        return TrySubmit(() => QueueAuthTicket(steamId, ticket, app));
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

    private void Tick()
    {
        long now = Environment.TickCount64;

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
                    BeginLogOff();
                    break;
                case Phase.LoggingOff when now - _phaseEnteredAt > LogOffGraceMilliseconds:
                case Phase.Connecting or Phase.Connected:
                    _client.Disconnect();
                    break;
            }

            return;
        }

        switch (_phase)
        {
            case Phase.LoggingOff when now - _phaseEnteredAt > LogOffGraceMilliseconds:
                // The engine logged on again before Steam had closed the connection of the logoff.
                // It is closed here, as after any logoff, and the logon starts over.
                _client.Disconnect();
                break;

            case Phase.Idle when !_gaveUp && now >= _retryAt:
                BeginAttempt();
                _currentServer = PickServer();
                Runtime.Log($"Steam: connecting{(_currentServer != null ? " to " + ServerMemory.Describe(_currentServer) : "")}");
                _client.Connect(_currentServer);
                _phase = Phase.Connecting;
                _phaseEnteredAt = now;
                break;

            case Phase.Connecting when now - _phaseEnteredAt > s_connectBudgetMilliseconds:
                // No CM was reached within the budget: a connection that did not come about.
                ReportFailure(EResult.NoConnection);
                _client.Disconnect();
                break;

            case Phase.Connected when !_gaveUp && !_logOnPending && now >= _retryAt:
                BeginLogOn();
                break;

            case Phase.Connected when _logOnPending && now - _phaseEnteredAt > s_logOnBudgetMilliseconds:
                // Steam has not answered the logon within the budget. The attempt is given up on
                // as one whose connection was lost.
                ReportFailure(EResult.NoConnection);
                _client.Disconnect();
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

    private void BeginLogOn()
    {
        Runtime.Log($"Steam: logging on anonymously for app {_appId}");
        _logOnPending = true;
        _phaseEnteredAt = Environment.TickCount64;
        _gameServer.LogOnAnonymous(_appId);
    }

    /// <summary>
    /// The engine asked to leave. Its LogOff has cleared the logon of the session already, as the
    /// real client's does; the logon is still reported as ended, with OK, the way the real client
    /// reports it when the connection goes.
    /// </summary>
    /// <remarks>Apart from telling Steam, so that the checks can end a logon the way the pump does.</remarks>
    internal void BeginLogOff()
    {
        _logOnPending = false;
        _phase = Phase.LoggingOff;
        _phaseEnteredAt = Environment.TickCount64;
        _owner.OnLoggedOff(EResult.OK, engineAsked: true);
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

    /// <summary>
    /// How long to wait before the next attempt: the backoff for the failures so far, the one just
    /// reported included - two seconds after the first, five after the second, and so on - cut off
    /// at TINYSTEAM_RETRY_MAX.
    /// </summary>
    /// <param name="failures">How many attempts have failed by now, the one being reported included.</param>
    internal static long RetryDelayMilliseconds(int failures)
    {
        return Math.Min(s_retryDelaySeconds[Math.Clamp(failures - 1, 0, s_retryDelaySeconds.Length - 1)], s_retryMaxSeconds) * 1000L;
    }

    /// <param name="refused">Steam answered the logon with an error, so the server itself is fine.</param>
    private void ReportFailure(EResult result, bool refused = false)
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

        _retryAt = Environment.TickCount64 + RetryDelayMilliseconds(_failures);
        _owner.OnLogOnAttemptFailed(result, stillRetrying: !_gaveUp);
        Runtime.Log($"Steam: attempt {_failures} failed with {Describe(result)}{(_gaveUp ? "; not trying again until the engine logs on" : string.Empty)}");
    }

    /// <summary>
    /// Whether the real client gives up after this: it reconnects after any logon Steam refused
    /// and any logoff by Steam, but not after a result on its list - the refusals of an account
    /// and of a game server login token, RateLimitExceeded, and a few more besides. One entry
    /// comes with a condition, InvalidName, which it takes back once and never again. The last
    /// three have no name in SteamKit's EResult; the real client calls them Must agree to SSA,
    /// Client no longer supported and Signature check failed.
    /// </summary>
    /// <param name="attempts">How many attempts failed before this one.</param>
    internal static bool IsFinalRefusal(EResult result, int attempts) => result switch
    {
        EResult.InvalidName => attempts > 0,
        EResult.InvalidPassword or EResult.LoggedInElsewhere or EResult.InvalidProtocolVer or EResult.InvalidParam
            or EResult.AccessDenied or EResult.AccountNotFound or EResult.Revoked or EResult.Expired
            or EResult.IPNotFound or EResult.LogonSessionReplaced or EResult.AccountDisabled
            or EResult.PasswordRequiredToKickSession or EResult.AlreadyLoggedInElsewhere or EResult.PasswordUnset
            or EResult.ExternalAccountUnlinked or EResult.PSNTicketInvalid or EResult.ExternalAccountAlreadyLinked
            or EResult.AccountLogonDenied or EResult.InvalidLoginAuthCode or EResult.AccountLogonDeniedNoMail
            or EResult.ParentalControlRestricted or EResult.ExpiredLoginAuthCode or EResult.IPLoginRestrictionFailed
            or EResult.RateLimitExceeded or EResult.AccountLoginDeniedNeedTwoFactor or EResult.ItemDeleted
            or EResult.TwoFactorCodeMismatch or EResult.TimeNotSynced or EResult.GSLTDenied or EResult.GSOwnerDenied
            or EResult.GSLTExpired or (EResult)118 or (EResult)119 or (EResult)121 => true,
        _ => false,
    };

    /// <summary>
    /// What a logon comes to, the real client's way: it decides by the result, and a failure is
    /// reported with the extended result when the answer carries one. SteamKit leaves that at
    /// none when the answer does not.
    /// </summary>
    internal static EResult RefusalOf(EResult result, EResult extended)
    {
        return result != EResult.OK && (int)extended != 0 ? extended : result;
    }

    /// <summary>An EResult for the log: its name, and the number for a log read without the enum.</summary>
    internal static string Describe(EResult result)
    {
        return $"{result} ({(int)result})";
    }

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
                EResult result = RefusalOf(logOn.Result, logOn.ExtendedResult);
                OnLoggedOn(now, result, logOn.ClientSteamID?.ConvertToUInt64() ?? 0, ToUInt32(logOn.PublicIP), logOn.IPCountryCode ?? string.Empty);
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
    }

    internal void OnConnected(long now)
    {
        Runtime.Log("Steam: connected to a CM");
        _phase = Phase.Connected;
        _phaseEnteredAt = now;
        _retryAt = 0;
        if (_wantLogOn)
        {
            BeginLogOn();
        }
    }

    internal void OnDisconnected(long now, bool userInitiated)
    {
        bool wasLoggedOn = _phase is Phase.LoggedOn or Phase.LoggingOff;
        _logOnPending = false;
        _phase = Phase.Idle;
        if (!userInitiated || wasLoggedOn)
        {
            Runtime.Log($"Steam: disconnected (initiated by us: {userInitiated})");
        }

        if (!userInitiated && _currentServer != null)
        {
            ServerMemory.MarkBad(_currentServer);
        }

        if (wasLoggedOn)
        {
            // A connection lost while logged on is SteamServersDisconnected_t, with NoConnection;
            // the real client reconnects after it without another word to the engine.
            _owner.OnLoggedOff(EResult.NoConnection);

            // The disconnect of a logoff the engine asked for is no failure to wait out, whichever
            // side closed the connection: with a logon asked for behind it, the next attempt is at once.
            if (_wantLogOn && !userInitiated)
            {
                _failures++;
                _retryAt = now + RetryDelayMilliseconds(_failures);
            }
        }
        else if (_wantLogOn && !userInitiated && !_attemptSettled)
        {
            // A connection that did not come about: NoConnection, and the attempts go on.
            ReportFailure(EResult.NoConnection);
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
            _phase = Phase.Connected;
            _phaseEnteredAt = now;
            ReportFailure(result, refused: true);
            _client.Disconnect();
        }
    }

    /// <summary>Steam logged the server off: it was logged on, so the engine is told that and no more.</summary>
    internal void OnLoggedOff(long now, EResult result)
    {
        _logOnPending = false;
        _phase = Phase.Connected;
        _phaseEnteredAt = now;
        Runtime.Log($"Steam: logged off by Steam: {Describe(result)}");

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

        _client.Disconnect();
    }

    private static uint ToUInt32(IPAddress? address)
    {
        if (address == null || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return 0;
        }

        byte[] b = address.GetAddressBytes();
        return (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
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

    /// <summary>MASTERSERVERUPDATERPORT_USEGAMESOCKETSHARE of the SDK: server browser queries arrive on the game socket.</summary>
    private const ushort SharedQueryPort = 0xFFFF;

    /// <summary>
    /// The port server browsers are sent to: the query port the engine named, if it is one of the
    /// server's own. 0 and the shared-socket marker are answered with the game port, or with the
    /// spectator port of a server that has none: as it is, the marker would have every server
    /// browser query port 65535, and a server that never answers is never shown. The real client's
    /// own rule for a server without a FakeIP, which goes into the logon status and the heartbeat alike.
    /// </summary>
    internal static uint AdvertisedQueryPort(ushort gamePort, ushort queryPort, ushort spectatorPort)
    {
        return queryPort is >= 1 and <= SharedQueryPort - 1 ? queryPort : gamePort != 0 ? gamePort : spectatorPort;
    }

    /// <summary>
    /// What the logon status tells Steam, laid out the way the real client lays out its GSServerType.
    /// The server browser knows a server by nothing but the heartbeats and this: the master
    /// server hands out what they said, and a server browser shows only what answers it.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>The flags are the ones the engine handed InitGameServer - the real
    /// client stores them as they are - with the bits its own setters own: Dedicated,
    /// Passworded, and Linux on that platform. Nothing stands in for the advertising state:
    /// 0x20 (Private) is the LAN flag in the real client, which sends nothing at all until
    /// SetAdvertiseServerActive(true) (see <see cref="GameServerSession.TakeHeartbeatRequest"/>).</description></item>
    /// <item><description>The query port is <see cref="AdvertisedQueryPort"/>.</description></item>
    /// <item><description>No address. The field exists but is deprecated, and the real client
    /// leaves it out, so Steam lists the server under the address its connection comes from.
    /// The IP the engine names is the address of one of its own interfaces - behind NAT a LAN
    /// address - and is not where anyone on the internet would find the server.</description></item>
    /// </list>
    /// </remarks>
    internal static SteamGameServer.StatusDetails DescribeStatus(in ServerStatus status, bool linux)
    {
        EServerFlags flags = unchecked((EServerFlags)status.EngineFlags);
        if (status.Dedicated)
        {
            flags |= EServerFlags.Dedicated;
        }

        if (status.Passworded)
        {
            flags |= EServerFlags.Passworded;
        }

        if (linux)
        {
            flags |= EServerFlags.Linux;
        }

        return new SteamGameServer.StatusDetails
        {
            AppID = status.AppId,
            ServerFlags = flags,
            GameDirectory = status.GameDirectory,
            Port = status.GamePort,
            QueryPort = AdvertisedQueryPort(status.GamePort, status.QueryPort, status.SpectatorPort),
            Version = status.Version,
        };
    }

    /// <summary>
    /// What one heartbeat tells Steam, field for field as the real client fills CMsgGameServerData:
    /// everything the server browser shows of a server, with the players by SteamID, and the revision
    /// the description has reached.
    /// </summary>
    /// <remarks>
    /// The password and dedicated flags come off the same word the logon status sends as its
    /// flags, and the secure one is the BSecure() of the moment. The spectator server's name goes
    /// with its port or not at all. Left out are the fields of a server behind SDR and a FakeIP,
    /// which this module has neither of: fake_ip, sdr_ping_location.
    /// </remarks>
    internal static void DescribeHeartbeat(CMsgGameServerData data, HeartbeatStatus status, string os)
    {
        // The revision is what tells a server browser of a change at a glance; the real client leaves
        // it out for a game that asked for the strict legacy protocol.
        if (!GameServerSession.StrictLegacyProtocol)
        {
            data.revision = status.Revision;
        }

        data.query_port = AdvertisedQueryPort(status.GamePort, status.QueryPort, status.SpectatorPort);
        data.game_port = status.GamePort;
        data.spectator_port = status.SpectatorPort;
        data.server_name = status.ServerName;
        data.game_description = status.GameDescription;
        data.app_id = status.AppId;
        data.gamedir = status.GameDirectory;
        data.version = status.Version;
        data.product = status.Product;
        data.region = status.Region;
        data.max_players = unchecked((uint)status.MaxPlayers);
        data.bot_count = unchecked((uint)status.BotCount);
        data.password = status.Passworded;
        data.secure = status.Secure;
        data.dedicated = status.Dedicated;
        data.os = os;
        data.game_data = status.GameData;
        data.game_type = status.GameType;
        data.map = status.Map;

        if (status.SpectatorPort != 0)
        {
            data.spectator_server_name = status.SpectatorServerName;
        }

        foreach (ulong steamId in status.Players)
        {
            data.players.Add(new CMsgGameServerData.Player { steam_id = steamId });
        }
    }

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
    /// type BeginAuthSession hands over. The send is held back by <see cref="AuthListDelayMilliseconds"/>,
    /// and the delay starts again with every ticket.
    /// </summary>
    private void QueueAuthTicket(ulong steamId, byte[] ticket, uint app)
    {
        _pendingTickets.Add(new CMsgAuthTicket
        {
            estate = 1,
            eresult = 0xFFFFFFFF,
            steamid = steamId,
            gameid = app,
            h_steam_pipe = (uint)Runtime.HSteamPipe,
            ticket_crc = Crc32.HashToUInt32(ticket),
            ticket = ticket,
            ticket_type = 3,
        });

        if (!_authApps.Contains(app))
        {
            _authApps.Add(app);
        }

        _authListDueAt = Environment.TickCount64 + AuthListDelayMilliseconds;
    }

    /// <summary>
    /// The message a game server sends to have Steam judge the tickets it was handed. The real
    /// client names every app it began sessions for, counts its messages from one, and reports
    /// the highest sequence Steam has answered with.
    /// </summary>
    private void SendAuthList()
    {
        if (_phase != Phase.LoggedOn || !_client.IsConnected)
        {
            Runtime.Log($"Steam: {_pendingTickets.Count} ticket(s) dropped, not logged on");
            // Whoever waits for a verdict gets one: nobody is connected to Steam on their behalf
            // (k_EAuthSessionResponseUserNotConnectedToSteam).
            foreach (CMsgAuthTicket pending in _pendingTickets)
            {
                _owner.OnTicketDropped(pending.steamid);
            }

            _pendingTickets.Clear();
            return;
        }

        ClientMsgProtobuf<CMsgClientAuthList> auth = new(EMsg.ClientAuthList, SteamKitProtobuf.Model);
        auth.Body.tokens_left = (uint)_pendingTickets.Count;
        auth.Body.last_request_seq_from_server = Volatile.Read(ref _lastAuthSequenceFromServer);
        auth.Body.message_sequence = ++_authListSequence;
        auth.Body.tickets.AddRange(_pendingTickets);
        auth.Body.app_ids.AddRange(_authApps);
        _client.Send(auth);
        Runtime.Log($"Steam: -> ClientAuthList: {_pendingTickets.Count} ticket(s), sequence {_authListSequence}, type 3, game(s) [{string.Join(", ", _authApps)}]");
        _pendingTickets.Clear();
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
