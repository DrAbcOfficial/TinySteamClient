using TinySteamClient.Native;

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
        CallbackQueue queue = new(7);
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

        // The AppID: TINYSTEAM_APPID wins, InitGameServer overrides.
        Check.Equal(480u, AppIdentity.Current, "TINYSTEAM_APPID");
        AppIdentity.Set(70);
        Check.Equal(70u, AppIdentity.Current, "Set");
        AppIdentity.Set(0);
        Check.Equal(70u, AppIdentity.Current, "Set(0) keeps the value");
    }
}
