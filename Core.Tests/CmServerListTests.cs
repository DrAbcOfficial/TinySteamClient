using SteamKit2;
using SteamKit2.Discovery;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Tests;

internal static class CmServerListTests
{
    public static void Run()
    {
        // TcpServerOf and WebSocketServerOf parse valid endpoints and reject malformed ones.
        ServerRecord? parsed = CmServerList.TcpServerOf("162.254.193.102:27017");
        Check.True(parsed != null, "valid ip:port parsed");
        Check.Equal("162.254.193.102", parsed!.GetHost(), "parsed host");
        Check.Equal(27017, parsed.GetPort(), "parsed port");
        Check.Equal(ProtocolTypes.Tcp, parsed.ProtocolTypes, "TCP protocol flag");
        Check.True(CmServerList.TcpServerOf(null) == null, "null rejected");
        Check.True(CmServerList.TcpServerOf(string.Empty) == null, "empty rejected");
        Check.True(CmServerList.TcpServerOf("not-an-endpoint") == null, "malformed endpoint rejected");

        ServerRecord? wsParsed = CmServerList.WebSocketServerOf("ext1-iad1.steamserver.net:443");
        Check.True(wsParsed != null, "valid websocket host:port parsed");
        Check.Equal("ext1-iad1.steamserver.net", wsParsed!.GetHost(), "websocket host");
        Check.Equal(443, wsParsed.GetPort(), "websocket port");
        Check.Equal(ProtocolTypes.WebSocket, wsParsed.ProtocolTypes, "WebSocket protocol flag");
        Check.True(CmServerList.WebSocketServerOf("bad host:443") == null, "whitespace host rejected");
        Check.True(CmServerList.WebSocketServerOf("host:0") == null, "port 0 rejected");
        Check.True(CmServerList.WebSocketServerOf("host-no-port") == null, "missing port rejected");

        // ParseGetCmListResponse keeps both TCP and WebSocket endpoints from one response.
        KeyValue kvResponse = new("response");
        KeyValue tcpList = new("serverlist");
        tcpList.Children.Add(new KeyValue("0", "162.254.193.102:27017"));
        KeyValue wsList = new("serverlist_websockets");
        wsList.Children.Add(new KeyValue("0", "ext1-iad1.steamserver.net:443"));
        kvResponse.Children.Add(tcpList);
        kvResponse.Children.Add(wsList);
        List<ServerRecord> combined = CmServerList.ParseGetCmListResponse(kvResponse);
        Check.Equal(2, combined.Count, "both TCP and WebSocket CMs parsed");
        Check.Equal(ProtocolTypes.Tcp, combined[0].ProtocolTypes, "TCP entry first");
        Check.Equal(ProtocolTypes.WebSocket, combined[1].ProtocolTypes, "WebSocket entry second");

        // Fallback cache path scopes by user or process so different accounts never share /tmp/TinySteamClient.
        string userScoped = CmServerList.FallbackCachePath("/tmp", "gamesrv/1", 42);
        Check.True(userScoped.Contains("TinySteamClient-gamesrv1", StringComparison.Ordinal), "fallback cache path sanitizes and scopes by user");
        string pidScoped = CmServerList.FallbackCachePath("/tmp", "", 99);
        Check.True(pidScoped.Contains("TinySteamClient-99", StringComparison.Ordinal), "empty username falls back to pid-scoped folder");

        // Cache persistence: missing file falls back to built-in servers, saved servers reload cleanly,
        // corrupt files fall back without throwing, and concurrent saves leave no stray temp files.
        string directory = Path.Combine(Path.GetTempPath(), "tinysteam-cmlist-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string cachePath = Path.Combine(directory, "cmlist.bin");
            CmServerList initial = new(cachePath);
            Check.Equal(8, initial.Current.Count, "built-in fallback has 8 servers");
            Check.True(initial.NeedsRefresh, "built-in fallback needs refresh");

            ServerRecord[] saved =
            [
                ServerRecord.CreateServer("192.0.2.10", 27017, ProtocolTypes.Tcp),
                ServerRecord.CreateServer("192.0.2.11", 27018, ProtocolTypes.Tcp),
            ];

            Task[] concurrentSaves =
            [
                initial.UpdateServerListAsync(saved),
                initial.UpdateServerListAsync(saved),
                initial.UpdateServerListAsync(saved),
            ];
            Task.WaitAll(concurrentSaves);

            string[] strayTemps = Directory.GetFiles(directory, "*.tmp");
            Check.Equal(0, strayTemps.Length, "no leftover temporary files after concurrent saves");

            CmServerList reloaded = new(cachePath);
            Check.Equal(2, reloaded.Current.Count, "reloaded server count");
            Check.False(reloaded.NeedsRefresh, "freshly saved cache does not need immediate refresh");

            // Reload filters out unsupported protocols (e.g., UDP-only) and falls back to built-ins if none remain.
            initial.UpdateServerListAsync([ServerRecord.CreateServer("192.0.2.12", 27017, ProtocolTypes.Udp)]).Wait();
            CmServerList udpOnly = new(cachePath);
            Check.Equal(8, udpOnly.Current.Count, "cache with only unsupported UDP endpoints falls back to built-ins");

            // CellId updates ignore zero and retain non-zero values.
            initial.SetCellId(0);
            Check.Equal(0u, initial.CellId, "zero CellID ignored");
            initial.SetCellId(42);
            Check.Equal(42u, initial.CellId, "non-zero CellID recorded");

            // Corrupt cache falls back to built-in list cleanly.
            File.WriteAllBytes(cachePath, [0xFF, 0xFE, 0x00, 0x01, 0x42]);
            CmServerList recovered = new(cachePath);
            Check.Equal(8, recovered.Current.Count, "corrupt cache falls back to built-in servers");
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception)
            {
            }
        }
    }
}
