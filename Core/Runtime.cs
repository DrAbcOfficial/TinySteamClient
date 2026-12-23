using SteamKit2;
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using TinySteamClient.Native;
using TinySteamClient.Steam;

namespace TinySteamClient;

/// <summary>Process-wide state of the core: the game server session and the log file.</summary>
internal static class Runtime
{
    /// <summary>Set to a file path to append a trace of everything the core does.</summary>
    public const string LogEnv = "TINYSTEAM_LOG";

    /// <summary>The pipe and user handed to the SDK shim for the game server session.</summary>
    public const int HSteamPipe = 1;
    public const int HSteamUser = 1;

    /// <summary>Consecutive write failures after which the log file is given up on (TINYSTEAM_LOG_FAILURES).</summary>
    private static readonly int s_logFailuresBeforeGivingUp = Math.Clamp(GetEnvInt("TINYSTEAM_LOG_FAILURES", 3), 1, 100);

    private static readonly Lock s_initLock = new();
    private static readonly Lock s_logLock = new();
    private static readonly SearchValues<char> s_lineBreaks = SearchValues.Create("\r\n");
    private static GameServerSession? s_gameServer;
    private static CallbackQueue? s_lastCallbacks;
    private static volatile bool s_initialized;
    private static volatile bool s_logConfigured;
    private static volatile string? s_logPath;
    private static StreamWriter? s_logWriter;
    private static int s_logFailures;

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

            if (!s_logConfigured)
            {
                ConfigureLog();
            }

            s_initialized = true;
        }
    }

    public static string? GetEnv(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>Whether a log file is configured (TINYSTEAM_LOG).</summary>
    public static bool LoggingEnabled
    {
        get
        {
            if (!s_logConfigured)
            {
                ConfigureLog();
            }

            return s_logPath != null;
        }
    }

    public static int GetEnvInt(string name, int fallback)
    {
        return int.TryParse(GetEnv(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
    }

    /// <summary>
    /// Appends an interpolated line to the log file; skipped without evaluating or allocating any
    /// interpolated arguments when logging is disabled.
    /// </summary>
    public static void Log([InterpolatedStringHandlerArgument] ref LogInterpolatedStringHandler handler)
    {
        if (handler.Enabled)
        {
            Log(handler.ToStringAndClear());
        }
    }

    /// <summary>
    /// Appends a line to the file named by TINYSTEAM_LOG; a no-op when the variable is unset. The
    /// file stays open for the life of the process, and two servers may share one.
    /// </summary>
    public static void Log(string message)
    {
        if (!s_logConfigured)
        {
            ConfigureLog();
        }

        string? path = s_logPath;
        if (path == null)
        {
            return;
        }

        string line = string.Concat(
            DateTimeOffset.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            " tid=", Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture),
            " ", OneLine(message), "\n");

        lock (s_logLock)
        {
            if (s_logPath == null)
            {
                return;
            }

            try
            {
                s_logWriter ??= OpenWriter(s_logPath);
                s_logWriter.Write(line);
                s_logFailures = 0;
            }
            catch (Exception e)
            {
                // A line that cannot be written is not worth an exception per line afterwards:
                // reopen on the next one, and give up after a few failures in a row.
                CloseWriter();
                if (++s_logFailures >= s_logFailuresBeforeGivingUp)
                {
                    s_logPath = null;
                    ReportConsole("TinySteamClient: disabling log file: " + e.Message);
                }
            }
        }
    }

    private static void ConfigureLog()
    {
        lock (s_logLock)
        {
            if (s_logConfigured)
            {
                return;
            }

            string? path = GetEnv(LogEnv);
            if (path == null || string.IsNullOrWhiteSpace(path))
            {
                s_logPath = null;
            }
            else
            {
                try
                {
                    string full = Path.GetFullPath(path);
                    string? directory = Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    s_logWriter = OpenWriter(full);
                    s_logPath = full;
                    s_logWriter.Write(string.Concat(
                        "==== ", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), " pid=",
                        Environment.ProcessId.ToString(CultureInfo.InvariantCulture), " ====\n"));
                }
                catch (Exception e)
                {
                    CloseWriter();
                    s_logPath = null;
                    ReportConsole("TinySteamClient: cannot open log file: " + e.Message);
                }
            }

            s_logConfigured = true;
        }
    }

    private static StreamWriter OpenWriter(string path)
    {
        return new StreamWriter(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    private static void CloseWriter()
    {
        try
        {
            s_logWriter?.Dispose();
        }
        catch (Exception)
        {
        }

        s_logWriter = null;
    }

    /// <summary>
    /// One line per entry: what the engine and Steam hand over may contain line breaks, which
    /// would let them forge entries of their own.
    /// </summary>
    private static string OneLine(string message)
    {
        return message.AsSpan().ContainsAny(s_lineBreaks)
            ? message.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            : message;
    }

    /// <summary>Zero-allocation interpolated string handler that skips formatting when logging is off.</summary>
    [InterpolatedStringHandler]
    internal ref struct LogInterpolatedStringHandler
    {
        private DefaultInterpolatedStringHandler _inner;

        public LogInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
        {
            shouldAppend = LoggingEnabled;
            Enabled = shouldAppend;
            _inner = shouldAppend
                ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
                : default;
        }

        public bool Enabled { get; }

        public void AppendLiteral(string value) => _inner.AppendLiteral(value);

        public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);

        public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);

        public void AppendFormatted(string? value) => _inner.AppendFormatted(value);

        public void AppendFormatted(object? value) => _inner.AppendFormatted(value);

        public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);

        public string ToStringAndClear() => _inner.ToStringAndClear();
    }

    private static void ReportConsole(string message)
    {
        // stderr may be closed or invalid in the host process; that must not turn into an exception.
        try
        {
            Console.Error.WriteLine(message);
        }
        catch (Exception)
        {
        }
    }
}
