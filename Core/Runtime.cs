using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TinySteamClient.Steam;

namespace TinySteamClient;

/// <summary>Process-wide state of the core: the game server session, the log file, module pinning.</summary>
internal static unsafe class Runtime
{
    /// <summary>Set to a file path to append a trace of everything the core does.</summary>
    public const string LogEnv = "TINYSTEAM_LOG";

    /// <summary>The pipe and user handed to the SDK shim for the game server session.</summary>
    public const int HSteamPipe = 1;
    public const int HSteamUser = 1;

    private const int AccountTypeGameServer = 3;
    private const int AccountTypeAnonGameServer = 4;

    private const uint GET_MODULE_HANDLE_EX_FLAG_PIN = 0x1;
    private const uint GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 0x4;
    private const int RTLD_NOW = 2;
    private const int RTLD_NODELETE = 0x1000;

    private static readonly object s_initLock = new();
    private static readonly object s_logLock = new();
    private static GameServerSession? s_gameServer;
    private static volatile bool s_initialized;
    private static string? s_logPath;
    private static bool s_logConfigured;
#pragma warning disable CS0649 // only its address matters
    private static byte s_anchor;
#pragma warning restore CS0649

    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public nint FileName;
        public nint BaseAddress;
        public nint SymbolName;
        public nint SymbolAddress;
    }

    /// <summary>The game server session, while one exists.</summary>
    public static GameServerSession? GameServer => Volatile.Read(ref s_gameServer);

    /// <summary>
    /// Starts the game server session and reports its pipe. Returns the user handle, or 0 for an
    /// account type that is not a game server or while a session already exists.
    /// </summary>
    public static int CreateLocalUser(out int pipe, int accountType)
    {
        EnsureInitialized();

        GameServerSession session;
        lock (s_initLock)
        {
            if (accountType is not (AccountTypeGameServer or AccountTypeAnonGameServer) || s_gameServer != null)
            {
                pipe = 0;
                return 0;
            }

            session = s_gameServer = new GameServerSession();
        }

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

            PinModule();
            s_initialized = true;
        }
    }

    /// <summary>
    /// The SDK shim FreeLibrary()s / dlclose()s the steamclient module when the game server shuts
    /// down, and loads it again on the next start. A .NET runtime cannot be unloaded, so this module
    /// is pinned in the process instead: the handle stays valid and the next load returns the same
    /// module. TINYSTEAM_NOPIN turns this off for hosts that never unload a library.
    /// </summary>
    private static void PinModule()
    {
        if (GetEnv("TINYSTEAM_NOPIN") != null)
        {
            return;
        }

        nint anchor = (nint)Unsafe.AsPointer(ref s_anchor);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // The address alone identifies the module; no name lookup is involved.
                if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, anchor, out _) == 0)
                {
                    throw new Exception("GetModuleHandleExW failed with error " + Marshal.GetLastWin32Error());
                }

                return;
            }

            // Re-opening our own file by path with RTLD_NODELETE pins it in the loader's namespace.
            string? path = FindMappedPath(anchor);
            if (path == null)
            {
                if (OperatingSystem.IsMacOS())
                {
                    if (dladdrLibc(anchor, out DlInfo info) != 0 && info.FileName != 0)
                    {
                        path = Marshal.PtrToStringUTF8(info.FileName);
                    }
                }
                else if (dladdr(anchor, out DlInfo info) != 0 && info.FileName != 0)
                {
                    path = Marshal.PtrToStringUTF8(info.FileName);
                }
            }

            if (path == null)
            {
                throw new Exception("could not determine the path of this module");
            }

            if (OperatingSystem.IsMacOS())
            {
                dlopenLibc(path, RTLD_NOW | RTLD_NODELETE);
            }
            else
            {
                dlopen(path, RTLD_NOW | RTLD_NODELETE);
            }
        }
        catch (Exception e)
        {
            Log("module pinning failed: " + e.Message);
        }
    }

    /// <summary>The real file backing the mapping that contains <paramref name="address"/> (/proc/self/maps).</summary>
    private static string? FindMappedPath(nint address)
    {
        if (!File.Exists("/proc/self/maps"))
        {
            return null;
        }

        string prefix = unchecked((ulong)address).ToString("x", CultureInfo.InvariantCulture);
        foreach (string line in File.ReadLines("/proc/self/maps"))
        {
            // "<start>-<end> <perms> <offset> <dev> <inode>   <path>"
            int dash = line.IndexOf('-');
            if (dash <= 0 || !line.AsSpan(0, dash).SequenceEqual(prefix))
            {
                continue;
            }

            int pathStart = line.IndexOf("   ", StringComparison.Ordinal);
            if (pathStart < 0)
            {
                continue;
            }

            string path = line.Substring(pathStart + 3).TrimEnd();
            const string deletedSuffix = " (deleted)";
            return path.EndsWith(deletedSuffix, StringComparison.Ordinal) ? path[..^deletedSuffix.Length] : path;
        }

        return null;
    }

    public static string? GetEnv(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>Whether a log file is configured (TINYSTEAM_LOG).</summary>
    public static bool LoggingEnabled => s_logPath != null;

    public static int GetEnvInt(string name, int fallback)
    {
        return int.TryParse(GetEnv(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
    }

    /// <summary>Appends a line to the file named by TINYSTEAM_LOG; a no-op when the variable is unset.</summary>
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
            " ", message, "\n");

        lock (s_logLock)
        {
            try
            {
                File.AppendAllText(path, line);
            }
            catch (Exception e)
            {
                s_logPath = null;
                ReportConsole("TinySteamClient: disabling log file: " + e.Message);
            }
        }
    }

    private static void ConfigureLog()
    {
        string? path = GetEnv(LogEnv);
        if (path == null || string.IsNullOrWhiteSpace(path))
        {
            s_logPath = null;
        }
        else
        {
            try
            {
                string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.AppendAllText(path, string.Concat(
                    "==== ", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), " pid=",
                    Environment.ProcessId.ToString(CultureInfo.InvariantCulture), " ====\n"));
                s_logPath = path;
            }
            catch (Exception e)
            {
                s_logPath = null;
                ReportConsole("TinySteamClient: cannot open log file: " + e.Message);
            }
        }

        s_logConfigured = true;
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

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetModuleHandleExW(uint dwFlags, nint lpModuleName, out nint phModule);

    // macOS has no libc.so.6: its libc is libSystem and dlopen / dladdr come from there directly.
    [DllImport("libc", EntryPoint = "dlopen")]
    private static extern nint dlopenLibc(string filename, int flags);

    [DllImport("libc", EntryPoint = "dladdr")]
    private static extern int dladdrLibc(nint address, out DlInfo info);

    [DllImport("libc.so.6")]
    private static extern nint dlopen(string filename, int flags);

    [DllImport("libc.so.6")]
    private static extern int dladdr(nint address, out DlInfo info);
}
