using SteamKit2;
using System.Buffers.Binary;
using TinySteamClient.Native;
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
                Revision = _revision,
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
            _steamID = newSteamId;
            _publicIP = newPublicIp;
        }

        Utils.IpCountryCode = country;
        Callbacks.PostEmpty(CallbackId.SteamServersConnected);
    }

    /// <summary>
    /// An attempt to get on the line came to nothing: SteamServerConnectFailure_t, as the real
    /// client reports every failed one. The result is NoConnection for an attempt whose connection
    /// never came about, and what Steam answered a logon with otherwise; m_bStillRetrying is set
    /// while the attempts go on, and the next SteamServersConnected_t reports the recovery.
    /// </summary>
    public void OnLogOnAttemptFailed(EResult result, bool stillRetrying)
    {
        // SteamServerConnectFailure_t: EResult, then the byte and its padding.
        Span<byte> payload = stackalloc byte[8];
        PayloadWriter writer = new(payload);
        writer.Write((int)result);
        writer.Write(stillRetrying);
        Callbacks.Post(CallbackId.SteamServerConnectFailure, writer.Finish());
    }

    /// <summary>
    /// The logon ended: SteamServersDisconnected_t with the reason, for a logon that was on. One the
    /// engine ends with LogOff is told the same way, with OK - the real client reports it when the
    /// connection is gone, and LogOff has cleared the logon by then, so the backend says when it is
    /// the one ending it.
    /// </summary>
    public void OnLoggedOff(EResult result, bool engineAsked = false)
    {
        bool wasLoggedOn;
        lock (_sync)
        {
            wasLoggedOn = _loggedOn || engineAsked;
            _loggedOn = false;
            _steamID = 0;
            _secure = false;
        }

        if (!wasLoggedOn)
        {
            return;
        }

        PostResult(CallbackId.SteamServersDisconnected, (int)result); // SteamServersDisconnected_t
    }

    /// <summary>
    /// Steam answers a status update with its policy for this server. The real client reports
    /// every answer as GSPolicyResponse_t, the same one twice included; the engine prints a line
    /// for each.
    /// </summary>
    public void OnPolicyResponse(bool isSecure)
    {
        _secure = isSecure;

        Span<byte> payload = [isSecure ? (byte)1 : (byte)0]; // GSPolicyResponse_t
        Callbacks.Post(CallbackId.GSPolicyResponse, payload);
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

        Span<byte> payload = stackalloc byte[16];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write(ownerSteamId);
        Callbacks.Post(CallbackId.GSClientApprove, writer.Finish());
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

    /// <summary>GSClientDeny_t: SteamID, reason, then m_rgchOptionalText[128], which the engine logs.</summary>
    private void PostDeny(ulong clientSteamId, EDenyReason reason, string text)
    {
        Span<byte> payload = stackalloc byte[144];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)reason);
        writer.WriteText(text, 128);
        Callbacks.Post(CallbackId.GSClientDeny, writer.Finish());
    }

    /// <summary>
    /// Nobody will ask Steam about this ticket, a game server session without a logon: the one
    /// that handed it over gets the verdict a ticket has while Steam is off the line,
    /// UserNotConnectedToSteam. The real client has nothing to report there, it simply sends
    /// nothing when the time comes; a game left waiting for its verdict would wait for good.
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
        // GSClientKick_t
        Span<byte> payload = stackalloc byte[12];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)reason);
        Callbacks.Post(CallbackId.GSClientKick, writer.Finish());
    }

    private void PostVerdict(ulong clientSteamId, EAuthSessionResponse response, ulong ownerSteamId)
    {
        lock (_sync)
        {
            if (!_verdictSubscribers.Remove(clientSteamId))
            {
                return;
            }
        }

        PostValidateAuthTicket(clientSteamId, response, ownerSteamId);
    }

    /// <summary>ValidateAuthTicketResponse_t</summary>
    private void PostValidateAuthTicket(ulong clientSteamId, EAuthSessionResponse response, ulong ownerSteamId)
    {
        Span<byte> payload = stackalloc byte[20];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)response);
        writer.Write(ownerSteamId);
        Callbacks.Post(CallbackId.ValidateAuthTicketResponse, writer.Finish());
    }

    public void OnGroupStatus(ulong user, ulong group, bool member, bool officer)
    {
        // GSClientGroupStatus_t
        Span<byte> payload = stackalloc byte[18];
        PayloadWriter writer = new(payload);
        writer.Write(user);
        writer.Write(group);
        writer.Write(member);
        writer.Write(officer);
        Callbacks.Post(CallbackId.GSClientGroupStatus, writer.Finish());
    }

    /// <summary>A callback that is just an EResult: SteamServersDisconnected_t.</summary>
    private void PostResult(CallbackId id, int result)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, result);
        Callbacks.Post(id, payload);
    }

    public void OnRestartRequested(string message)
    {
        _restartRequested = true;
        Runtime.Log("Steam wants a restart: " + message);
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
            _steamID = 0;
        }

        SteamBackend? target;
        lock (_backendLock)
        {
            target = _backend;
            _backend = null;
        }

        target?.Shutdown();
        Callbacks.Clear();
    }
}
