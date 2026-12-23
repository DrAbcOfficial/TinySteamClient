using SteamKit2;
using SteamKit2.Discovery;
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

        // The session latch: one game server session at a time.
        Check.Equal(0, Runtime.CreateLocalUser(out int pipe, 1), "an account type that is no game server");
        Check.Equal(0, pipe, "no pipe");
        Check.Equal(1, Runtime.CreateLocalUser(out pipe, 4), "the anonymous game server");
        Check.Equal(Runtime.HSteamPipe, pipe, "the pipe");
        Check.Equal(0, Runtime.CreateLocalUser(out _, 3), "a second session");
        Check.True(Runtime.HasGameServer(Runtime.HSteamPipe, Runtime.HSteamUser), "HasGameServer");
        Check.False(Runtime.HasGameServer(Runtime.HSteamPipe, 2), "HasGameServer with another user");
        CallbackQueue last = Runtime.LastCallbacks ?? throw new Exception("no callback queue");
        Runtime.ReleaseUser(Runtime.HSteamPipe, Runtime.HSteamUser);
        Check.True(Runtime.GameServer == null, "the session is gone");
        Check.False(Runtime.HasGameServer(Runtime.HSteamPipe, Runtime.HSteamUser), "HasGameServer after ReleaseUser");
        Check.True(ReferenceEquals(last, Runtime.LastCallbacks), "the queue stays reachable for a late FreeLastCallback");
        Runtime.ReleaseUser(Runtime.HSteamPipe, Runtime.HSteamUser);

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

        // The CM endpoints an attempt failed on: one that never failed beats one that did, the
        // oldest failure beats a newer one, and a websocket endpoint is never a candidate.
        ServerRecord tcp1 = ServerRecord.CreateServer("192.0.2.1", 27017, ProtocolTypes.Tcp);
        ServerRecord tcp2 = ServerRecord.CreateServer("192.0.2.2", 27017, ProtocolTypes.Tcp);
        ServerRecord tcp3 = ServerRecord.CreateServer("192.0.2.3", 27017, ProtocolTypes.Tcp);
        ServerRecord socket = ServerRecord.CreateServer("192.0.2.4", 27017, ProtocolTypes.WebSocket);

        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([tcp1, tcp2, tcp3, socket])), "the first of a list nothing failed on");
        ServerMemory.MarkBad(tcp1);
        Check.True(ReferenceEquals(tcp2, ServerMemory.Pick([tcp1, tcp2, tcp3, socket])), "a failed endpoint is passed over");
        ServerMemory.MarkBad(tcp2);
        ServerMemory.MarkBad(tcp3);
        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([tcp1, tcp2, tcp3, socket])), "the oldest failure comes first once all of them failed");
        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([socket, tcp1])), "a websocket endpoint is never picked");
        ServerMemory.MarkGood(tcp1);
        Check.True(ReferenceEquals(tcp1, ServerMemory.Pick([tcp1, tcp2, tcp3])), "a good endpoint is picked again");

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
    }
}
