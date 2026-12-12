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
    /// <summary>TINYSTEAM_CONNECT_BUDGET: how long a connection attempt may take before the pump gives up on it.</summary>
    private static readonly int s_connectBudgetMilliseconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_CONNECT_BUDGET", 30), 1, 600) * 1000;
    /// <summary>TINYSTEAM_LOGON_BUDGET: how long a logon may take before the pump gives up on it.</summary>
    private static readonly int s_logOnBudgetMilliseconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_LOGON_BUDGET", 30), 1, 600) * 1000;
    /// <summary>
    /// How long a logoff may wait for Steam's acknowledgement. The engine closes the Steam session
    /// on every map change, on its main thread, so this is kept short.
    /// </summary>
    private const int LogOffGraceMilliseconds = 300;
    /// <summary>Attempts that fail quietly before the engine is told once; retries continue regardless.</summary>
    private const int FailuresBeforeNotice = 3;
    private const int DefaultHeartbeatSeconds = 240;

    /// <summary>TINYSTEAM_CONNECT_TIMEOUT: how long SteamKit may take to connect to a CM.</summary>
    private static readonly int s_connectTimeoutSeconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_CONNECT_TIMEOUT", 10), 1, 120);

    private static readonly int[] RetryDelaySeconds = [2, 5, 15, 30, 60, 120, 300];

    /// <summary>TINYSTEAM_RETRY_MAX: the longest wait between two attempts; the sequence above is cut off there.</summary>
    private static readonly int s_retryMaxSeconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_RETRY_MAX", 300), 1, 3600);

    /// <summary>What goes into the ticket field for a legacy connect blob: 0 blob, 1 length-prefixed token, 2 token.</summary>
    private static readonly int s_ticketMode = Runtime.GetEnvInt("TINYSTEAM_TICKET_MODE", 0);
    private static readonly uint s_ticketType = unchecked((uint)Runtime.GetEnvInt("TINYSTEAM_TICKET_TYPE", 0));

    /// <summary>TINYSTEAM_TRACE_MSGS=1 logs every message Steam sends, for investigating protocol questions.</summary>
    private static readonly bool s_traceMessages = Runtime.GetEnvInt("TINYSTEAM_TRACE_MSGS", 0) != 0;

    private readonly GameServerSession owner;
    private readonly uint appId;
    private readonly SteamClient client;
    private readonly SteamGameServer gameServer;
    private readonly CmServerList serverList = CmServerList.Instance;
    private readonly Action<string, string>? logListener;
    private readonly BlockingCollection<Action> inbox = [];
    private readonly Lock startLock = new();
    private Thread? thread;
    private volatile bool stopping;
    private volatile bool wantLogOn;
    private volatile bool retryRequested;

    // Pump-thread state.
    private Phase phase;
    private ServerRecord? currentServer;
    private int failures;
    private long phaseEnteredAt;
    private long retryAt;
    private bool logOnPending;

    public SteamBackend(GameServerSession owner, uint appId)
    {
        this.owner = owner;
        this.appId = appId;

        // TCP only: no websocket upgrade and therefore no TLS stack to depend on. The CM list is
        // ours (CmServerList): SteamKit must not query the Web API itself, that would block the
        // pump thread for as long as the request takes.
        SteamConfiguration configuration = SteamConfiguration.Create(b => b
            .WithDirectoryFetch(false)
            .WithProtocolTypes(ProtocolTypes.Tcp)
            .WithConnectionTimeout(TimeSpan.FromSeconds(s_connectTimeoutSeconds))
            .WithServerListProvider(CmServerList.Instance));

        client = new SteamClient(configuration);
        // A refresh that completes later installs its list through the inbox, on the pump thread.
        serverList.Updated += OnServerListUpdated;
        // The constructor registers SteamKit's own handlers (SteamUser, SteamGameServer, ...).
        gameServer = client.GetRequiredHandler<SteamGameServer>();
        client.AddHandler(this);

        if (Runtime.LoggingEnabled)
        {
            // SteamKit's log is process-wide: the listener has to go again when this backend stops,
            // or the next session logs every line twice.
            DebugLog.Enabled = true;
            logListener = (category, message) => Runtime.Log($"[steamkit:{category}] {message}");
            DebugLog.AddListener(logListener);
        }

        Runtime.Log($"Steam: connect timeout {s_connectTimeoutSeconds}s, connect budget {s_connectBudgetMilliseconds / 1000}s, logon budget {s_logOnBudgetMilliseconds / 1000}s, retry cap {s_retryMaxSeconds}s");
    }

    // ---------------------------------------------------------------------------------------
    // Called from the engine's threads
    // ---------------------------------------------------------------------------------------

    public void Start()
    {
        lock (startLock)
        {
            if (thread != null)
            {
                return;
            }

            stopping = false;
            thread = new Thread(Run) { IsBackground = true, Name = "TinySteamClient pump" };
            thread.Start();
        }

        // Off the pump thread: the logon does not wait for this.
        CmServerList.Instance.StartRefresh();
    }

    private void OnServerListUpdated()
    {
        IReadOnlyCollection<ServerRecord> records = serverList.Current;
        DateTime at = serverList.LastServerListRefresh;
        // A refresh that lands after this backend stopped is dropped: the list itself is in the
        // provider every session shares, and the next one picks it up.
        TrySubmit(() => client.Servers.ReplaceList(records, writeProvider: false, at));
    }

    public void SetWantLogOn(bool value)
    {
        wantLogOn = value;
        if (value)
        {
            // The timers belong to the pump thread: it picks this up on its next round.
            retryRequested = true;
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
            inbox.Add(work);
            return true;
        }
        catch (InvalidOperationException)
        {
            // CompleteAdding() got there first. ObjectDisposedException, the other way an add can
            // fail here, is one of these.
            return false;
        }
    }

    public bool SubmitTicket(LegacyTicket ticket) => TrySubmit(() => SendLegacyTicket(ticket));

    /// <summary>Any ticket handed to BeginAuthSession: Steam expects it back verbatim with its CRC.</summary>
    public bool SubmitRawTicket(ulong steamId, byte[] ticket, uint app)
    {
        return TrySubmit(() => SendAuthList(new CMsgAuthTicket
        {
            steamid = steamId,
            gameid = app,
            ticket_crc = Crc32.HashToUInt32(ticket),
            ticket = ticket,
        }, app));
    }

    public bool RequestGroupStatus(ulong user, ulong group)
    {
        return TrySubmit(() =>
        {
            ClientMsg<MsgGSGetUserGroupStatus> request = new()
            {
                Body = { SteamIdUser = new SteamID(user), SteamIdGroup = new SteamID(group) },
            };
            client.Send(request);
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
        wantLogOn = false;

        // Whatever becomes of the pump thread, this backend takes no more work: from here on
        // TrySubmit answers false. Done before the early return below as well, so that a backend
        // that was built but never started refuses work just the same.
        inbox.CompleteAdding();
        serverList.Updated -= OnServerListUpdated;

        Thread? worker = thread;
        if (worker == null)
        {
            return;
        }

        stopping = true;
        serverList.CancelRefresh();
        if (worker == Thread.CurrentThread)
        {
            return;
        }

        // An idle pump is out within one round and the logoff grace. Anything still running after
        // that finishes in the background: calling client.Disconnect() from here instead would
        // make the engine wait out the connection attempt it is trying to abandon.
        worker.Join(TimeSpan.FromSeconds(2));

        lock (startLock)
        {
            thread = null;
        }
    }

    // ---------------------------------------------------------------------------------------
    // Pump thread
    // ---------------------------------------------------------------------------------------

    private void Run()
    {
        try
        {
            while (!stopping)
            {
                bool worked = Drain();
                try
                {
                    CallbackMsg? callback = client.GetCallback();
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

                if (!worked)
                {
                    Thread.Sleep(PumpIntervalMilliseconds);
                }
            }
        }
        catch (Exception e)
        {
            Runtime.Log("Steam pump crashed: " + e);
        }
        finally
        {
            if (phase == Phase.LoggedOn || phase == Phase.LoggingOff)
            {
                // Give the logoff a moment to be acknowledged, as the real client does. When the
                // engine already asked for a logoff, the request is out and only the reply is pending.
                if (phase == Phase.LoggedOn)
                {
                    gameServer.LogOff();
                }

                long deadline = Environment.TickCount64 + LogOffGraceMilliseconds;
                while (phase != Phase.Idle && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(20);
                    Drain();
                    CallbackMsg? callback;
                    while ((callback = client.GetCallback()) != null)
                    {
                        HandleCallback(callback);
                    }
                }
            }

            client.Disconnect();
            if (logListener != null)
            {
                DebugLog.RemoveListener(logListener);
            }

            Runtime.Log("Steam pump stopped");
        }
    }

    private bool Drain()
    {
        bool worked = false;
        while (inbox.TryTake(out Action? action))
        {
            try
            {
                action();
                worked = true;
            }
            catch (Exception e)
            {
                Runtime.Log("Steam queued work failed: " + e);
            }
        }

        return worked;
    }

    private void Tick()
    {
        long now = Environment.TickCount64;

        if (retryRequested)
        {
            retryRequested = false;
            retryAt = 0;
        }

        if (!wantLogOn)
        {
            switch (phase)
            {
                case Phase.LoggedOn:
                    BeginLogOff();
                    break;
                case Phase.LoggingOff when now - phaseEnteredAt > LogOffGraceMilliseconds:
                case Phase.Connecting or Phase.Connected:
                    client.Disconnect();
                    break;
            }

            return;
        }

        switch (phase)
        {
            case Phase.Idle when now >= retryAt:
                currentServer = PickServer();
                Runtime.Log($"Steam: connecting{(currentServer != null ? " to " + ServerMemory.Describe(currentServer) : "")}");
                client.Connect(currentServer);
                phase = Phase.Connecting;
                phaseEnteredAt = now;
                break;

            case Phase.Connecting when now - phaseEnteredAt > s_connectBudgetMilliseconds:
                ReportFailure(EResult.Timeout);
                client.Disconnect();
                break;

            case Phase.Connected when !logOnPending && now >= retryAt:
                BeginLogOn();
                break;

            case Phase.Connected when logOnPending && now - phaseEnteredAt > s_logOnBudgetMilliseconds:
                ReportFailure(EResult.Timeout);
                client.Disconnect();
                break;

            case Phase.LoggedOn:
                if (owner.TakeStatusSendRequest())
                {
                    SendStatus();
                }

                break;
        }
    }

    private void BeginLogOn()
    {
        Runtime.Log($"Steam: logging on anonymously for app {appId}");
        logOnPending = true;
        phaseEnteredAt = Environment.TickCount64;
        gameServer.LogOnAnonymous(appId);
    }

    private void BeginLogOff()
    {
        logOnPending = false;
        phase = Phase.LoggingOff;
        phaseEnteredAt = Environment.TickCount64;
        owner.OnLoggedOff(EResult.OK);
        gameServer.LogOff();
    }

    /// <summary>The next CM to try: one that has not failed recently, if the list offers any.</summary>
    private ServerRecord? PickServer()
    {
        try
        {
            // In memory already, see CmServerList: this never waits on the network.
            return ServerMemory.Pick(client.Servers.GetAllEndPoints());
        }
        catch (Exception e)
        {
            Runtime.Log("Steam: could not choose a CM, leaving it to SteamKit: " + e.Message);
            return null;
        }
    }

    /// <summary>How long to wait before the next attempt: the backoff for the failures so far, cut off at TINYSTEAM_RETRY_MAX.</summary>
    private static long RetryDelayMilliseconds(int failures)
    {
        return Math.Min(RetryDelaySeconds[Math.Min(failures, RetryDelaySeconds.Length - 1)], s_retryMaxSeconds) * 1000L;
    }

    /// <param name="refused">Steam answered the logon with an error, so the server itself is fine.</param>
    private void ReportFailure(EResult result, bool refused = false)
    {
        failures++;
        if (currentServer != null && !refused)
        {
            ServerMemory.MarkBad(currentServer);
        }

        // The first attempts fail quietly; once it is clear this takes a while the engine is told
        // once, with m_bStillRetrying set because the attempts go on in the background.
        bool notified = failures == FailuresBeforeNotice;
        if (notified)
        {
            owner.OnLogOnAttemptFailed(result);
        }

        retryAt = Environment.TickCount64 + RetryDelayMilliseconds(failures);
        Runtime.Log($"Steam: attempt {failures} failed with {result}{(notified ? " (engine notified)" : "")}");
    }

    private void HandleCallback(CallbackMsg callback)
    {
        long now = Environment.TickCount64;
        switch (callback)
        {
            case SteamClient.ConnectedCallback:
                Runtime.Log("Steam: connected to a CM");
                phase = Phase.Connected;
                phaseEnteredAt = now;
                retryAt = 0;
                if (wantLogOn)
                {
                    BeginLogOn();
                }

                break;

            case SteamClient.DisconnectedCallback disconnected:
                bool wasLoggedOn = phase == Phase.LoggedOn || phase == Phase.LoggingOff;
                logOnPending = false;
                phase = Phase.Idle;
                if (!disconnected.UserInitiated || wasLoggedOn)
                {
                    Runtime.Log($"Steam: disconnected (initiated by us: {disconnected.UserInitiated})");
                }

                if (!disconnected.UserInitiated && currentServer != null)
                {
                    ServerMemory.MarkBad(currentServer);
                }

                if (wantLogOn && !wasLoggedOn && !disconnected.UserInitiated)
                {
                    ReportFailure(EResult.NoConnection);
                }
                else if (wasLoggedOn)
                {
                    owner.OnLoggedOff(EResult.NoConnection);
                    if (wantLogOn)
                    {
                        failures++;
                        retryAt = now + RetryDelayMilliseconds(failures);
                    }
                }

                break;

            case SteamUser.LoggedOnCallback logOn:
                logOnPending = false;
                if (logOn.Result == EResult.OK)
                {
                    if (currentServer != null)
                    {
                        ServerMemory.MarkGood(currentServer);
                    }

                    failures = 0;
                    phase = Phase.LoggedOn;
                    phaseEnteredAt = now;
                    Runtime.Log($"Steam: logged on, game server SteamID {logOn.ClientSteamID} public IP {logOn.PublicIP}");
                    owner.OnLogOnSucceeded(logOn.ClientSteamID?.ConvertToUInt64() ?? 0, ToUInt32(logOn.PublicIP), logOn.OutOfGameSecsPerHeartbeat, logOn.IPCountryCode ?? string.Empty);
                }
                else
                {
                    Runtime.Log($"Steam: logon refused: {logOn.Result} (extended {logOn.ExtendedResult})");
                    ReportFailure(logOn.Result, refused: true);
                    phase = Phase.Connected;
                    phaseEnteredAt = now;
                    client.Disconnect();
                }

                break;

            case SteamUser.LoggedOffCallback loggedOff:
                logOnPending = false;
                phase = Phase.Connected;
                phaseEnteredAt = now;
                Runtime.Log($"Steam: logged off by Steam: {loggedOff.Result}");
                owner.OnLoggedOff(loggedOff.Result);
                if (wantLogOn)
                {
                    ReportFailure(loggedOff.Result);
                }

                client.Disconnect();
                break;

            case SteamGameServer.StatusReplyCallback policy:
                owner.OnPolicyResponse(policy.IsSecure);
                break;

            case SteamGameServer.TicketAuthCallback ticket:
                // The answer to BeginAuthSession: reported through ValidateAuthTicketResponse_t only.
                Runtime.Log($"Steam: ticket auth complete for {ticket.SteamID}: {ticket.AuthSessionResponse} (state {ticket.State})");
                owner.OnTicketVerdict(ticket.SteamID.ConvertToUInt64(), ticket.AuthSessionResponse);
                break;
        }
    }

    private static uint ToUInt32(IPAddress? address)
    {
        if (address == null || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return 0;
        }

        byte[] b = address.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private void SendStatus()
    {
        ServerStatus status = owner.CaptureStatus();
        SteamGameServer.StatusDetails details = DescribeStatus(status, OperatingSystem.IsLinux());
        gameServer.SendStatus(details);
        string named = details.QueryPort == status.QueryPort ? string.Empty : $" (the engine named {status.QueryPort})";
        Runtime.Log($"Steam: status heartbeat sent: flags 0x{(uint)details.ServerFlags:X}, game port {details.Port}, query port {details.QueryPort}{named}");
    }

    /// <summary>MASTERSERVERUPDATERPORT_USEGAMESOCKETSHARE of the SDK: server browser queries arrive on the game socket.</summary>
    private const ushort SharedQueryPort = 0xFFFF;

    /// <summary>
    /// What one heartbeat tells Steam, laid out the way the real client lays out its GSServerType.
    /// The server browser knows a server by nothing but this: the master server hands out what
    /// the heartbeats said, and a server browser shows only what answers it.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>The flags are the ones the engine handed InitGameServer - the real
    /// client stores them as they are - with the bits its own setters own: Dedicated,
    /// Passworded, and Linux on that platform. Nothing stands in for the advertising state:
    /// 0x20 (Private) is the LAN flag in the real client, which starts its heartbeat timer from
    /// SetAdvertiseServerActive(true) and not before (see
    /// <see cref="GameServerSession.TakeStatusSendRequest"/>).</description></item>
    /// <item><description>A query port of the server's own is named as it is. 0 and the
    /// shared-socket marker are answered with the game port, or with the spectator port of a
    /// server that has none: as it is, the marker would have every server browser query port
    /// 65535, and a server that never answers is never shown.</description></item>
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

        uint queryPort = status.QueryPort != 0 && status.QueryPort != SharedQueryPort
            ? status.QueryPort
            : status.GamePort != 0 ? status.GamePort : status.SpectatorPort;

        return new SteamGameServer.StatusDetails
        {
            AppID = status.AppId,
            ServerFlags = flags,
            GameDirectory = status.GameDirectory,
            Port = status.GamePort,
            QueryPort = queryPort,
            Version = status.Version,
        };
    }

    private void SendGameServerRemove()
    {
        if (phase != Phase.LoggedOn || !client.IsConnected)
        {
            Runtime.Log("Steam: server removal dropped, not logged on");
            return;
        }

        ClientMsgProtobuf<CMsgGameServerRemove> remove = new(EMsg.AMGameServerRemove, SteamKitProtobuf.Model);
        client.Send(remove);
        Runtime.Log("Steam: -> AMGameServerRemove");
    }

    private void SendLegacyTicket(LegacyTicket ticket)
    {
        byte[] payload = s_ticketMode switch
        {
            1 => [.. BitConverter.GetBytes(ticket.Token.Length), .. ticket.Token],
            2 => ticket.Token,
            _ => ticket.Blob,
        };
        SendAuthList(new CMsgAuthTicket
        {
            steamid = ticket.SteamID,
            gameid = appId,
            ticket_crc = Crc32.HashToUInt32(payload),
            ticket = payload,
            ticket_type = s_ticketType,
        }, appId);
        Runtime.Log($"Steam: legacy ticket for {ticket.SteamID} submitted (mode {s_ticketMode}, {payload.Length} bytes)");
    }

    /// <summary>The message a game server sends to have Steam judge tickets it was handed.</summary>
    private void SendAuthList(CMsgAuthTicket ticket, uint app)
    {
        if (phase != Phase.LoggedOn || !client.IsConnected)
        {
            Runtime.Log("Steam: ticket dropped, not logged on");
            // Whoever waits for a verdict gets one: nobody is connected to Steam on their behalf
            // (k_EAuthSessionResponseUserNotConnectedToSteam).
            owner.OnTicketVerdict(ticket.steamid, EAuthSessionResponse.UserNotConnectedToSteam);
            return;
        }

        ClientMsgProtobuf<CMsgClientAuthList> auth = new(EMsg.ClientAuthList, SteamKitProtobuf.Model);
        auth.Body.tickets.Add(ticket);
        auth.Body.app_ids.Add(app);
        auth.SourceJobID = client.GetNextJobID();
        client.Send(auth);
        Runtime.Log($"Steam: -> ClientAuthList: ticket {ticket.ticket.Length} bytes, type {ticket.ticket_type}, crc {ticket.ticket_crc:X8}, game {ticket.gameid}, app_ids [{string.Join(", ", auth.Body.app_ids)}]");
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
                    owner.OnClientApproved(body.steam_id, body.owner_steam_id);
                    break;
                }

            case EMsg.GSDeny:
                {
                    CMsgGSDeny body = new ClientMsgProtobuf<CMsgGSDeny>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: GSDeny {body.steam_id} reason {body.edeny_reason} '{body.deny_string}'");
                    owner.OnClientDenied(body.steam_id, (EDenyReason)body.edeny_reason, body.deny_string);
                    break;
                }

            case EMsg.GSKick:
                {
                    CMsgGSKick body = new ClientMsgProtobuf<CMsgGSKick>(packetMsg, SteamKitProtobuf.Model).Body;
                    Runtime.Log($"Steam: GSKick {body.steam_id} reason {body.edeny_reason}");
                    owner.OnClientKicked(body.steam_id, (EDenyReason)body.edeny_reason);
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
                    owner.OnRestartRequested(body.message);
                    break;
                }

            case EMsg.GSGetUserGroupStatusResponse:
                {
                    MsgGSGetUserGroupStatusResponse body = new ClientMsg<MsgGSGetUserGroupStatusResponse>(packetMsg).Body;
                    owner.OnGroupStatus(body.SteamIdUser.ConvertToUInt64(), body.SteamIdGroup.ConvertToUInt64(), body.ClanRelationship == EClanRelationship.Member, body.ClanRank is EClanRank.Owner or EClanRank.Officer);
                    break;
                }
        }
    }
}
