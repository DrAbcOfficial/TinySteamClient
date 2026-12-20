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
    private readonly HashSet<ulong> authSessions = [];

    /// <summary>SteamIDs that were submitted through BeginAuthSession and want a 143 verdict.</summary>
    private readonly HashSet<ulong> verdictSubscribers = [];

    /// <summary>What the logon status carries. Takes <see cref="sync"/>; called once per logon
    /// from the pump thread, so it must stay a copy of nine fields.</summary>
    public ServerStatus CaptureStatus()
    {
        lock (sync)
        {
            return new ServerStatus(appId, gamePort, queryPort, spectatorPort, engineFlags, modDir, version, dedicated, passwordProtected);
        }
    }

    /// <summary>What a heartbeat carries. Takes <see cref="sync"/>; called once per heartbeat from
    /// the pump thread, so it must stay a copy of the description and the player list.</summary>
    public HeartbeatStatus CaptureHeartbeat()
    {
        lock (sync)
        {
            ulong[] steamIds = new ulong[players.Count];
            int i = 0;
            foreach (ulong steamId in players.Keys)
            {
                steamIds[i++] = steamId;
            }

            return new HeartbeatStatus
            {
                Revision = revision,
                GamePort = gamePort,
                QueryPort = queryPort,
                SpectatorPort = spectatorPort,
                ServerName = serverName,
                GameDescription = gameDescription,
                SpectatorServerName = spectatorServerName,
                AppId = appId,
                GameDirectory = modDir,
                Version = version,
                Product = product,
                Region = region,
                Players = steamIds,
                MaxPlayers = maxPlayers,
                BotCount = botPlayers,
                Passworded = passwordProtected,
                Secure = secure,
                Dedicated = dedicated,
                GameData = gameData,
                GameType = gameTags,
                Map = mapName,
            };
        }
    }

    /// <summary>
    /// The users that connected with a connect blob so far, with the address and token each brought.
    /// Takes <see cref="sync"/>; they are what GSPlayerList carries.
    /// </summary>
    public (ulong SteamId, uint Ip, byte[] Token)[] CaptureConnectedUsers()
    {
        lock (sync)
        {
            List<(ulong, uint, byte[])> users = new();
            foreach (KeyValuePair<ulong, Player> entry in players)
            {
                if (entry.Value.Token.Length != 0)
                {
                    users.Add((entry.Key, entry.Value.Ip, entry.Value.Token));
                }
            }

            return users.ToArray();
        }
    }

    public void OnLogOnSucceeded(ulong newSteamId, uint newPublicIp, string country)
    {
        lock (sync)
        {
            loggedOn = true;
            policyReported = false;
            steamID = newSteamId;
            publicIP = newPublicIp;
        }

        Utils.IpCountryCode = country;
        Callbacks.PostEmpty(CallbackId.SteamServersConnected);
    }

    /// <summary>
    /// Told to the engine once the attempts have been failing for a while. m_bStillRetrying stays
    /// set: the attempts go on, and the next SteamServersConnected_t reports the recovery.
    /// </summary>
    public void OnLogOnAttemptFailed(EResult result)
    {
        // SteamServerConnectFailure_t
        Span<byte> payload = stackalloc byte[8];
        PayloadWriter writer = new(payload);
        writer.Write((int)result);
        writer.Write(value: true);
        Callbacks.Post(CallbackId.SteamServerConnectFailure, writer.Finish());
    }

    /// <summary>The session ended; only worth telling the engine about when we were logged on.</summary>
    public void OnLoggedOff(EResult result)
    {
        bool wasLoggedOn;
        lock (sync)
        {
            wasLoggedOn = loggedOn;
            loggedOn = false;
            steamID = 0;
            secure = false;
        }

        if (!wasLoggedOn)
        {
            return;
        }

        PostResult(CallbackId.SteamServersDisconnected, (int)result); // SteamServersDisconnected_t
    }

    /// <summary>
    /// Steam answers every status update with its policy for this server. The real client reports
    /// it once per logon and again only when it changes; the engine prints a line for each one.
    /// </summary>
    public void OnPolicyResponse(bool isSecure)
    {
        bool report;
        lock (sync)
        {
            report = !policyReported || secure != isSecure;
            policyReported = true;
            secure = isSecure;
        }

        if (!report)
        {
            return;
        }

        Span<byte> payload = [isSecure ? (byte)1 : (byte)0]; // GSPolicyResponse_t
        Callbacks.Post(CallbackId.GSPolicyResponse, payload);
    }

    public void OnClientApproved(ulong clientSteamId, ulong ownerSteamId)
    {
        // GSClientApprove_t
        Span<byte> payload = stackalloc byte[16];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write(ownerSteamId);
        Callbacks.Post(CallbackId.GSClientApprove, writer.Finish());
        PostVerdict(clientSteamId, EAuthSessionResponse.OK, ownerSteamId);
    }

    public void OnClientDenied(ulong clientSteamId, EDenyReason reason, string text)
    {
        // GSClientDeny_t: SteamID, reason, then m_rgchOptionalText[128], which the engine logs.
        Span<byte> payload = stackalloc byte[144];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)reason);
        writer.WriteText(text, 128);
        Callbacks.Post(CallbackId.GSClientDeny, writer.Finish());

        EAuthSessionResponse response = reason switch
        {
            EDenyReason.NoLicense => EAuthSessionResponse.NoLicenseOrExpired,
            EDenyReason.Cheater => EAuthSessionResponse.VACBanned,
            EDenyReason.LoggedInElseWhere => EAuthSessionResponse.LoggedInElseWhere,
            _ => EAuthSessionResponse.AuthTicketInvalid,
        };
        PostVerdict(clientSteamId, response, 0);
    }

    /// <summary>Result of a BeginAuthSession ticket, delivered as ValidateAuthTicketResponse_t.</summary>
    public void OnTicketVerdict(ulong clientSteamId, EAuthSessionResponse response)
    {
        PostVerdict(clientSteamId, response, 0);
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
        lock (sync)
        {
            if (!verdictSubscribers.Remove(clientSteamId))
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
        restartRequested = true;
        Runtime.Log("Steam wants a restart: " + message);
    }

    public void Shutdown()
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            loggedOn = false;
            steamID = 0;
        }

        SteamBackend? target;
        lock (backendLock)
        {
            target = backend;
            backend = null;
        }

        target?.Shutdown();
        Callbacks.Clear();
    }
}
