using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;
using System.Net;
using System.Net.Sockets;

namespace TinySteamClient.Steam.Network;

/// <summary>
/// The CM endpoints the backend connects to, shared by every session of the process.
/// </summary>
/// <remarks>
/// Starting a session never waits for Steam's Web API: the list comes from the cache file, or from
/// the eight CMs the real client carries built in when there is none, and the logon goes ahead with
/// it. The Web API is asked in the background and the list is installed once an answer has arrived.
/// On some networks the Web API is reachable only intermittently - it sits behind a CDN whose edge
/// servers are not all equally reachable - so the request below starts with a different address on
/// every attempt and tries the others in turn.
/// </remarks>
internal sealed class CmServerList : IServerListProvider
{
    /// <summary>How long a list is used as it is before the Web API is asked again (TINYSTEAM_CMLIST_MAXAGE, in hours).</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_CMLIST_MAXAGE", 24), 1, 8760));

    /// <summary>TINYSTEAM_CMLIST_OFFLINE: never ask the Web API. The list is then the cache file's, or the built-in eight when there is none.</summary>
    private static readonly bool s_offline = Runtime.GetEnvInt("TINYSTEAM_CMLIST_OFFLINE", 0) != 0;

    /// <summary>TINYSTEAM_WEBAPI_TIMEOUT: how long one request to the Web API may take, in seconds.</summary>
    private static readonly int s_requestTimeoutSeconds = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_WEBAPI_TIMEOUT", 8), 1, 120);

    /// <summary>TINYSTEAM_WEBAPI_ADDR_TIMEOUT: how long one address of the host may take, in seconds; never more than the request itself.</summary>
    private static readonly int s_addressTimeoutSeconds = Math.Min(Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_WEBAPI_ADDR_TIMEOUT", 4), 1, 120), s_requestTimeoutSeconds);

    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(s_requestTimeoutSeconds);
    private static readonly TimeSpan s_addressTimeout = TimeSpan.FromSeconds(s_addressTimeoutSeconds);
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(5);

    /// <summary>TINYSTEAM_WEBAPI_ATTEMPTS: how often the Web API is asked before a refresh is given up on.</summary>
    private static readonly int s_attempts = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_WEBAPI_ATTEMPTS", 3), 1, 10);

    /// <summary>
    /// The netfilter (TCP) CMs of the public universe that steamclient64.dll carries built in, in
    /// their order there. A game server that has no cached list connects to these until the Web API
    /// has answered; the real client connects to them when it has none cached and the Web API does
    /// not answer. They are not written to the cache file: a list is kept for a day only once Steam
    /// has named it.
    /// </summary>
    private static readonly ServerRecord[] s_builtIn =
    [
        ServerRecord.CreateServer("162.254.193.102", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.193.74", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.192.74", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.192.75", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.192.71", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.192.87", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.195.66", 27017, ProtocolTypes.Tcp),
        ServerRecord.CreateServer("162.254.195.71", 27017, ProtocolTypes.Tcp),
    ];

    /// <summary>Protocols supported for CM connections: TCP preferred, WebSocket as fallback.</summary>
    public const ProtocolTypes SupportedProtocols = ProtocolTypes.Tcp | ProtocolTypes.WebSocket;

    /// <summary>The list of this process.</summary>
    public static CmServerList Instance { get; } = new(DefaultPath());

    /// <summary>Raised on a thread pool thread after a background refresh replaced the list.</summary>
    public event Action? Updated;

    /// <summary>The list and the moment it was refreshed, published as one. A reader therefore never
    /// sees the new list with the old time or the other way round, and needs no lock at all.</summary>
    private sealed record State(IReadOnlyCollection<ServerRecord> Records, DateTime RefreshedAtUtc);

    private readonly string _path;
    private volatile State _current;
    private uint _cellId;
    private int _refreshing;
    private int _refreshWanted;
    private CancellationTokenSource? _cancellation;

    internal CmServerList(string path)
    {
        _path = path;
        ServerRecord[] cached = Load(path);
        if (cached.Length > 0)
        {
            _current = new State(cached, File.GetLastWriteTimeUtc(path));
            Runtime.Log($"CM server list: {cached.Length} servers from the cache {path}");
        }
        else
        {
            // Dated before anything, so that every session asks the Web API until it has answered.
            _current = new State(s_builtIn, DateTime.MinValue);
            Runtime.Log($"CM server list: no cache at {path}; the {s_builtIn.Length} built-in CMs serve until the Web API has answered");
        }

        if (s_offline)
        {
            Runtime.Log("CM server list: TINYSTEAM_CMLIST_OFFLINE is set, the Web API is not asked");
        }
    }

    /// <summary>The list as it is now.</summary>
    public IReadOnlyCollection<ServerRecord> Current => _current.Records;

    public DateTime LastServerListRefresh => _current.RefreshedAtUtc;

    public bool NeedsRefresh => DateTime.UtcNow - LastServerListRefresh > RefreshAfter;

    /// <summary>Records the cell ID returned by Steam at logon so subsequent directory refreshes fetch nearby CMs.</summary>
    public void SetCellId(uint cellId)
    {
        if (cellId != 0)
        {
            Volatile.Write(ref _cellId, cellId);
        }
    }

    internal uint CellId => Volatile.Read(ref _cellId);

    // ---------------------------------------------------------------------------------------
    // IServerListProvider: what SteamKit asks for. Everything here is in memory already; SteamKit
    // is configured not to query the Web API itself (WithDirectoryFetch(false)).
    // ---------------------------------------------------------------------------------------

    public Task<IEnumerable<ServerRecord>> FetchServerListAsync()
    {
        return Task.FromResult<IEnumerable<ServerRecord>>(Current);
    }

    public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints) => SaveAsync(endpoints);

    // ---------------------------------------------------------------------------------------
    // Background refresh
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Asks the Web API for the current list, unless it is fresh or a refresh is already running.
    /// A request that finds one running is remembered: the session that cancelled it (a restart
    /// ends the refresh of the one before) must not leave the next one without a refresh.
    /// </summary>
    public void StartRefresh()
    {
        if (s_offline || !NeedsRefresh)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
        {
            Volatile.Write(ref _refreshWanted, 1);
            return;
        }

        // RefreshAsync disposes the source when it ends, whatever way it ends.
#pragma warning disable CA2000
        CancellationTokenSource source = new();
#pragma warning restore CA2000
        Volatile.Write(ref _cancellation, source);
        _ = Task.Run(() => RefreshAsync(source));
    }

    /// <summary>Stops a running refresh; whatever it would have found is discarded.</summary>
    public void CancelRefresh()
    {
        try
        {
            Volatile.Read(ref _cancellation)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RefreshAsync(CancellationTokenSource source)
    {
        try
        {
            Runtime.Log($"CM server list: asking the Web API (timeout {s_requestTimeoutSeconds}s per request, {s_addressTimeoutSeconds}s per address, {s_attempts} attempt(s))");

            for (int attempt = 1; attempt <= s_attempts; attempt++)
            {
                try
                {
                    IReadOnlyCollection<ServerRecord> list = await FetchAsync(attempt, CellId, source.Token).ConfigureAwait(false);
                    await ApplyAsync(list).ConfigureAwait(false);
                    Runtime.Log($"CM server list: refreshed from the Web API on attempt {attempt}: {list.Count} servers near this machine");
                    return;
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    Runtime.Log($"CM server list: Web API attempt {attempt} failed: {e.Message}");
                    if (attempt < s_attempts)
                    {
                        await Task.Delay(s_retryDelay, source.Token).ConfigureAwait(false);
                    }
                }
            }

            Runtime.Log($"CM server list: the Web API did not answer in {s_attempts} attempt(s); the list stays as it is");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Runtime.Log("CM server list: refresh failed: " + e.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _cancellation, null, source);
            source.Dispose();
            Interlocked.Exchange(ref _refreshing, 0);

            // Somebody asked while this one was running: go again unless the list is fresh by now.
            if (Interlocked.Exchange(ref _refreshWanted, 0) == 1)
            {
                StartRefresh();
            }
        }
    }

    /// <summary>
    /// One request to the Web API: ISteamDirectory/GetCMList returns both netfilter (TCP) and
    /// WebSocket CMs. If that endpoint fails or returns no supported servers, falls back to
    /// SteamKit's GetCMListForConnect (<see cref="SteamDirectory.LoadAsync(SteamConfiguration, CancellationToken)"/>)
    /// so WebSocket CMs remain available even if legacy netfilter listings disappear.
    /// </summary>
    private static async Task<IReadOnlyCollection<ServerRecord>> FetchAsync(int attempt, uint cellId, CancellationToken token)
    {
        // SteamKit's Web API client, with an HttpClient that gives up quickly, aborts immediately
        // when cancelled, and rotates through DNS addresses on every attempt.
        HttpClient? activeClient = null;
        SteamConfiguration configuration = SteamConfiguration.Create(b => b
            .WithCellID(cellId)
            .WithProtocolTypes(SupportedProtocols)
            .WithHttpClientFactory(_ => activeClient = CreateHttpClient(attempt, token)));

        using CancellationTokenRegistration cancelPending = token.Register(() =>
        {
            try
            {
                activeClient?.CancelPendingRequests();
            }
            catch (ObjectDisposedException)
            {
            }
        });

        try
        {
            using WebAPI.AsyncInterface directory = configuration.GetAsyncWebAPIInterface("ISteamDirectory");
            // SteamKit hands the client out with a timeout of its own, a hundred seconds.
            directory.Timeout = s_requestTimeout;

            Dictionary<string, object?> arguments = new() { ["cellid"] = cellId };
            KeyValue response = await directory.CallAsync(HttpMethod.Get, "GetCMList", version: 1, arguments).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (response["result"].AsInteger(0) == 1)
            {
                List<ServerRecord> combined = ParseGetCmListResponse(response);
                if (combined.Count > 0)
                {
                    return combined;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Runtime.Log($"CM server list: GetCMList failed ({e.Message}), falling back to GetCMListForConnect");
        }

        token.ThrowIfCancellationRequested();
        IReadOnlyCollection<ServerRecord> fallback = await SteamDirectory.LoadAsync(configuration, token).ConfigureAwait(false);
        List<ServerRecord> supported = [.. fallback.Where(IsSupportedRecord)];
        return supported.Count > 0 ? supported : throw new InvalidOperationException("the Web API listed no supported TCP or WebSocket servers");
    }

    /// <summary>Extracts TCP netfilter CMs followed by WebSocket CMs from a GetCMList response.</summary>
    internal static List<ServerRecord> ParseGetCmListResponse(KeyValue response)
    {
        List<ServerRecord> result = [];
        foreach (KeyValue entry in response["serverlist"].Children)
        {
            if (TcpServerOf(entry.Value) is ServerRecord tcp)
            {
                result.Add(tcp);
            }
        }

        foreach (KeyValue entry in response["serverlist_websockets"].Children)
        {
            if (WebSocketServerOf(entry.Value) is ServerRecord ws)
            {
                result.Add(ws);
            }
        }

        return result;
    }

    /// <summary>An address of the Web API's server list, "ip:port", as a TCP record; null for anything else.</summary>
    internal static ServerRecord? TcpServerOf(string? address)
    {
        if (!ServerRecord.TryCreateSocketServer(address ?? string.Empty, out ServerRecord? parsed))
        {
            return null;
        }

        return ServerRecord.CreateServer(parsed!.GetHost(), parsed.GetPort(), ProtocolTypes.Tcp);
    }

    /// <summary>An address of the Web API's websocket list, "host:port", as a WebSocket record; null for anything else.</summary>
    internal static ServerRecord? WebSocketServerOf(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        string trimmed = address.Trim();
        int separator = trimmed.LastIndexOf(':');
        if (separator <= 0 || separator == trimmed.Length - 1)
        {
            return null;
        }

        string host = trimmed[..separator];
        if (!ushort.TryParse(trimmed[(separator + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ushort port)
            || port == 0
            || host.Any(char.IsWhiteSpace))
        {
            return null;
        }

        return ServerRecord.CreateServer(host, port, ProtocolTypes.WebSocket);
    }

    private static bool IsSupportedRecord(ServerRecord record)
    {
        return (record.ProtocolTypes & SupportedProtocols) != 0
            && !string.IsNullOrWhiteSpace(record.GetHost())
            && record.GetPort() is > 0 and <= ushort.MaxValue;
    }

    private static HttpClient CreateHttpClient(int attempt, CancellationToken cancelToken)
    {
        // The client takes the handler over and disposes it with itself.
#pragma warning disable CA2000
        SocketsHttpHandler handler = new()
        {
            ConnectTimeout = s_requestTimeout,
            ConnectCallback = (context, connectToken) => ConnectRotatedAsync(context, attempt, connectToken, cancelToken),
        };
        return new HttpClient(handler) { Timeout = s_requestTimeout };
#pragma warning restore CA2000
    }

    /// <summary>
    /// Connects to the host's addresses in turn, starting with a different one per attempt. A new
    /// request would otherwise always go to the first address, which may be the unreachable one.
    /// </summary>
    private static async ValueTask<Stream> ConnectRotatedAsync(SocketsHttpConnectionContext context, int attempt, CancellationToken connectToken, CancellationToken cancelToken)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(connectToken, cancelToken);
        CancellationToken token = linked.Token;
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        int first = (attempt - 1) % addresses.Length;
        Exception? last = null;
        for (int i = 0; i < addresses.Length; i++)
        {
            IPAddress address = addresses[(first + i) % addresses.Length];
            // The stream takes the socket over, and a socket that connected to nothing is disposed below.
#pragma warning disable CA2000
            Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000
            try
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(s_addressTimeout);
                await socket.ConnectAsync(address, context.DnsEndPoint.Port, limit.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception e)
            {
                last = e;
                socket.Dispose();
                // The caller giving up (timeout, shutdown) is not a reason to try the next address.
                token.ThrowIfCancellationRequested();
            }
        }

        throw last ?? new SocketException((int)SocketError.ConnectionRefused);
    }

    /// <summary>Installs the fresh entries as the list and writes them to the cache file.</summary>
    private async Task ApplyAsync(IReadOnlyCollection<ServerRecord> fresh)
    {
        // One volatile write: the list and its time reach a reader together.
        _current = new State(fresh, DateTime.UtcNow);

        await SaveAsync(fresh).ConfigureAwait(false);
        Updated?.Invoke();
    }

    // ---------------------------------------------------------------------------------------
    // The cache file: SteamKit's BasicServerList, the format the provider in the SteamKit clone
    // wrote as well.
    // ---------------------------------------------------------------------------------------

    private static ServerRecord[] Load(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return [.. SteamKitProtobuf.Model.Deserialize<BasicServerList>(stream)
                .Servers
                .Where(item => (item.Protocols & SupportedProtocols) != 0
                    && !string.IsNullOrWhiteSpace(item.Address)
                    && item.Port is > 0 and <= ushort.MaxValue)
                .Select(item => ServerRecord.CreateServer(item.Address, item.Port, item.Protocols & SupportedProtocols))];
        }
        catch (Exception e)
        {
            if (File.Exists(path))
            {
                Runtime.Log("CM server list cache: " + e.Message);
            }

            return [];
        }
    }

    private Task SaveAsync(IEnumerable<ServerRecord> endpoints)
    {
        return Task.Run(() =>
        {
            string? temporary = null;
            try
            {
                // A bare file name has no directory to create.
                string? directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                temporary = $"{_path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                BasicServerList list = new();
                foreach (ServerRecord endpoint in endpoints)
                {
                    list.Servers.Add(new BasicServerListProto
                    {
                        Address = endpoint.GetHost(),
                        Port = endpoint.GetPort(),
                        Protocols = endpoint.ProtocolTypes,
                    });
                }

                using (FileStream stream = File.Create(temporary))
                {
                    SteamKitProtobuf.Model.Serialize(stream, list);
                }

                File.Move(temporary, _path, overwrite: true);
                temporary = null;
            }
            catch (Exception e)
            {
                Runtime.Log("CM server list cache: " + e.Message);
            }
            finally
            {
                if (temporary != null)
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        });
    }

    /// <summary>
    /// TINYSTEAM_CMLIST names the cache file. The default is per user (%LOCALAPPDATA% on Windows,
    /// ~/.local/share on Linux), falling back to a per-user directory under temp when no profile
    /// directory is configured (e.g., headless containers) so accounts never share one file.
    /// </summary>
    private static string DefaultPath()
    {
        string? path = Runtime.GetEnv("TINYSTEAM_CMLIST");
        if (string.IsNullOrWhiteSpace(path))
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(root))
            {
                return Path.Combine(root, "TinySteamClient", "cmlist.bin");
            }

            return FallbackCachePath(Path.GetTempPath(), Environment.UserName, Environment.ProcessId);
        }

        return path;
    }

    internal static string FallbackCachePath(string tempRoot, string? userName, int processId)
    {
        string sanitized = SanitizeSegment(userName);
        string folder = string.IsNullOrEmpty(sanitized)
            ? $"TinySteamClient-{processId}"
            : $"TinySteamClient-{sanitized}";
        return Path.Combine(tempRoot, folder, "cmlist.bin");
    }

    private static string SanitizeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[Math.Min(value.Length, 64)];
        int length = 0;
        foreach (char c in value)
        {
            if (length >= buffer.Length)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            {
                buffer[length++] = c;
            }
        }

        return new string(buffer[..length]);
    }
}
