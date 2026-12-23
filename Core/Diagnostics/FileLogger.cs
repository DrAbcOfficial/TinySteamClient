using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace TinySteamClient.Diagnostics;

/// <summary>
/// Process-wide append-only log file configured through <c>TINYSTEAM_LOG</c>. Disabled by default
/// so production servers pay no I/O or formatting cost unless tracing is explicitly enabled.
/// </summary>
internal static class FileLogger
{
    /// <summary>Environment variable naming the log file path.</summary>
    public const string LogEnv = "TINYSTEAM_LOG";

    /// <summary>Consecutive write failures after which the log file is given up on (TINYSTEAM_LOG_FAILURES).</summary>
    private static readonly int s_failuresBeforeGivingUp = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_LOG_FAILURES", 3), 1, 100);

    private static readonly Lock s_lock = new();
    private static readonly SearchValues<char> s_lineBreaks = SearchValues.Create("\r\n");

    private static volatile bool s_configured;
    private static volatile string? s_path;
    private static StreamWriter? s_writer;
    private static int s_failures;

    /// <summary>Whether a log file is configured and currently active.</summary>
    public static bool IsEnabled
    {
        get
        {
            if (!s_configured)
            {
                EnsureConfigured();
            }

            return s_path != null;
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
            if (path == null || string.IsNullOrWhiteSpace(path))
            {
                s_path = null;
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

                    s_writer = OpenWriter(full);
                    s_path = full;
                    s_writer.Write(string.Concat(
                        "==== ", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), " pid=",
                        Environment.ProcessId.ToString(CultureInfo.InvariantCulture), " ====\n"));
                }
                catch (Exception e)
                {
                    CloseWriter();
                    s_path = null;
                    ReportConsole("TinySteamClient: cannot open log file: " + e.Message);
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

        string? path = s_path;
        if (path == null)
        {
            return;
        }

        string line = string.Concat(
            DateTimeOffset.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            " tid=", Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture),
            " ", OneLine(message), "\n");

        lock (s_lock)
        {
            if (s_path == null)
            {
                return;
            }

            try
            {
                s_writer ??= OpenWriter(s_path);
                s_writer.Write(line);
                s_failures = 0;
            }
            catch (Exception e)
            {
                // A line that cannot be written is not worth an exception per line afterwards:
                // reopen on the next one, and give up after a few failures in a row.
                CloseWriter();
                if (++s_failures >= s_failuresBeforeGivingUp)
                {
                    s_path = null;
                    ReportConsole("TinySteamClient: disabling log file: " + e.Message);
                }
            }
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
            s_writer?.Dispose();
        }
        catch (Exception)
        {
        }

        s_writer = null;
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
