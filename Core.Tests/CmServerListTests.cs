using SteamKit2;
using SteamKit2.Discovery;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Tests;

internal static class CmServerListTests
{
    public static void Run()
    {
        // TcpServerOf parses IPv4/host:port into TCP ServerRecords and rejects malformed entries.
        ServerRecord? parsed = CmServerList.TcpServerOf("162.254.193.102:27017");
        Check.True(parsed != null, "valid ip:port parsed");
        Check.Equal("162.254.193.102", parsed!.GetHost(), "parsed host");
        Check.Equal(27017, parsed.GetPort(), "parsed port");
        Check.Equal(ProtocolTypes.Tcp, parsed.ProtocolTypes, "TCP protocol flag");
        Check.True(CmServerList.TcpServerOf(null) == null, "null rejected");
        Check.True(CmServerList.TcpServerOf(string.Empty) == null, "empty rejected");
        Check.True(CmServerList.TcpServerOf("not-an-endpoint") == null, "malformed endpoint rejected");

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
