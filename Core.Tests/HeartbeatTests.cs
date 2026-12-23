using SteamKit2;
using SteamKit2.Internal;
using TinySteamClient.Steam;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Tests;

/// <summary>
/// What the core tells Steam, and when a heartbeat goes out. The layouts are the real client's,
/// GSServerType and CMsgGameServerData, and so is the schedule of the heartbeats: the server
/// browser knows a server by nothing but its heartbeats.
/// </summary>
internal static class HeartbeatTests
{
    private const ushort Shared = 0xFFFF;

    /// <summary>
    /// The logon status: what a heartbeat told Steam before, and what goes out once per logon now.
    /// </summary>
    public static void Status()
    {
        // A GoldSrc server: the query socket is the game socket, the flags say active and secure.
        ServerStatus goldsrc = new(225840, 27015, Shared, 0, 3, "svencoop", "1.0", Dedicated: true, Passworded: false);
        SteamGameServer.StatusDetails details = SteamBackend.DescribeStatus(goldsrc, linux: false);
        Check.Equal(225840u, details.AppID, "the app id served");
        Check.Equal("svencoop", details.GameDirectory, "the game directory");
        Check.Equal("1.0", details.Version, "the version");
        Check.Equal(27015u, details.Port, "the game port");
        Check.Equal(27015u, details.QueryPort, "a shared query socket is reported as the game port, not as 65535");
        Check.Equal(EServerFlags.Active | EServerFlags.Secure | EServerFlags.Dedicated, details.ServerFlags, "the engine's flags and the dedicated one");
        Check.True(details.Address == null, "no address: Steam lists the server where its connection comes from");

        // The flags: the engine's as they are, and the setter bits on top. None for advertising:
        // 0x20 is the real client's LAN flag, not "not advertised" - the first server above
        // would have carried it otherwise.
        Check.Equal(EServerFlags.Active, SteamBackend.DescribeStatus(goldsrc with { EngineFlags = 1, Dedicated = false }, linux: false).ServerFlags, "a LAN server, as the engine names it");
        Check.Equal(EServerFlags.Secure | EServerFlags.Dedicated, SteamBackend.DescribeStatus(goldsrc with { EngineFlags = 2 }, linux: false).ServerFlags, "the engine's flags are not second-guessed");
        Check.Equal(
            EServerFlags.Active | EServerFlags.Secure | EServerFlags.Dedicated | EServerFlags.Passworded | EServerFlags.Linux,
            SteamBackend.DescribeStatus(goldsrc with { Passworded = true }, linux: true).ServerFlags,
            "passworded, and Linux on Linux");
        Check.Equal(0x27u, unchecked((uint)SteamBackend.DescribeStatus(goldsrc with { EngineFlags = 0x23 }, linux: false).ServerFlags), "a Private the engine does name is the engine's to name");
        Check.Equal(0x80000007u, unchecked((uint)SteamBackend.DescribeStatus(goldsrc with { EngineFlags = 0x80000003 }, linux: false).ServerFlags), "and the rest of what the engine handed is kept too");
    }

    /// <summary>The query port, which the logon status and the heartbeat share a rule for.</summary>
    public static void QueryPort()
    {
        // The server's own stays, 0 and the marker give the game port, and a server without a
        // game port gives its spectator port.
        Check.Equal(27016u, SteamBackend.AdvertisedQueryPort(27015, 27016, 0), "a query port of the server's own");
        Check.Equal(1u, SteamBackend.AdvertisedQueryPort(27015, 1, 0), "the lowest port of its own");
        Check.Equal(0xFFFEu, SteamBackend.AdvertisedQueryPort(27015, 0xFFFE, 0), "the highest port of its own");
        Check.Equal(27015u, SteamBackend.AdvertisedQueryPort(27015, 0, 0), "no query port is the game port as well");
        Check.Equal(27015u, SteamBackend.AdvertisedQueryPort(27015, Shared, 0), "so is the shared-socket marker");
        Check.Equal(27020u, SteamBackend.AdvertisedQueryPort(0, Shared, 27020), "a server without a game port is queried on its spectator port");
    }

    /// <summary>
    /// The heartbeat, AMGameServerUpdate: CMsgGameServerData as the real client fills it. Everything
    /// the server browser shows of a server is in here, so this is what it checks field by field.
    /// </summary>
    public static void Heartbeat()
    {
        HeartbeatStatus source = new()
        {
            Revision = 0x00ABCDEF,
            GamePort = 27015,
            QueryPort = Shared,
            SpectatorPort = 0,
            SpectatorServerName = "spec",
            ServerName = "Tiny",
            GameDescription = "Half-Life co-op",
            AppId = 225840,
            GameDirectory = "svencoop",
            Version = "1.0",
            Product = "svencoop",
            Region = string.Empty,
            Players = [76561198000000001, 76561198000000002],
            MaxPlayers = 32,
            BotCount = 3,
            Passworded = false,
            Secure = true,
            Dedicated = true,
            GameData = string.Empty,
            GameType = "coop,hidden",
            Map = "crossfire",
        };

        CMsgGameServerData data = Fill(source, "w");
        Check.Equal(0x00ABCDEFu, data.revision, "the revision");
        Check.Equal(27015u, data.query_port, "a shared query socket is the game port");
        Check.Equal(27015u, data.game_port, "the game port");
        Check.Equal(0u, data.spectator_port, "no spectator port");
        Check.Equal(string.Empty, data.spectator_server_name, "and so no spectator server name, though there is one");
        Check.Equal("Tiny", data.server_name, "the server name");
        Check.Equal("Half-Life co-op", data.game_description, "the game description");
        Check.Equal(225840u, data.app_id, "the app id");
        Check.Equal("svencoop", data.gamedir, "the game directory");
        Check.Equal("1.0", data.version, "the version");
        Check.Equal("svencoop", data.product, "the product: SetProduct reaches Steam after all");
        Check.Equal(string.Empty, data.region, "the region");
        Check.Equal(string.Empty, data.game_data, "the game data");
        Check.Equal("coop,hidden", data.game_type, "the game tags");
        Check.Equal("crossfire", data.map, "the map");
        Check.Equal(32u, data.max_players, "the max players");
        Check.Equal(3u, data.bot_count, "the bots");
        Check.False(data.password, "not passworded");
        Check.True(data.secure, "secure, from BSecure");
        Check.True(data.dedicated, "dedicated");
        Check.Equal("w", data.os, "the operating system");
        Check.Equal(2, data.players.Count, "the players, by SteamID only");
        Check.Equal(76561198000000001ul, data.players[0].steam_id, "the first player");
        Check.Equal(76561198000000002ul, data.players[1].steam_id, "the second player");
        Check.Equal(0u, data.fake_ip, "no FakeIP: this module has no ISteamNetworkingSockets");
        Check.Equal(string.Empty, data.sdr_ping_location, "and no SDR location");

        // The same query port rule as the logon status; the spectator server's name with its port.
        data = Fill(source with { QueryPort = 27016, SpectatorPort = 27020 }, "l");
        Check.Equal(27016u, data.query_port, "a query port of the server's own");
        Check.Equal(27020u, data.spectator_port, "the spectator port");
        Check.Equal("spec", data.spectator_server_name, "the spectator server's name goes with its port");
        Check.Equal("l", data.os, "the operating system it is told to be");
        Check.Equal(27015u, Fill(source with { QueryPort = 0 }, "w").query_port, "no query port is the game port");
        Check.Equal(27020u, Fill(source with { GamePort = 0, SpectatorPort = 27020 }, "w").query_port, "a server without a game port is queried on its spectator port");

        // The flags are taken off the state, not stored.
        data = Fill(source with { Passworded = true, Secure = false, Dedicated = false }, "w");
        Check.True(data.password, "passworded");
        Check.False(data.secure, "not secure");
        Check.False(data.dedicated, "a listen server, as the engine says");
    }

    private static CMsgGameServerData Fill(HeartbeatStatus status, string os)
    {
        CMsgGameServerData data = new();
        SteamBackend.DescribeHeartbeat(data, status, os);
        return data;
    }

    /// <summary>
    /// A heartbeat is what puts a server on the master server's list, and the real client sends
    /// one only for a server the engine advertises and that has a name: when one interval has
    /// passed since the last one, or ten seconds after the description first changed since then.
    /// </summary>
    public static void Scheduling()
    {
        SessionTests.WithSession(session =>
        {
            long now = 1_700_000_000_000L;
            session.Clock = () => now;

            Check.False(session.TakeHeartbeatRequest(), "nothing before the logon");
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, "DE");
            Check.False(session.TakeHeartbeatRequest(), "nothing for a server without a name");
            session.SetServerName("Tiny");
            Check.True(session.TakeHeartbeatRequest(), "the first heartbeat follows the logon");
            Check.False(session.TakeHeartbeatRequest(), "and the next one waits for its interval");

            // The interval: 300 seconds, the real client's own.
            now += 299_999;
            Check.False(session.TakeHeartbeatRequest(), "not before 300 seconds");
            now++;
            Check.True(session.TakeHeartbeatRequest(), "300 seconds after the last one");
            Check.False(session.TakeHeartbeatRequest(), "once");

            // A burst of changes is reported ten seconds after it began, as one heartbeat: the
            // rest of the burst does not start another.
            session.SetMapName("de_dust2");
            now += 9_999;
            Check.False(session.TakeHeartbeatRequest(), "a change is not reported at once");
            session.SetMapName("crossfire");
            now++;
            Check.True(session.TakeHeartbeatRequest(), "ten seconds after the first change");
            now += 10_000;
            Check.False(session.TakeHeartbeatRequest(), "the rest of the burst waits for the interval");

            // One the engine asks for goes out at once.
            session.SetMapName("de_dust2");
            session.ForceMasterServerHeartbeat();
            Check.True(session.TakeHeartbeatRequest(), "one the engine asks for goes out at once");
            Check.False(session.TakeHeartbeatRequest(), "once");

            // The interval is the engine's to set.
            session.SetMasterServerHeartbeatInterval(60);
            now += 59_999;
            Check.False(session.TakeHeartbeatRequest(), "not before the 60 seconds the engine asked for");
            now++;
            Check.True(session.TakeHeartbeatRequest(), "60 seconds");
            session.SetMasterServerHeartbeatInterval(-1);
            now += 60_000;
            Check.False(session.TakeHeartbeatRequest(), "a negative interval is the 300 seconds of the default again");
            now += 240_000;
            Check.True(session.TakeHeartbeatRequest(), "300 seconds");

            // A clock that goes backwards starts counting again rather than sending at once.
            now -= 1000;
            Check.False(session.TakeHeartbeatRequest(), "the clock went backwards");
            now += 1000;
            Check.False(session.TakeHeartbeatRequest(), "and it is an interval from there");
            now += 300_000;
            Check.True(session.TakeHeartbeatRequest(), "300 seconds after that");

            // Off the list: nothing goes out for a server that is not advertised, changes and
            // all, until the engine advertises it again - and then the next one goes out at once.
            session.SetAdvertiseServerActive(false);
            session.SetMapName("crossfire");
            session.ForceMasterServerHeartbeat();
            Check.False(session.TakeHeartbeatRequest(), "nothing for a server that is not advertised, not even one the engine asks for");
            session.SetAdvertiseServerActive(true);
            Check.True(session.TakeHeartbeatRequest(), "advertising again is on the list with the next heartbeat");
            Check.False(session.TakeHeartbeatRequest(), "once");
        });
    }

    /// <summary>
    /// What the real client does in SetAdvertiseServerActive(false): AMGameServerRemove, once a
    /// heartbeat has put the server on the list, and nothing before that.
    /// </summary>
    public static void Removal()
    {
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, 480);
            session.UseBackend(backend);
            try
            {
                session.OnLogOnSucceeded(1ul << 56, 0x0A000001, "DE");
                session.ForceMasterServerHeartbeat();
                session.SetAdvertiseServerActive(false);
                Check.Equal(0, backend.PendingWork, "no removal for a server that no heartbeat has announced, even after ForceMasterServerHeartbeat");

                session.SetAdvertiseServerActive(true);
                session.SetServerName("Tiny");
                Check.True(session.TakeHeartbeatRequest(), "the heartbeat that puts the server on the list");
                session.SetAdvertiseServerActive(false);
                Check.Equal(1, backend.PendingWork, "which is taken off again at once");

                // Off the list and off again: there is nothing left to remove.
                session.SetAdvertiseServerActive(true);
                session.SetAdvertiseServerActive(false);
                Check.Equal(1, backend.PendingWork, "and no second removal while no heartbeat went out in between");
            }
            finally
            {
                backend.Shutdown();
            }
        });
    }
}
