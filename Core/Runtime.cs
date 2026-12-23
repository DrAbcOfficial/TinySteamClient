using SteamKit2;
using System.Globalization;
using System.Runtime.CompilerServices;
using TinySteamClient.Diagnostics;
using TinySteamClient.Native;
using TinySteamClient.Steam;

namespace TinySteamClient;

/// <summary>Process-wide session registry and environment access for the core.</summary>
internal static class Runtime
{
    /// <summary>Set to a file path to append a trace of everything the core does.</summary>
    public const string LogEnv = FileLogger.LogEnv;

    /// <summary>Upper bound on retired queues retained for late FreeLastCallback calls from leaky callers.</summary>
    private const int MaxRetiredCallbacks = 16;

    private static readonly Lock s_initLock = new();
    private static readonly Lock s_retiredLock = new();
    private static readonly OrderedDictionary<int, CallbackQueue> s_retiredCallbacks = [];
    private static GameServerSession? s_gameServer;
    private static int s_nextHandle;
    private static volatile bool s_initialized;

    /// <summary>The game server session, while one exists.</summary>
    public static GameServerSession? GameServer => Volatile.Read(ref s_gameServer);

    /// <summary>
    /// Starts the game server session and reports its pipe. Returns the user handle, or 0 for an
    /// account type that is not a game server or while a session already exists. Handles increase
    /// monotonically across restarts so stale ReleaseUser / BReleaseSteamPipe / FreeLastCallback
    /// calls from a previous session cannot affect a newly created one.
    /// </summary>
    public static int CreateLocalUser(out int pipe, int accountType)
    {
        EnsureInitialized();

        int handle;
        lock (s_initLock)
        {
            if (accountType is not ((int)EAccountType.GameServer or (int)EAccountType.AnonGameServer) || s_gameServer != null)
            {
                pipe = 0;
                return 0;
            }

            handle = NextHandleLocked();
            Volatile.Write(ref s_gameServer, new GameServerSession(handle, handle));
        }

        Log($"CreateLocalUser: game server session started (pipe={handle}, user={handle})");
        pipe = handle;
        return handle;
    }

    /// <summary>Ends the session: logs off from Steam and forgets everything the engine told us.</summary>
    public static void ReleaseUser(int pipe, int user)
    {
        GameServerSession? session;
        lock (s_initLock)
        {
            if (s_gameServer == null || s_gameServer.Pipe != pipe || s_gameServer.User != user)
            {
                return;
            }

            session = s_gameServer;
            // Register the queue before clearing s_gameServer so a concurrent FreeLastCallback
            // always finds it without racing session teardown or freeing an in-flight payload.
            RetireCallbacks(pipe, session.Callbacks);
            Volatile.Write(ref s_gameServer, null);
        }

        Log($"ReleaseUser: shutting down the game server session (pipe={pipe}, user={user})");
        session.Shutdown();
        PruneRetiredIfIdle(pipe, session.Callbacks);
    }

    public static bool HasGameServer(int pipe, int user)
    {
        GameServerSession? session = GameServer;
        return session != null && session.Pipe == pipe && session.User == user;
    }

    /// <summary>
    /// Releases the last handed-out callback payload for <paramref name="pipe"/>, whether the
    /// session is still active or has already been retired while the shim finished dispatching.
    /// </summary>
    public static void FreeLastCallback(int pipe)
    {
        GameServerSession? active = GameServer;
        if (active != null && active.Pipe == pipe)
        {
            active.Callbacks.Release();
            return;
        }

        CallbackQueue? retired;
        lock (s_retiredLock)
        {
            s_retiredCallbacks.TryGetValue(pipe, out retired);
        }

        if (retired == null)
        {
            return;
        }

        if (retired.ReleaseAndCheckClosed())
        {
            bool removed = false;
            lock (s_retiredLock)
            {
                if (s_retiredCallbacks.TryGetValue(pipe, out CallbackQueue? current) && ReferenceEquals(current, retired))
                {
                    s_retiredCallbacks.Remove(pipe);
                    removed = true;
                }
            }

            if (removed)
            {
                retired.Dispose();
            }
        }
    }

    internal static bool HasRetiredCallbacks(int pipe)
    {
        lock (s_retiredLock)
        {
            return s_retiredCallbacks.ContainsKey(pipe);
        }
    }

    private static int NextHandleLocked()
    {
        s_nextHandle = s_nextHandle == int.MaxValue ? 1 : s_nextHandle + 1;
        return s_nextHandle;
    }

    private static void RetireCallbacks(int pipe, CallbackQueue callbacks)
    {
        CallbackQueue? evicted = null;
        lock (s_retiredLock)
        {
            s_retiredCallbacks[pipe] = callbacks;
            if (s_retiredCallbacks.Count > MaxRetiredCallbacks)
            {
                KeyValuePair<int, CallbackQueue> oldest = s_retiredCallbacks.GetAt(0);
                s_retiredCallbacks.RemoveAt(0);
                evicted = oldest.Value;
            }
        }

        evicted?.Dispose();
    }

    private static void PruneRetiredIfIdle(int pipe, CallbackQueue callbacks)
    {
        if (callbacks.HasPendingRelease)
        {
            return;
        }

        bool removed = false;
        lock (s_retiredLock)
        {
            if (s_retiredCallbacks.TryGetValue(pipe, out CallbackQueue? current)
                && ReferenceEquals(current, callbacks)
                && !callbacks.HasPendingRelease)
            {
                s_retiredCallbacks.Remove(pipe);
                removed = true;
            }
        }

        if (removed)
        {
            callbacks.Dispose();
        }
    }

    private static void EnsureInitialized()
    {
        if (s_initialized)
        {
            return;
        }

        lock (s_initLock)
        {
            if (s_initialized)
            {
                return;
            }

            FileLogger.EnsureConfigured();
            s_initialized = true;
        }
    }

    public static string? GetEnv(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>Whether a log file is configured (TINYSTEAM_LOG).</summary>
    public static bool LoggingEnabled => FileLogger.IsEnabled;

    public static int GetEnvInt(string name, int fallback)
    {
        return int.TryParse(GetEnv(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
    }

    /// <summary>
    /// Appends an interpolated line to the log file; skipped without evaluating or allocating any
    /// interpolated arguments when logging is disabled.
    /// </summary>
    public static void Log([InterpolatedStringHandlerArgument] ref FileLogger.LogInterpolatedStringHandler handler)
    {
        FileLogger.Write(ref handler);
    }

    /// <summary>Appends a line to the file named by TINYSTEAM_LOG; a no-op when unset.</summary>
    public static void Log(string message) => FileLogger.Write(message);
}
