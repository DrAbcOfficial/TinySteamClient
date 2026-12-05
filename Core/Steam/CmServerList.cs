using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SteamKit2;
using SteamKit2.Discovery;
using SteamKit2.Internal;

namespace TinySteamClient.Steam;

/// <summary>
/// The CM endpoints the backend connects to, shared by every session of the process.
/// </summary>
/// <remarks>
/// Starting a session never waits for Steam's Web API: the list comes from the cache file, or from
/// the built-in snapshot when there is none, and the logon goes ahead with it. The Web API is
/// asked in the background and the list is replaced once an answer has arrived. On some networks
/// the Web API is reachable only intermittently - it sits behind a CDN whose edge servers are not
/// all equally reachable - while the connections to the CMs themselves work fine there.
/// </remarks>
internal sealed class CmServerList : IServerListProvider
{
    /// <summary>How long a list is used as it is before the Web API is asked again.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan AddressTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private const int Attempts = 3;

    /// <summary>
    /// Valve's global TCP CM list as ISteamDirectory/GetCMList answered it on 2026-12-05. It only
    /// has to carry a server over its first start without a usable Web API: the backend remembers
    /// endpoints that failed and moves on to the next, and the list is replaced by a fresh one.
    /// </summary>
    private static readonly string[] Snapshot =
    [
            "103.28.54.185:27017",  "103.28.54.171:27017",  "103.28.54.173:27017",  "103.28.54.169:27017",  "45.121.184.22:27017",  "45.121.184.23:27017",
            "45.121.184.21:27017",  "103.28.54.162:27017",  "45.121.184.20:27017",  "103.28.54.181:27017",  "103.28.54.187:27017",  "103.28.54.178:27017",
            "103.28.54.165:27017",  "103.10.124.123:27017",  "103.10.124.124:27017",  "103.10.124.125:27017",  "103.10.124.122:27017",  "162.254.195.71:27017",
            "162.254.195.66:27017",  "162.254.194.36:27017",  "205.196.6.134:27017",  "205.196.6.148:27017",  "162.254.194.52:27017",  "162.254.193.74:27017",
            "162.254.193.102:27017",  "162.254.199.163:27017",  "162.254.199.181:27017",  "162.254.192.101:27017",  "162.254.192.90:27017",  "155.133.225.20:27017",
            "155.133.225.21:27017",  "103.10.125.42:27017",  "103.10.125.24:27017",  "155.133.224.22:27017",  "155.133.224.23:27017",  "146.66.152.39:27017",
            "146.66.152.43:27017",  "146.66.152.38:27017",  "146.66.152.44:27017",  "162.254.196.83:27017",  "162.254.196.84:27017",  "162.254.196.67:27017",
            "162.254.196.68:27017",  "185.25.183.36:27017",  "185.25.183.52:27017",  "185.25.182.20:27017",  "185.25.182.52:27017",  "155.133.248.39:27017",
            "155.133.248.38:27017",  "162.254.197.38:27017",  "162.254.197.57:27017",  "162.254.197.54:27017",  "162.254.197.39:27017",  "155.133.226.75:27017",
            "155.133.226.74:27017",  "155.133.226.78:27017",  "155.133.226.76:27017",  "155.133.246.51:27017",  "155.133.246.35:27017",  "162.254.198.46:27017",
            "155.133.252.54:27017",  "155.133.252.40:27017",  "155.133.252.39:27017",  "162.254.198.44:27017",  "162.254.198.104:27017",  "146.66.155.38:27017",
            "146.66.155.54:27017",  "155.133.230.52:27017",  "155.133.230.36:27017",  "185.25.180.21:27017",  "185.25.180.20:27017",  "155.133.227.39:27017",
            "155.133.227.50:27017",  "155.133.227.55:27017",  "155.133.227.34:27017",  "155.133.255.164:27017",  "155.133.255.100:27017",  "155.133.249.164:27017",
            "155.133.249.180:27017",  "155.133.238.179:27017",  "155.133.238.195:27017",  "155.133.244.34:27017",  "155.133.244.50:27017",
    ];

    private static readonly ServerRecord[] s_snapshot = Snapshot.Select(CreateTcp).ToArray();
    private static readonly CmServerList s_instance = new(DefaultPath());

    /// <summary>The list of this process.</summary>
    public static CmServerList Instance => s_instance;

    /// <summary>Raised on a thread pool thread after a background refresh replaced the list.</summary>
    public event Action? Updated;

    private readonly string path;
    private readonly object gate = new();
    private IReadOnlyCollection<ServerRecord> records;
    private DateTime refreshedAtUtc;
    private int refreshing;
    private int refreshWanted;
    private CancellationTokenSource? cancellation;

    private CmServerList(string path)
    {
        this.path = path;
        IReadOnlyCollection<ServerRecord> cached = Load(path);
        if (cached.Count > 0)
        {
            records = cached;
            refreshedAtUtc = File.GetLastWriteTimeUtc(path);
            Runtime.Log($"CM server list: {cached.Count} servers from the cache {path}");
        }
        else
        {
            records = s_snapshot;
            // Older than anything, so that the first session asks the Web API.
            refreshedAtUtc = DateTime.MinValue;
            Runtime.Log($"CM server list: no cache at {path}, starting with the built-in {records.Count} servers");
        }
    }

    /// <summary>The list as it is now.</summary>
    public IReadOnlyCollection<ServerRecord> Current
    {
        get
        {
            lock (gate)
            {
                return records;
            }
        }
    }

    public DateTime LastServerListRefresh
    {
        get
        {
            lock (gate)
            {
                return refreshedAtUtc;
            }
        }
    }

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
        if (!NeedsRefresh)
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
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                try
                {
                    IReadOnlyCollection<ServerRecord> list = await FetchAsync(attempt, source.Token).ConfigureAwait(false);
                    int total = await ApplyAsync(list).ConfigureAwait(false);
                    Runtime.Log($"CM server list: refreshed from the Web API on attempt {attempt}: {list.Count} servers near this machine, {total} in the list");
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

    private static async Task<IReadOnlyCollection<ServerRecord>> FetchAsync(int attempt, CancellationToken token)
    {
        // SteamKit's own directory request, with an HttpClient that gives up quickly and starts
        // with a different one of the host's addresses on every attempt.
        SteamConfiguration configuration = SteamConfiguration.Create(b => b
            .WithDirectoryFetch(true)
            .WithCellID(0)
            .WithProtocolTypes(ProtocolTypes.Tcp)
            .WithHttpClientFactory(_ => CreateHttpClient(attempt)));

        IReadOnlyCollection<ServerRecord> list = await SteamDirectory.LoadAsync(configuration, token).ConfigureAwait(false);

        // The answer mixes "netfilter" (TCP) and websocket entries; this core speaks TCP only.
        List<ServerRecord> tcp = list
            .Where(record => (record.ProtocolTypes & ProtocolTypes.Tcp) != 0)
            .Select(record => ServerRecord.CreateServer(record.GetHost(), record.GetPort(), ProtocolTypes.Tcp))
            .ToList();
        return tcp.Count > 0 ? tcp : throw new Exception("the Web API listed no TCP servers");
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

    /// <summary>Installs the fresh entries in front of the snapshot reserve; returns the size of the new list.</summary>
    private async Task<int> ApplyAsync(IReadOnlyCollection<ServerRecord> fresh)
    {
        // The fresh answer lists what Steam considers closest to this machine, and it can be
        // short: a handful of endpoints near the requester. The snapshot stays behind it as a
        // reserve, so that a list never gets smaller than the built-in one.
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<ServerRecord> merged = new(fresh);
        foreach (ServerRecord record in fresh)
        {
            seen.Add($"{record.GetHost()}:{record.GetPort()}");
        }

        foreach (ServerRecord record in s_snapshot)
        {
            if (seen.Add($"{record.GetHost()}:{record.GetPort()}"))
            {
                merged.Add(record);
            }
        }

        IReadOnlyCollection<ServerRecord> list = merged;
        lock (gate)
        {
            records = list;
            refreshedAtUtc = DateTime.UtcNow;
        }

        await SaveAsync(list).ConfigureAwait(false);
        Updated?.Invoke();
        return list.Count;
    }

    // ---------------------------------------------------------------------------------------
    // The cache file: SteamKit's BasicServerList, the format the provider in the SteamKit clone
    // wrote as well.
    // ---------------------------------------------------------------------------------------

    private static IReadOnlyCollection<ServerRecord> Load(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            return SteamKitProtobuf.Model.Deserialize<BasicServerList>(stream)
                .Servers
                .Select(item => ServerRecord.CreateServer(item.Address, item.Port, item.Protocols))
                .ToArray();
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

    private static ServerRecord CreateTcp(string endpoint)
    {
        int colon = endpoint.LastIndexOf(':');
        return ServerRecord.CreateServer(
            endpoint[..colon],
            int.Parse(endpoint[(colon + 1)..], CultureInfo.InvariantCulture),
            ProtocolTypes.Tcp);
    }
}
