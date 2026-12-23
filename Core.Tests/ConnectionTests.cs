using SteamKit2;
using TinySteamClient.Steam;

namespace TinySteamClient.Tests;

/// <summary>
/// What the engine hears of the connection to Steam, which is the real client's word for it:
/// GSPolicyResponse_t for every answer to a status update, SteamServerConnectFailure_t for every
/// attempt to get on the line that fails, SteamServersDisconnected_t for a logon that was lost.
/// The attempts are described to a backend that was never started, the way SteamKit's callbacks
/// would describe them to the pump.
/// </summary>
internal static class ConnectionTests
{
    private const uint AppId = 480;

    /// <summary>Every answer to a status update is GSPolicyResponse_t: the real client keeps no memory of the last one.</summary>
    public static void Policy()
    {
        SessionTests.WithSession(session =>
        {
            Check.False(session.Secure, "not secure until Steam says so");

            session.OnPolicyResponse(isSecure: true);
            (int id, byte[] payload)? callback = ConnectTests.Next(session);
            Check.Equal(115, callback!.Value.id, "GSPolicyResponse_t");
            Check.Bytes([1], callback.Value.payload, "secure, in one byte");
            Check.True(session.Secure, "and the session knows");

            session.OnPolicyResponse(isSecure: true);
            session.OnPolicyResponse(isSecure: false);
            Check.Bytes([1], ConnectTests.Next(session)!.Value.payload, "the same answer again is reported again");
            Check.Bytes([0], ConnectTests.Next(session)!.Value.payload, "and then the other");
            Check.False(session.Secure, "not secure any more");
            Check.True(ConnectTests.Next(session) == null, "one callback for each answer");

            // Nor does a logon in between make a difference.
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, ConnectTests.Next(session)!.Value.id, "SteamServersConnected_t");
            session.OnPolicyResponse(isSecure: true);
            Check.Bytes([1], ConnectTests.Next(session)!.Value.payload, "secure again, reported again");
        });
    }

    /// <summary>
    /// Every failed attempt is SteamServerConnectFailure_t: NoConnection with m_bStillRetrying set
    /// for a connection that did not come about, Steam's answer to a logon otherwise - and
    /// m_bStillRetrying clear for an answer the real client does not reconnect after. A logon that
    /// is lost is SteamServersDisconnected_t, and nothing else.
    /// </summary>
    public static void Failures()
    {
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, AppId);
            session.UseBackend(backend);
            backend.SetWantLogOn(true);
            long now = Environment.TickCount64;
            byte[] stillRetrying = [1, 0, 0, 0];
            byte[] givenUp = [0, 0, 0, 0];

            // A logon Steam refuses: the answer, with the attempts going on.
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.Fail, steamId: 0, publicIp: 0, country: string.Empty);
            (int id, byte[] payload)? callback = ConnectTests.Next(session);
            Check.Equal(102, callback!.Value.id, "SteamServerConnectFailure_t");
            Check.Bytes([.. BitConverter.GetBytes((int)EResult.Fail), .. stillRetrying], callback.Value.payload, "Fail, still retrying");

            // The disconnect behind the refusal is not a second failure, whichever way SteamKit tells of it.
            backend.OnDisconnected(now, userInitiated: true);
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.Fail, steamId: 0, publicIp: 0, country: string.Empty);
            Check.Bytes([.. BitConverter.GetBytes((int)EResult.Fail), .. stillRetrying], ConnectTests.Next(session)!.Value.payload, "the next refusal");
            backend.OnDisconnected(now, userInitiated: false);
            Check.True(ConnectTests.Next(session) == null, "one report for one attempt");

            // A connection that does not come about: NoConnection, and the attempts go on.
            backend.BeginAttempt();
            backend.OnDisconnected(now, userInitiated: false);
            callback = ConnectTests.Next(session);
            Check.Equal(102, callback!.Value.id, "SteamServerConnectFailure_t");
            Check.Bytes([.. BitConverter.GetBytes((int)EResult.NoConnection), .. stillRetrying], callback.Value.payload, "NoConnection, still retrying");
            backend.OnDisconnected(now, userInitiated: true);
            Check.True(ConnectTests.Next(session) == null, "a disconnect of our own is nothing");

            // An answer not on the list is tried again.
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.Timeout, steamId: 0, publicIp: 0, country: string.Empty);
            Check.Bytes([.. BitConverter.GetBytes((int)EResult.Timeout), .. stillRetrying], ConnectTests.Next(session)!.Value.payload, "Timeout is tried again");
            backend.OnDisconnected(now, userInitiated: true);

            // An answer the real client does not reconnect after.
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.AccessDenied, steamId: 0, publicIp: 0, country: string.Empty);
            Check.Bytes([.. BitConverter.GetBytes((int)EResult.AccessDenied), .. givenUp], ConnectTests.Next(session)!.Value.payload, "AccessDenied, not still retrying");
            backend.OnDisconnected(now, userInitiated: true);
            backend.OnDisconnected(now, userInitiated: false);
            Check.True(ConnectTests.Next(session) == null, "and nothing after it");
            backend.Shutdown();
        });

        // InvalidName is taken once, and never again.
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, AppId);
            session.UseBackend(backend);
            backend.SetWantLogOn(true);
            long now = Environment.TickCount64;

            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.InvalidName, steamId: 0, publicIp: 0, country: string.Empty);
            Check.Equal((byte)1, ConnectTests.Next(session)!.Value.payload[4], "the first one is taken: still retrying");
            backend.OnDisconnected(now, userInitiated: true);
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.InvalidName, steamId: 0, publicIp: 0, country: string.Empty);
            Check.Equal((byte)0, ConnectTests.Next(session)!.Value.payload[4], "the second is not");
            backend.Shutdown();
        });

        // Connect and logon budget timeouts must report at most one failure across repeated ticks
        // while waiting for SteamKit's DisconnectedCallback.
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, AppId);
            session.UseBackend(backend);
            backend.SetWantLogOn(true);
            long now = 1_000_000L;

            backend.BeginConnectingForTest(now);
            backend.TickAt(now + 60_000);
            backend.TickAt(now + 60_020);
            backend.TickAt(now + 60_040);
            (int id, byte[] payload)? first = ConnectTests.Next(session);
            Check.True(first != null && first.Value.id == 102, "connect budget timeout emits one SteamServerConnectFailure_t");
            Check.True(ConnectTests.Next(session) == null, "repeated ticks do not flood connect timeout failures");

            // Same for logon budget timeout while connected.
            backend.OnDisconnected(now + 60_060, userInitiated: true);
            backend.BeginAttempt();
            backend.OnConnected(now + 70_000);
            backend.TickAt(now + 130_000);
            backend.TickAt(now + 130_020);
            backend.TickAt(now + 130_040);
            (int id, byte[] payload)? second = ConnectTests.Next(session);
            Check.True(second != null && second.Value.id == 102, "logon budget timeout emits one SteamServerConnectFailure_t");
            Check.True(ConnectTests.Next(session) == null, "repeated ticks do not flood logon timeout failures");
            backend.Shutdown();
        });
    }

    /// <summary>
    /// A logon that was lost is SteamServersDisconnected_t with Steam's reason, one the engine ends
    /// with LogOff the same with OK, and no connect failure on top of either.
    /// </summary>
    public static void Logoffs()
    {
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, AppId);
            session.UseBackend(backend);
            backend.SetWantLogOn(true);
            long now = Environment.TickCount64;

            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, ConnectTests.Next(session)!.Value.id, "SteamServersConnected_t");
            Check.True(session.LoggedOn, "logged on");

            // Logged off by Steam: told as disconnected, reconnected without another word.
            backend.OnLoggedOff(now, EResult.Timeout);
            (int id, byte[] payload)? callback = ConnectTests.Next(session);
            Check.Equal(103, callback!.Value.id, "SteamServersDisconnected_t");
            Check.Bytes(BitConverter.GetBytes((int)EResult.Timeout), callback.Value.payload, "with Steam's reason");
            Check.False(session.LoggedOn, "logged off");
            backend.OnDisconnected(now, userInitiated: false);
            Check.True(ConnectTests.Next(session) == null, "and no SteamServerConnectFailure_t behind it");

            // The connection lost while logged on: NoConnection.
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, ConnectTests.Next(session)!.Value.id, "SteamServersConnected_t again");
            backend.OnDisconnected(now, userInitiated: false);
            callback = ConnectTests.Next(session);
            Check.Equal(103, callback!.Value.id, "SteamServersDisconnected_t");
            Check.Bytes(BitConverter.GetBytes((int)EResult.NoConnection), callback.Value.payload, "a lost connection is NoConnection");
            Check.True(ConnectTests.Next(session) == null, "and nothing else");

            // A logoff the real client does not reconnect after is told the same way.
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, ConnectTests.Next(session)!.Value.id, "SteamServersConnected_t");
            backend.OnLoggedOff(now, EResult.GSLTDenied);
            Check.Bytes(BitConverter.GetBytes((int)EResult.GSLTDenied), ConnectTests.Next(session)!.Value.payload, "GSLTDenied, as Steam said it");
            backend.OnDisconnected(now, userInitiated: false);
            Check.True(ConnectTests.Next(session) == null, "one callback");

            // The engine logs off: the logon is over at once, and reported as ended with OK.
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, ConnectTests.Next(session)!.Value.id, "SteamServersConnected_t once more");
            session.LogOff();
            Check.False(session.LoggedOn, "not logged on from LogOff on");
            Check.Equal(0ul, session.SteamId, "and no SteamID");
            Check.True(ConnectTests.Next(session) == null, "nothing reported before the pump has seen to it");
            backend.BeginLogOff();
            callback = ConnectTests.Next(session);
            Check.Equal(103, callback!.Value.id, "SteamServersDisconnected_t");
            Check.Bytes(BitConverter.GetBytes((int)EResult.OK), callback.Value.payload, "with OK");
            backend.OnDisconnected(now, userInitiated: true);
            Check.True(ConnectTests.Next(session) == null, "and nothing more when the connection is gone");

            // Race: engine calls LogOff(), and the transport disconnects BEFORE BeginLogOff runs.
            // SteamServersDisconnected_t(OK) must still be emitted once and not lost.
            backend.SetWantLogOn(true);
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, ConnectTests.Next(session)!.Value.id, "SteamServersConnected_t before race");
            session.LogOff();
            backend.OnDisconnected(now, userInitiated: false);
            callback = ConnectTests.Next(session);
            Check.True(callback != null && callback.Value.id == 103, "SteamServersDisconnected_t is not lost when disconnect races LogOff");
            Check.Bytes(BitConverter.GetBytes((int)EResult.OK), callback!.Value.payload, "and reports OK");
            Check.True(ConnectTests.Next(session) == null, "once only");

            // Server-initiated close during LoggingOff with an immediate LogOn behind it must not
            // mark the CM bad or impose a retry backoff.
            SteamKit2.Discovery.ServerRecord cm1 = SteamKit2.Discovery.ServerRecord.CreateServer("198.51.100.10", 27017, ProtocolTypes.Tcp);
            SteamKit2.Discovery.ServerRecord cm2 = SteamKit2.Discovery.ServerRecord.CreateServer("198.51.100.11", 27017, ProtocolTypes.Tcp);
            backend.SetWantLogOn(true);
            backend.BeginConnectingForTest(now, cm1);
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            _ = ConnectTests.Next(session);
            session.LogOff();
            backend.BeginLogOff();
            _ = ConnectTests.Next(session);
            backend.SetWantLogOn(true);
            backend.OnDisconnected(now + 50, userInitiated: false);
            Check.Equal(0L, backend.RetryAt, "server-closed LoggingOff imposes no retry backoff for immediate LogOn");
            Check.True(ReferenceEquals(cm1, TinySteamClient.Steam.Network.ServerMemory.Pick([cm1, cm2])), "healthy CM is not marked bad after clean LogOff");
            backend.Shutdown();
        });
    }

    /// <summary>The list of results the real client does not reconnect after, and what its log calls them.</summary>
    public static void Results()
    {
        Check.False(SteamBackend.IsFinalRefusal(EResult.NoConnection, attempts: 0), "NoConnection is tried again");
        Check.False(SteamBackend.IsFinalRefusal(EResult.Fail, attempts: 9), "so is Fail");
        Check.False(SteamBackend.IsFinalRefusal(EResult.Timeout, attempts: 9), "and Timeout");
        Check.False(SteamBackend.IsFinalRefusal(EResult.Busy, attempts: 9), "and Busy");
        Check.False(SteamBackend.IsFinalRefusal(EResult.Banned, attempts: 9), "and Banned, which is not for a game server account");
        Check.False(SteamBackend.IsFinalRefusal(EResult.AccountLoginDeniedThrottle, attempts: 9), "and AccountLoginDeniedThrottle");
        Check.True(SteamBackend.IsFinalRefusal(EResult.InvalidPassword, attempts: 0), "InvalidPassword is not");
        Check.True(SteamBackend.IsFinalRefusal(EResult.AccountNotFound, attempts: 0), "nor AccountNotFound");
        Check.True(SteamBackend.IsFinalRefusal(EResult.AccessDenied, attempts: 0), "nor AccessDenied");
        Check.True(SteamBackend.IsFinalRefusal(EResult.RateLimitExceeded, attempts: 0), "nor RateLimitExceeded");
        Check.True(SteamBackend.IsFinalRefusal(EResult.GSLTDenied, attempts: 0), "nor GSLTDenied");
        Check.True(SteamBackend.IsFinalRefusal(EResult.GSOwnerDenied, attempts: 0), "nor GSOwnerDenied");
        Check.True(SteamBackend.IsFinalRefusal(EResult.GSLTExpired, attempts: 0), "nor GSLTExpired");
        Check.False(SteamBackend.IsFinalRefusal(EResult.InvalidName, attempts: 0), "InvalidName is taken once");
        Check.True(SteamBackend.IsFinalRefusal(EResult.InvalidName, attempts: 1), "and never again");

        Check.Equal("NoConnection (3)", SteamBackend.Describe(EResult.NoConnection), "by name and number");

        // The waits between the attempts, as the README gives them: the first failure costs two seconds.
        Check.Equal(2000L, SteamBackend.RetryDelayMilliseconds(1), "after the first failure");
        Check.Equal(5000L, SteamBackend.RetryDelayMilliseconds(2), "after the second");
        Check.Equal(15000L, SteamBackend.RetryDelayMilliseconds(3), "after the third");

        // The extended result is what a failure is reported with, when the answer carries one; it
        // does not fail a logon that succeeded.
        Check.Equal(EResult.Fail, SteamBackend.RefusalOf(EResult.Fail, (EResult)0), "the result, with no extended one");
        Check.Equal(EResult.RateLimitExceeded, SteamBackend.RefusalOf(EResult.Fail, EResult.RateLimitExceeded), "the extended one behind a failure");
        Check.Equal(EResult.OK, SteamBackend.RefusalOf(EResult.OK, EResult.NoMatch), "a success is a success");

        // Token logon and dynamic AppID resolution when Init runs after backend creation.
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, 0);
            session.UseBackend(backend);
            session.LogOn("  MY_GSLT_TOKEN  ");
            Check.Equal("MY_GSLT_TOKEN", backend.CurrentLogOnToken, "LogOn trims and forwards GSLT token");
            Check.True(session.Init(0, 27015, 0xFFFF, 0, 70, "1.0"), "Init sets session AppID after backend creation");
            Check.Equal(70u, backend.CurrentLogOnAppId(), "backend dynamically resolves updated session AppID");
            session.LogOff();
            Check.Equal(null, backend.CurrentLogOnToken, "LogOff clears stored login token");
            session.LogOn(string.Empty);
            Check.Equal(null, backend.CurrentLogOnToken, "empty token selects anonymous logon");
            backend.Shutdown();
        });
    }
}
