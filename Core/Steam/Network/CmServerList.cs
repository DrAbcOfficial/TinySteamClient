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

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(s_requestTimeoutSeconds);
    private static readonly TimeSpan AddressTimeout = TimeSpan.FromSeconds(s_addressTimeoutSeconds);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>TINYSTEAM_WEBAPI_ATTEMPTS: how often the Web API is asked before a refresh is given up on.</summary>
    private static readonly int Attempts = Math.Clamp(Runtime.GetEnvInt("TINYSTEAM_WEBAPI_ATTEMPTS", 3), 1, 10);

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

    private static readonly CmServerList s_instance = new(DefaultPath());

    /// <summary>The list of this process.</summary>
    public static CmServerList Instance => s_instance;

    /// <summary>Raised on a thread pool thread after a background refresh replaced the list.</summary>
    public event Action? Updated;

    /// <summary>The list and the moment it was refreshed, published as one. A reader therefore never
    /// sees the new list with the old time or the other way round, and needs no lock at all.</summary>
    private sealed record State(IReadOnlyCollection<ServerRecord> Records, DateTime RefreshedAtUtc);

    private readonly string path;
    private volatile State current;
    private int refreshing;
    private int refreshWanted;
    private CancellationTokenSource? cancellation;

    private CmServerList(string path)
    {
        this.path = path;
        ServerRecord[] cached = Load(path);
        if (cached.Length > 0)
        {
            current = new State(cached, File.GetLastWriteTimeUtc(path));
            Runtime.Log($"CM server list: {cached.Length} servers from the cache {path}");
        }
        else
        {
            // Dated before anything, so that every session asks the Web API until it has answered.
            current = new State(s_builtIn, DateTime.MinValue);
            Runtime.Log($"CM server list: no cache at {path}; the {s_builtIn.Length} built-in CMs serve until the Web API has answered");
        }

        if (s_offline)
        {
            Runtime.Log("CM server list: TINYSTEAM_CMLIST_OFFLINE is set, the Web API is not asked");
        }
    }

    /// <summary>The list as it is now.</summary>
    public IReadOnlyCollection<ServerRecord> Current => current.Records;

    public DateTime LastServerListRefresh => current.RefreshedAtUtc;

    public bool NeedsRefresh => DateTime.UtcNow - LastServerListRefresh > RefreshAfter;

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

        if (Interlocked.CompareExchange(ref refreshing, 1, 0) != 0)
        {
            Volatile.Write(ref refreshWanted, 1);
            return;
        }

        CancellationTokenSource source = new();
        Volatile.Write(ref cancellation, source);
        _ = Task.Run(() => RefreshAsync(source));
    }

    /// <summary>Stops a running refresh; whatever it would have found is discarded.</summary>
    public void CancelRefresh()
    {
        try
        {
            Volatile.Read(ref cancellation)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RefreshAsync(CancellationTokenSource source)
    {
        try
        {
            Runtime.Log($"CM server list: asking the Web API (timeout {s_requestTimeoutSeconds}s per request, {s_addressTimeoutSeconds}s per address, {Attempts} attempt(s))");

            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                try
                {
                    IReadOnlyCollection<ServerRecord> list = await FetchAsync(attempt, source.Token).ConfigureAwait(false);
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
                    if (attempt < Attempts)
                    {
                        await Task.Delay(RetryDelay, source.Token).ConfigureAwait(false);
                    }
                }
            }

            Runtime.Log($"CM server list: the Web API did not answer in {Attempts} attempt(s); the list stays as it is");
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
            Interlocked.CompareExchange(ref cancellation, null, source);
            source.Dispose();
            Interlocked.Exchange(ref refreshing, 0);

            // Somebody asked while this one was running: go again unless the list is fresh by now.
            if (Interlocked.Exchange(ref refreshWanted, 0) == 1)
            {
                StartRefresh();
            }
        }
    }

    /// <summary>
    /// One request to the Web API: ISteamDirectory/GetCMList, the call the real client makes when it
    /// has no CM cached, whose serverlist is the netfilter (TCP) CMs. SteamKit's own directory
    /// request is not used: it asks GetCMListForConnect, which answers with websocket CMs only, as
    /// does GetCMList once a launcher type is named.
    /// </summary>
    private static async Task<IReadOnlyCollection<ServerRecord>> FetchAsync(int attempt, CancellationToken token)
    {
        // SteamKit's Web API client, with an HttpClient that gives up quickly and starts with a
        // different one of the host's addresses on every attempt.
        SteamConfiguration configuration = SteamConfiguration.Create(b => b
            .WithHttpClientFactory(_ => CreateHttpClient(attempt)));

        WebAPI.AsyncInterface directory = configuration.GetAsyncWebAPIInterface("ISteamDirectory");
        // SteamKit hands the client out with a timeout of its own, a hundred seconds.
        directory.Timeout = RequestTimeout;

        // Cell 0: a game server knows no cell. The real client sends the one it was told at logon.
        Dictionary<string, object?> arguments = new() { ["cellid"] = 0u };
        KeyValue response = await directory.CallAsync(HttpMethod.Get, "GetCMList", version: 1, arguments).ConfigureAwait(false);
        // The call cannot be stopped; an answer nobody waits for any more is dropped here.
        token.ThrowIfCancellationRequested();

        if (response["result"].AsInteger(0) != 1)
        {
            throw new Exception($"the Web API answered result {response["result"].AsInteger(0)}: {response["message"].AsString()}");
        }

        // The answer names the websocket CMs next to the netfilter ones; this core speaks TCP only.
        List<ServerRecord> tcp = [.. response["serverlist"].Children
            .Select(entry => TcpServerOf(entry.Value))
            .OfType<ServerRecord>()];
        return tcp.Count > 0 ? tcp : throw new Exception("the Web API listed no TCP servers");
    }

    /// <summary>An address of the Web API's server list, "ip:port", as a TCP record; null for anything else.</summary>
    private static ServerRecord? TcpServerOf(string? address)
    {
        if (!ServerRecord.TryCreateSocketServer(address ?? string.Empty, out ServerRecord? parsed))
        {
            return null;
        }

        return ServerRecord.CreateServer(parsed!.GetHost(), parsed.GetPort(), ProtocolTypes.Tcp);
    }

    private static HttpClient CreateHttpClient(int attempt)
    {
        SocketsHttpHandler handler = new()
        {
            ConnectTimeout = RequestTimeout,
            ConnectCallback = (context, token) => ConnectRotatedAsync(context, attempt, token),
        };
        return new HttpClient(handler) { Timeout = RequestTimeout };
    }

    /// <summary>
    /// Connects to the host's addresses in turn, starting with a different one per attempt. A new
    /// request would otherwise always go to the first address, which may be the unreachable one.
    /// </summary>
    private static async ValueTask<Stream> ConnectRotatedAsync(SocketsHttpConnectionContext context, int attempt, CancellationToken token)
    {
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
            Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(AddressTimeout);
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
        current = new State(fresh, DateTime.UtcNow);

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
                .Select(item => ServerRecord.CreateServer(item.Address, item.Port, item.Protocols))];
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
            try
            {
                // A bare file name has no directory to create.
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                string temporary = path + ".tmp";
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

                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception e)
            {
                Runtime.Log("CM server list cache: " + e.Message);
            }
        });
    }

    /// <summary>
    /// TINYSTEAM_CMLIST names the cache file. The default is per user (%LOCALAPPDATA% on Windows,
    /// ~/.local/share on Linux), so that servers under different accounts never share one file.
    /// </summary>
    private static string DefaultPath()
    {
        string? path = Runtime.GetEnv("TINYSTEAM_CMLIST");
        if (string.IsNullOrWhiteSpace(path))
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            path = Path.Combine(string.IsNullOrEmpty(root) ? Path.GetTempPath() : root, "TinySteamClient", "cmlist.bin");
        }

        return path;
    }
}
