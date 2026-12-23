using SteamKit2;
using SteamKit2.Discovery;
using TinySteamClient.Diagnostics;
using TinySteamClient.Native;
using TinySteamClient.Steam;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Tests;

internal static unsafe class SupportTests
{
    public static void Run()
    {
        // Strings handed to the engine stay valid, and the same text is handed out once.
        nint first = NativeText.Intern("héllo");
        Check.Equal(first, NativeText.Intern("héllo"), "the same text is interned once");
        Check.Equal("héllo", NativeText.Read(first), "the text reads back");
        Check.Equal(null, NativeText.Read(0), "null is null");

        // The callback queue: one callback at a time, freed by the matching release.
        using CallbackQueue queue = new(7);
        queue.Post(CallbackId.GSPolicyResponse, [1]);
        queue.PostEmpty(CallbackId.SteamServersConnected);
        Check.True(queue.TryGet(out int user, out int id, out nint payload, out int size), "the first callback");
        Check.Equal(7, user, "belongs to the user");
        Check.Equal((int)CallbackId.GSPolicyResponse, id, "first callback id");
        Check.Equal(1, size, "first callback size");
        Check.Equal((byte)1, *(byte*)payload, "first callback payload");
        Check.False(queue.TryGet(out _, out _, out _, out _), "the next callback waits for the release");
        queue.Release();
        Check.True(queue.TryGet(out _, out id, out _, out size), "the second callback");
        Check.Equal((int)CallbackId.SteamServersConnected, id, "second callback id");
        queue.Release();
        Check.False(queue.TryGet(out _, out _, out _, out _), "the empty queue");
        queue.Release();

        // Bounded capacity and Close(): posts beyond the cap or after Close() are discarded safely.
        using (CallbackQueue bounded = new(7, maxQueued: 64))
        {
            for (int i = 0; i < 96; i++)
            {
                bounded.PostEmpty(CallbackId.SteamServersConnected);
            }

            int drained = 0;
            while (bounded.TryGet(out _, out _, out _, out _))
            {
                bounded.Release();
                drained++;
            }

            Check.Equal(64, drained, "callback queue stops at its bound");

            bounded.Post(CallbackId.GSPolicyResponse, [1]);
            Check.True(bounded.TryGet(out _, out _, out nint held, out _), "a callback handed out before Close");
            bounded.Close();
            Check.Equal((byte)1, *(byte*)held, "the handed-out payload survives Close until Release");
            bounded.PostEmpty(CallbackId.SteamServersConnected);
            bounded.Release();
            Check.False(bounded.TryGet(out _, out _, out _, out _), "posts after Close are ignored");
        }

        // The session latch: one game server session at a time, with monotonic handles and safe
        // retired-queue lifetime across restarts so an in-flight callback is never freed early.
        Check.Equal(0, Runtime.CreateLocalUser(out int pipe, 1), "an account type that is no game server");
        Check.Equal(0, pipe, "no pipe");
        int user1 = Runtime.CreateLocalUser(out int pipe1, 4);
        Check.True(user1 > 0 && pipe1 == user1, "the anonymous game server gets a positive handle");
        Check.Equal(0, Runtime.CreateLocalUser(out _, 3), "a second session is refused while active");
        Check.True(Runtime.HasGameServer(pipe1, user1), "HasGameServer");
        Check.False(Runtime.HasGameServer(pipe1, user1 + 1), "HasGameServer with another user");

        // Hand out a callback from session 1, release session 1, AND start session 2 before
        // FreeLastCallback(pipe1) arrives: the payload must remain valid and session 2 must get a
        // distinct handle unaffected by stale calls for pipe1.
        CallbackQueue session1Callbacks = CurrentSession().Callbacks;
        session1Callbacks.Post(CallbackId.GSPolicyResponse, [42]);
        Check.True(session1Callbacks.TryGet(out _, out _, out nint heldPayload, out _), "fetched callback from session 1");
        Runtime.ReleaseUser(pipe1, user1);
        Check.True(Runtime.GameServer == null, "session 1 is gone");
        Check.False(Runtime.HasGameServer(pipe1, user1), "HasGameServer after ReleaseUser");
        Check.True(Runtime.HasRetiredCallbacks(pipe1), "retired queue stays alive while a payload is still checked out");

        int user2 = Runtime.CreateLocalUser(out int pipe2, 3);
        Check.True(user2 > user1 && pipe2 == user2, "new session gets a monotonically higher handle");
        Check.Equal((byte)42, *(byte*)heldPayload, "in-flight payload from session 1 stays valid across session 2 creation");

        CallbackQueue session2Callbacks = CurrentSession().Callbacks;
        session2Callbacks.Post(CallbackId.GSPolicyResponse, [99]);
        Check.True(session2Callbacks.TryGet(out _, out _, out nint session2Payload, out _), "fetched callback from session 2");

        // Stale ReleaseUser and FreeLastCallback for pipe1 must release pipe1 only, leaving session 2 intact.
        Runtime.ReleaseUser(pipe1, user1);
        Check.True(Runtime.HasGameServer(pipe2, user2), "stale ReleaseUser(pipe1) cannot touch session 2");
        Runtime.FreeLastCallback(pipe1);
        Check.False(Runtime.HasRetiredCallbacks(pipe1), "FreeLastCallback(pipe1) frees and cleans up retired queue");
        Check.Equal((byte)99, *(byte*)session2Payload, "session 2 payload is untouched by FreeLastCallback(pipe1)");
        Runtime.FreeLastCallback(pipe2);
        Runtime.ReleaseUser(pipe2, user2);
        Check.False(Runtime.HasRetiredCallbacks(pipe2), "idle retired queue is pruned immediately on ReleaseUser");

        // Log interpolation skips argument evaluation entirely when logging is disabled.
        if (!Runtime.LoggingEnabled)
        {
            bool evaluated = false;
            string SideEffect()
            {
                evaluated = true;
                return "evaluated";
            }

            Runtime.Log($"should not run: {SideEffect()}");
            Check.False(evaluated, "disabled log handler skips interpolated argument evaluation");
        }

        // IPv4 extension formatting matches dotted decimal host-order addresses.
        Check.Equal("0.0.0.0", 0u.ToIPv4String(), "zero IPv4");
        Check.Equal("192.0.2.10", 0xC000020Au.ToIPv4String(), "non-zero IPv4");

        // The AppID: TINYSTEAM_APPID wins, InitGameServer overrides.
        Check.Equal(480u, AppIdentity.Current, "TINYSTEAM_APPID");
        AppIdentity.Set(70);
        Check.Equal(70u, AppIdentity.Current, "Set");
        AppIdentity.Set(0);
        Check.Equal(70u, AppIdentity.Current, "Set(0) keeps the value");

        // The country: interned when it is set, so that reading it is neither a lock nor a lookup.
        Utils.IpCountryCode = "DE";
        nint country = Utils.IpCountry;
        Check.Equal("DE", NativeText.Read(country), "the country the engine is handed");
        Check.Equal(country, Utils.IpCountry, "and reading it again hands out the same pointer");
        Utils.IpCountryCode = "US";
        Check.Equal("US", NativeText.Read(Utils.IpCountry), "a new country replaces it");

        // The CM endpoints an attempt failed on: never-failed TCP beats failed endpoints and beats
        // never-failed WebSocket, while never-failed WebSocket serves as fallback once TCP endpoints
        // have failed; unsupported protocols (UDP) are never picked.
        ServerRecord tcp1 = ServerRecord.CreateServer("192.0.2.1", 27017, ProtocolTypes.Tcp);
        ServerRecord tcp2 = ServerRecord.CreateServer("192.0.2.2", 27017, ProtocolTypes.Tcp);
        ServerRecord tcp3 = ServerRecord.CreateServer("192.0.2.3", 27017, ProtocolTypes.Tcp);
        ServerRecord socket = ServerRecord.CreateServer("192.0.2.4", 443, ProtocolTypes.WebSocket);
        ServerRecord udp = ServerRecord.CreateServer("192.0.2.5", 27017, ProtocolTypes.Udp);

        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([tcp1, tcp2, tcp3, socket, udp])), "the first healthy TCP of a mixed list");
        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([socket, udp, tcp1])), "healthy TCP is preferred over healthy WebSocket");
        ServerMemory.MarkBad(tcp1);
        Check.True(ReferenceEquals(tcp2, ServerMemory.Pick([tcp1, tcp2, tcp3, socket, udp])), "a failed TCP endpoint is passed over");
        ServerMemory.MarkBad(tcp2);
        ServerMemory.MarkBad(tcp3);
        Check.True(ReferenceEquals(socket, ServerMemory.Pick([tcp1, tcp2, tcp3, socket, udp])), "healthy WebSocket serves as fallback when all TCP endpoints failed");
        ServerMemory.MarkBad(socket);
        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([tcp1, tcp2, tcp3, socket, udp])), "the oldest failure comes first once all supported endpoints failed");
        Check.True(ServerMemory.Pick([udp]) == null, "UDP-only endpoints are never picked");
        ServerMemory.MarkGood(tcp1);
        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([tcp1, tcp2, tcp3, socket])), "a good TCP endpoint is picked again");

        // A backend that is shutting down refuses work instead of throwing: the engine hands work
        // over at any moment, including while the session is being released, and the caller has to
        // be able to undo what it did. Built but never started, so nothing reaches the network.
        SessionTests.WithSession(session =>
        {
            SteamBackend backend = new(session, 480);
            Check.True(backend.RequestGroupStatus(1, 2), "work is queued while the backend is open");
            Check.True(backend.RemoveFromMasterServer(), "the server's removal from the master server's list too");
            backend.Shutdown();
            Check.False(backend.RequestGroupStatus(1, 2), "and refused once it is shutting down");
            Check.False(backend.SubmitRawTicket(1, [1, 2, 3], 480), "a ticket too");
            Check.False(backend.RemoveFromMasterServer(), "a removal too");
            backend.Shutdown();
            Check.False(backend.RequestGroupStatus(1, 2), "a second Shutdown changes nothing");
        });

        // RotatingLogSink: ISO UTC date-time prefix, line-break escaping, size rotation to .1,
        // and reopening after external deletion (e.g. logrotate).
        Check.Equal(FileLogger.DefaultMaxBytes, FileLogger.ParseMaxBytes(null), "default log max bytes");
        Check.Equal(0L, FileLogger.ParseMaxBytes("0"), "0 disables log size rotation");
        Check.Equal(65_536L, FileLogger.ParseMaxBytes("100"), "small positive max bytes clamped to 64 KiB");

        string logDir = Path.Combine(Path.GetTempPath(), "tinysteam-log-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(logDir);
        try
        {
            string logPath = Path.Combine(logDir, "server.log");
            using (FileLogger.RotatingLogSink sink = new(logPath, maxBytes: 256, maxFailures: 3, externalCheckIntervalWrites: 2))
            {
                Check.True(sink.TryOpenInitial(), "initial log open");
                sink.Write("line one\nforged");
                string firstContent = ReadShared(logPath);
                Check.True(firstContent.Contains("line one\\nforged", StringComparison.Ordinal), "embedded newline is escaped");
                Check.True(firstContent.Contains(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal), "log line includes UTC date");

                // Trigger size rotation into server.log.1.
                for (int i = 0; i < 8; i++)
                {
                    sink.Write("payload-" + new string('x', 40) + "-" + i);
                }

                Check.True(File.Exists(logPath + ".1"), "size limit rotates previous log to .1");
                Check.True(File.Exists(logPath), "new active log file exists after rotation");

                // Simulate external rotation/removal and ensure the sink reopens cleanly.
                File.Delete(logPath);
                sink.Write("after-delete-1");
                sink.Write("after-delete-2");
                Check.True(File.Exists(logPath), "sink recreates active log after external deletion");
                Check.True(ReadShared(logPath).Contains("after-delete-2", StringComparison.Ordinal), "post-recovery entry written");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(logDir, recursive: true);
            }
            catch (Exception)
            {
            }
        }
    }

    private static string ReadShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    private static GameServerSession CurrentSession() => Runtime.GameServer ?? throw new Exception("no active session");
}
