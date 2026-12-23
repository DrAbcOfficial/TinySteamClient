using SteamKit2;
using SteamKit2.Internal;
using System.Net;
using System.Net.Sockets;

namespace TinySteamClient.Steam.Network;

/// <summary>
/// Stateless Steam protocol transformations and reconnect policy shared by <see cref="SteamBackend"/>
/// and the offline tests: status/heartbeat encoding, advertised query port rules, retry backoff,
/// and final-refusal classification.
/// </summary>
internal static class SteamProtocolMapper
{
    /// <summary>MASTERSERVERUPDATERPORT_USEGAMESOCKETSHARE of the SDK: server browser queries arrive on the game socket.</summary>
    private const ushort SharedQueryPort = 0xFFFF;

    private static readonly int[] s_retryDelaySeconds = [2, 5, 15, 30, 60, 120, 300];

    /// <summary>TINYSTEAM_RETRY_MAX: the longest wait between two attempts; the sequence above is cut off there.</summary>
    private static readonly int s_retryMaxSeconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_RETRY_MAX", 300), 1, 3600);

    public static int RetryMaxSeconds => s_retryMaxSeconds;

    /// <summary>
    /// How long to wait before the next attempt: the backoff for the failures so far, the one just
    /// reported included - two seconds after the first, five after the second, and so on - cut off
    /// at TINYSTEAM_RETRY_MAX.
    /// </summary>
    public static long RetryDelayMilliseconds(int failures)
    {
        return Math.Min(s_retryDelaySeconds[Math.Clamp(failures - 1, 0, s_retryDelaySeconds.Length - 1)], s_retryMaxSeconds) * 1000L;
    }

    /// <summary>
    /// Whether the real client gives up after this result instead of reconnecting automatically.
    /// </summary>
    public static bool IsFinalRefusal(EResult result, int attempts) => result switch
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

    /// <summary>Returns the extended error when a logon failed and carried one; otherwise <paramref name="result"/>.</summary>
    public static EResult RefusalOf(EResult result, EResult extended)
    {
        return result != EResult.OK && (int)extended != 0 ? extended : result;
    }

    /// <summary>An EResult for the log: its name, and the number for a log read without the enum.</summary>
    public static string Describe(EResult result) => $"{result} ({(int)result})";

    /// <summary>Converts an IPv4 <see cref="IPAddress"/> to host byte order, or 0 for non-IPv4/null.</summary>
    public static uint ToUInt32(IPAddress? address)
    {
        if (address == null || address.AddressFamily != AddressFamily.InterNetwork)
        {
            return 0;
        }

        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out int written) && written == 4
            ? (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3])
            : 0;
    }

    /// <summary>
    /// The port server browsers are sent to: the query port the engine named, or the game port
    /// when 0 or 0xFFFF (shared socket), falling back to the spectator port when no game port is set.
    /// </summary>
    public static uint AdvertisedQueryPort(ushort gamePort, ushort queryPort, ushort spectatorPort)
    {
        return queryPort is >= 1 and <= SharedQueryPort - 1 ? queryPort : gamePort != 0 ? gamePort : spectatorPort;
    }

    /// <summary>Builds the GSServerType status payload sent once per logon.</summary>
    public static SteamGameServer.StatusDetails DescribeStatus(in ServerStatus status, bool linux)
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

    /// <summary>Populates a CMsgGameServerData heartbeat from the captured session state.</summary>
    public static void DescribeHeartbeat(CMsgGameServerData data, HeartbeatStatus status, string os)
    {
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
}
