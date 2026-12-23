using SteamKit2;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Steam;

/// <summary>Everything the Steam backend (<see cref="SteamBackend"/>) reports back into the session.</summary>
internal sealed partial class GameServerSession
{
    // EBeginAuthSessionResult, what ISteamGameServer::BeginAuthSession returns. SteamKit has no
    // enum for it, and EResult.DuplicateRequest is something else altogether.
    private const int EBeginAuthSessionResultOK = 0;
    private const int EBeginAuthSessionResultInvalidTicket = 1;
    private const int EBeginAuthSessionResultDuplicateRequest = 2;

    /// <summary>SteamIDs with an open BeginAuthSession, until EndAuthSession.</summary>
    private readonly HashSet<ulong> _authSessions = [];

    /// <summary>SteamIDs that were submitted through BeginAuthSession and want a 143 verdict.</summary>
    private readonly HashSet<ulong> _verdictSubscribers = [];

    /// <summary>What the logon status carries. Takes <see cref="_sync"/>; called once per logon
    /// from the pump thread, so it must stay a copy of nine fields.</summary>
    public ServerStatus CaptureStatus()
    {
        lock (_sync)
        {
            return new ServerStatus(_appId, _gamePort, _queryPort, _spectatorPort, _engineFlags, _modDir, _version, _dedicated, _passwordProtected);
        }
    }

    /// <summary>What a heartbeat carries. Takes <see cref="_sync"/>; called once per heartbeat from
    /// the pump thread, so it must stay a copy of the description and the player list.</summary>
    public HeartbeatStatus CaptureHeartbeat()
    {
        lock (_sync)
        {
            ulong[] steamIds = new ulong[_players.Count];
            int i = 0;
            foreach (ulong steamId in _players.Keys)
            {
                steamIds[i++] = steamId;
            }

            return new HeartbeatStatus
            {
                Revision = _heartbeats.Revision,
                GamePort = _gamePort,
                QueryPort = _queryPort,
                SpectatorPort = _spectatorPort,
                ServerName = _serverName,
                GameDescription = _gameDescription,
                SpectatorServerName = _spectatorServerName,
                AppId = _appId,
                GameDirectory = _modDir,
                Version = _version,
                Product = _product,
                Region = _region,
                Players = steamIds,
                MaxPlayers = _maxPlayers,
                BotCount = _botPlayers,
                Passworded = _passwordProtected,
                Secure = _secure,
                Dedicated = _dedicated,
                GameData = _gameData,
                GameType = _gameTags,
                Map = _mapName,
            };
        }
    }

    /// <summary>
    /// The users that connected with a connect blob so far, with the address and token each brought.
    /// Takes <see cref="_sync"/>; they are what GSPlayerList carries.
    /// </summary>
    public (ulong SteamId, uint Ip, byte[] Token)[] CaptureConnectedUsers()
    {
        lock (_sync)
        {
            List<(ulong, uint, byte[])> users = [];
            foreach (KeyValuePair<ulong, Player> entry in _players)
            {
                if (entry.Value.Token.Length != 0)
                {
                    users.Add((entry.Key, entry.Value.Ip, entry.Value.Token));
                }
            }

            return [.. users];
        }
    }

    public void OnLogOnSucceeded(ulong newSteamId, uint newPublicIp, string country)
    {
        lock (_sync)
        {
            _loggedOn = true;
            _disconnectCallbackPending = true;
            _steamID = newSteamId;
            _publicIP = newPublicIp;
        }

        Utils.IpCountryCode = country;
        _emitter.PostServersConnected();
    }

    /// <summary>
    /// An attempt to get on the line came to nothing: SteamServerConnectFailure_t, as the real
    /// client reports every failed one. The result is NoConnection for an attempt whose connection
    /// never came about, and what Steam answered a logon with otherwise; m_bStillRetrying is set
    /// while the attempts go on, and the next SteamServersConnected_t reports the recovery.
    /// </summary>
    public void OnLogOnAttemptFailed(EResult result, bool stillRetrying)
    {
        _emitter.PostConnectFailure(result, stillRetrying);
    }

    /// <summary>
    /// The logon ended: SteamServersDisconnected_t with the reason, for a logon that was on. One the
    /// engine ends with LogOff is told the same way, with OK - LogOff clears BLoggedOn() immediately
    /// while leaving <see cref="_disconnectCallbackPending"/> set until the disconnect callback is
    /// emitted once, even if a transport disconnect races with BeginLogOff().
    /// </summary>
    public void OnLoggedOff(EResult result)
    {
        bool report;
        lock (_sync)
        {
            report = _disconnectCallbackPending;
            _disconnectCallbackPending = false;
            _loggedOn = false;
            _steamID = 0;
            _secure = false;
        }

        if (!report)
        {
            return;
        }

        _emitter.PostServersDisconnected(result);
    }

    /// <summary>
    /// Steam answers a status update with its policy for this server. The real client reports
    /// every answer as GSPolicyResponse_t, the same one twice included; the engine prints a line
    /// for each.
    /// </summary>
    public void OnPolicyResponse(bool isSecure)
    {
        _secure = isSecure;
        _emitter.PostPolicyResponse(isSecure);
    }

    /// <summary>
    /// Steam approves a user: GSClientApprove_t, and nothing else. A user that came in through
    /// BeginAuthSession has its verdict reported as ValidateAuthTicketResponse_t, from
    /// ClientTicketAuthComplete; this one only says that its record is approved.
    /// </summary>
    public void OnClientApproved(ulong clientSteamId, ulong ownerSteamId)
    {
        lock (_sync)
        {
            if (_players.TryGetValue(clientSteamId, out Player? player))
            {
                player.Verdict = ConnectVerdict.Approved;
            }
        }

        _emitter.PostClientApprove(clientSteamId, ownerSteamId);
    }

    /// <summary>
    /// Steam denies a user (GSDeny): GSClientDeny_t unless the engine named the server private,
    /// 0x20 of its flags - a LAN server is not told - and the user's record goes either way.
    /// </summary>
    public void OnClientDenied(ulong clientSteamId, EDenyReason reason, string text)
    {
        bool report;
        lock (_sync)
        {
            _players.Remove(clientSteamId);
            report = (_engineFlags & PrivateFlag) == 0;
        }

        if (report)
        {
            PostDeny(clientSteamId, reason, text);
        }
    }

    private void PostDeny(ulong clientSteamId, EDenyReason reason, string text)
    {
        _emitter.PostClientDeny(clientSteamId, reason, text);
    }

    /// <summary>
    /// Nobody will ask Steam about this ticket, a game server session without a logon: the one
    /// that handed it over gets the verdict a ticket has while Steam is off the line,
    /// UserNotConnectedToSteam.
    /// </summary>
    public void OnTicketDropped(ulong clientSteamId)
    {
        PostVerdict(clientSteamId, EAuthSessionResponse.UserNotConnectedToSteam, 0);
    }

    /// <summary>
    /// Where Steam is on a ticket handed to BeginAuthSession, from ClientTicketAuthComplete.
    /// Reported as ValidateAuthTicketResponse_t only once the session has left its pending
    /// states, as the real client reports it: only then does the response mean anything.
    /// </summary>
    public void OnTicketVerdict(ulong clientSteamId, EAuthSessionResponse response, uint state, ulong ownerSteamId)
    {
        if (state <= 2)
        {
            return;
        }

        PostVerdict(clientSteamId, response, ownerSteamId);
    }

    public void OnClientKicked(ulong clientSteamId, EDenyReason reason)
    {
        _emitter.PostClientKick(clientSteamId, reason);
    }

    private void PostVerdict(ulong clientSteamId, EAuthSessionResponse response, ulong ownerSteamId)
    {
        lock (_sync)
        {
            if (response == EAuthSessionResponse.OK)
            {
                // Keep the subscription open after an initial OK so subsequent mid-session
                // revocations (VACBanned, LoggedInElsewhere, AuthTicketCanceled, disconnect) still
                // reach the engine until EndAuthSession.
                if (!_verdictSubscribers.Contains(clientSteamId))
                {
                    return;
                }
            }
            else if (!_verdictSubscribers.Remove(clientSteamId))
            {
                return;
            }
        }

        PostValidateAuthTicket(clientSteamId, response, ownerSteamId);
    }

    private void PostValidateAuthTicket(ulong clientSteamId, EAuthSessionResponse response, ulong ownerSteamId)
    {
        _emitter.PostValidateAuthTicket(clientSteamId, response, ownerSteamId);
    }

    public void OnGroupStatus(ulong user, ulong group, bool member, bool officer)
    {
        _emitter.PostGroupStatus(user, group, member, officer);
    }

    public void OnRestartRequested(string message)
    {
        _restartRequested = true;
        Runtime.Log($"Steam wants a restart: {message}");
    }

    public void Shutdown()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _loggedOn = false;
            _disconnectCallbackPending = false;
            _steamID = 0;
        }

        SteamBackend? target;
        lock (_backendLock)
        {
            target = _backend;
            _backend = null;
        }

        target?.Shutdown();
        Callbacks.Close();
    }
}
