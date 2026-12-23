using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace TinySteamClient.Diagnostics;

/// <summary>
/// Process-wide append-only log file configured through <c>TINYSTEAM_LOG</c>, with UTC date-time
/// timestamps, optional size-based rotation (<c>TINYSTEAM_LOG_MAX_BYTES</c>), and recovery when
/// external tools (e.g. logrotate) move or remove the active file. Disabled by default so
/// production servers pay no I/O or formatting cost unless tracing is explicitly enabled.
/// </summary>
internal static class FileLogger
{
    /// <summary>Environment variable naming the log file path.</summary>
    public const string LogEnv = "TINYSTEAM_LOG";

    /// <summary>Default rotation cap (16 MiB); set TINYSTEAM_LOG_MAX_BYTES=0 to disable size rotation.</summary>
    public const long DefaultMaxBytes = 16L * 1024 * 1024;

    /// <summary>Consecutive write failures after which the log file is given up on (TINYSTEAM_LOG_FAILURES).</summary>
    private static readonly int s_failuresBeforeGivingUp = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_LOG_FAILURES", 3), 1, 100);

    /// <summary>Max log file size in bytes before rotating to <c>.1</c>; 0 disables size rotation.</summary>
    private static readonly long s_maxBytes = ParseMaxBytes(Runtime.GetEnv("TINYSTEAM_LOG_MAX_BYTES"));

    private static readonly Lock s_lock = new();
    private static readonly SearchValues<char> s_lineBreaks = SearchValues.Create("\r\n");

    private static volatile bool s_configured;
    private static volatile RotatingLogSink? s_sink;

    /// <summary>Whether a log file is configured and currently active.</summary>
    public static bool IsEnabled
    {
        get
        {
            if (!s_configured)
            {
                EnsureConfigured();
            }

            return s_sink is { IsActive: true };
        }
    }

    public static void EnsureConfigured()
    {
        if (s_configured)
        {
            return;
        }

        lock (s_lock)
        {
            if (s_configured)
            {
                return;
            }

            string? path = Runtime.GetEnv(LogEnv);
            if (string.IsNullOrWhiteSpace(path))
            {
                s_sink = null;
            }
            else
            {
                RotatingLogSink sink = new(path, s_maxBytes, s_failuresBeforeGivingUp, ReportConsole);
                if (sink.TryOpenInitial())
                {
                    s_sink = sink;
                }
                else
                {
                    sink.Dispose();
                    s_sink = null;
                }
            }

            s_configured = true;
        }
    }

    public static void Write([InterpolatedStringHandlerArgument] ref LogInterpolatedStringHandler handler)
    {
        if (handler.Enabled)
        {
            Write(handler.ToStringAndClear());
        }
    }

    public static void Write(string message)
    {
        if (!s_configured)
        {
            EnsureConfigured();
        }

        s_sink?.Write(message);
    }

    internal static long ParseMaxBytes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || !long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
        {
            return DefaultMaxBytes;
        }

        return value <= 0 ? 0 : Math.Clamp(value, 65_536L, 1_073_741_824L);
    }

    /// <summary>
    /// One line per entry: what the engine and Steam hand over may contain line breaks, which
    /// would let them forge entries of their own.
    /// </summary>
    internal static string OneLine(string message)
    {
        return message.AsSpan().ContainsAny(s_lineBreaks)
            ? message.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            : message;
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

    /// <summary>
    /// Instance log sink backing <see cref="FileLogger"/> and offline rotation/recovery tests.
    /// </summary>
    internal sealed class RotatingLogSink(string path, long maxBytes, int maxFailures, Action<string>? onError = null, int externalCheckIntervalWrites = 64) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly string _path = Path.GetFullPath(path);
        private readonly long _maxBytes = maxBytes;
        private readonly int _maxFailures = Math.Max(maxFailures, 1);
        private readonly int _externalCheckInterval = Math.Max(externalCheckIntervalWrites, 1);
        private StreamWriter? _writer;
        private long _bytesWritten;
        private int _writesSinceExistenceCheck;
        private int _failures;
        private volatile bool _active = true;

        public bool IsActive => _active;

        public bool TryOpenInitial()
        {
            lock (_gate)
            {
                try
                {
                    OpenLocked();
                    string banner = string.Concat(
                        "==== ", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), " pid=",
                        Environment.ProcessId.ToString(CultureInfo.InvariantCulture), " ====\n");
                    _writer!.Write(banner);
                    _bytesWritten += Encoding.UTF8.GetByteCount(banner);
                    return true;
                }
                catch (Exception e)
                {
                    CloseWriterLocked();
                    _active = false;
                    onError?.Invoke("TinySteamClient: cannot open log file: " + e.Message);
                    return false;
                }
            }
        }

        public void Write(string message)
        {
            if (!_active)
            {
                return;
            }

            string line = string.Concat(
                DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                " tid=", Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture),
                " ", OneLine(message), "\n");
            int lineBytes = Encoding.UTF8.GetByteCount(line);

            lock (_gate)
            {
                if (!_active)
                {
                    return;
                }

                try
                {
                    // Detect external log rotation (e.g. logrotate moving/unlinking the active file).
                    if (_writer != null && ++_writesSinceExistenceCheck >= _externalCheckInterval)
                    {
                        _writesSinceExistenceCheck = 0;
                        if (!File.Exists(_path))
                        {
                            CloseWriterLocked();
                        }
                    }

                    if (_writer == null)
                    {
                        OpenLocked();
                    }

                    if (_maxBytes > 0 && _bytesWritten > 0 && _bytesWritten + lineBytes > _maxBytes)
                    {
                        RotateLocked();
                    }

                    _writer!.Write(line);
                    _bytesWritten += lineBytes;
                    _failures = 0;
                }
                catch (Exception e)
                {
                    // A line that cannot be written is not worth an exception per line afterwards:
                    // reopen on the next one, and give up after a few failures in a row.
                    CloseWriterLocked();
                    if (++_failures >= _maxFailures)
                    {
                        _active = false;
                        onError?.Invoke("TinySteamClient: disabling log file: " + e.Message);
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _active = false;
                CloseWriterLocked();
            }
        }

        private void OpenLocked()
        {
            string? directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            FileStream? stream = new(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                _bytesWritten = stream.Length;
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true,
                };
                stream = null;
            }
            finally
            {
                stream?.Dispose();
            }
        }

        private void RotateLocked()
        {
            CloseWriterLocked();
            string backup = _path + ".1";
            if (File.Exists(_path))
            {
                File.Move(_path, backup, overwrite: true);
            }

            OpenLocked();
        }

        private void CloseWriterLocked()
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception)
            {
            }

            _writer = null;
            _bytesWritten = 0;
        }
    }

    /// <summary>Zero-allocation interpolated string handler that skips formatting when logging is off.</summary>
    [InterpolatedStringHandler]
    internal ref struct LogInterpolatedStringHandler
    {
        private DefaultInterpolatedStringHandler _inner;

        public LogInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
        {
            shouldAppend = IsEnabled;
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
}
