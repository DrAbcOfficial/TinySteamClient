using SteamKit2;
using TinySteamClient.Steam;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Tests;

/// <summary>
/// What a heartbeat tells Steam, and when one goes out. The layout is the real client's, read off
/// its own GSServerType. The server browser knows a server by nothing but its heartbeats: these
/// were the differences of a server that was logged on, secure and there in Favorites, and that
/// never turned up in the Internet tab.
/// </summary>
internal static class HeartbeatTests
{
    private const ushort Shared = 0xFFFF;

    public static void Content()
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

        // The query port: the server's own stays, 0 and the marker give the game port, and a
        // server without a game port gives its spectator port.
        Check.Equal(27016u, SteamBackend.DescribeStatus(goldsrc with { QueryPort = 27016 }, linux: false).QueryPort, "a query port of the server's own");
        Check.Equal(1u, SteamBackend.DescribeStatus(goldsrc with { QueryPort = 1 }, linux: false).QueryPort, "the lowest port of its own");
        Check.Equal(0xFFFEu, SteamBackend.DescribeStatus(goldsrc with { QueryPort = 0xFFFE }, linux: false).QueryPort, "the highest port of its own");
        Check.Equal(27015u, SteamBackend.DescribeStatus(goldsrc with { QueryPort = 0 }, linux: false).QueryPort, "no query port is the game port as well");
        Check.Equal(27020u, SteamBackend.DescribeStatus(goldsrc with { GamePort = 0, SpectatorPort = 27020 }, linux: false).QueryPort, "a server without a game port is queried on its spectator port");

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

    /// <summary>
    /// A heartbeat is what puts a server on the master server's list, so one goes out for a
    /// server the engine does not advertise only when it was asked for: after a logon, whose
    /// reply is what tells whether Steam secures the server, and by the engine itself.
    /// </summary>
    public static void Scheduling()
    {
        SessionTests.WithSession(session =>
        {
            Check.False(session.TakeStatusSendRequest(), "nothing before the logon");
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, 240, "DE");
            Check.True(session.TakeStatusSendRequest(), "the first status follows the logon");
            Check.False(session.TakeStatusSendRequest(), "and the next one waits for its interval");

            session.SetMapName("de_dust2");
            Check.False(session.TakeStatusSendRequest(), "a change is not reported at once");
            session.ForceMasterServerHeartbeat();
            Check.True(session.TakeStatusSendRequest(), "one the engine asks for goes out at once");
            Check.False(session.TakeStatusSendRequest(), "once");

            // Off the list: nothing goes out for a server that is not advertised, changes and all,
            // until the engine advertises it again.
            session.SetAdvertiseServerActive(false);
            session.SetMapName("crossfire");
            Check.False(session.TakeStatusSendRequest(), "the change of a server that is not advertised");
            session.ForceMasterServerHeartbeat();
            Check.True(session.TakeStatusSendRequest(), "but the engine's heartbeat still goes out");
            session.SetAdvertiseServerActive(true);
            Check.True(session.TakeStatusSendRequest(), "advertising again is on the list with the next heartbeat");
            Check.False(session.TakeStatusSendRequest(), "once");
        });

        // A server the engine never advertises is still told whether Steam secures it.
        SessionTests.WithSession(session =>
        {
            session.SetAdvertiseServerActive(false);
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, 240, "DE");
            Check.True(session.TakeStatusSendRequest(), "the status after the logon goes out unadvertised too");
            Check.False(session.TakeStatusSendRequest(), "and that is the last one");
        });
    }
}
