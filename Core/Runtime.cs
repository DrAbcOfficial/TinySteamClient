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

    /// <summary>The pipe and user handed to the SDK shim for the game server session.</summary>
    public const int HSteamPipe = 1;
    public const int HSteamUser = 1;

    private static readonly Lock s_initLock = new();
    private static GameServerSession? s_gameServer;
    private static CallbackQueue? s_lastCallbacks;
    private static volatile bool s_initialized;

    /// <summary>The game server session, while one exists.</summary>
    public static GameServerSession? GameServer => Volatile.Read(ref s_gameServer);

    /// <summary>
    /// The callback queue of the latest session, kept after the session is released: a
    /// FreeLastCallback that arrives then still reaches the payload the shim was handed.
    /// </summary>
    public static CallbackQueue? LastCallbacks => Volatile.Read(ref s_lastCallbacks);

    /// <summary>
    /// Starts the game server session and reports its pipe. Returns the user handle, or 0 for an
    /// account type that is not a game server or while a session already exists.
    /// </summary>
    public static int CreateLocalUser(out int pipe, int accountType)
    {
        EnsureInitialized();

        GameServerSession session;
        CallbackQueue? previousCallbacks;
        lock (s_initLock)
        {
            if (accountType is not ((int)EAccountType.GameServer or (int)EAccountType.AnonGameServer) || s_gameServer != null)
            {
                pipe = 0;
                return 0;
            }

            session = s_gameServer = new GameServerSession();
            previousCallbacks = Interlocked.Exchange(ref s_lastCallbacks, session.Callbacks);
        }

        // The previous session is gone and no FreeLastCallback can reach its queue any more.
        previousCallbacks?.Dispose();

        Log("CreateLocalUser: game server session started");
        pipe = HSteamPipe;
        return HSteamUser;
    }

    /// <summary>Ends the session: logs off from Steam and forgets everything the engine told us.</summary>
    public static void ReleaseUser(int pipe, int user)
    {
        GameServerSession? session;
        lock (s_initLock)
        {
            if (pipe != HSteamPipe || user != HSteamUser || s_gameServer == null)
            {
                return;
            }

            session = s_gameServer;
            s_gameServer = null;
        }

        Log("ReleaseUser: shutting down the game server session");
        session.Shutdown();
    }

    public static bool HasGameServer(int pipe, int user)
    {
        return pipe == HSteamPipe && user == HSteamUser && GameServer != null;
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
