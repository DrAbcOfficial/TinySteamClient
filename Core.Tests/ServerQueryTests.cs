using System.Buffers.Binary;
using System.Text;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Tests;

internal static class ServerQueryTests
{
    private const ulong ServerSteamId = 0x0110000100000001;

    private static byte Os => OperatingSystem.IsMacOS() ? (byte)'m' : OperatingSystem.IsWindows() ? (byte)'w' : (byte)'l';

    public static void Info()
    {
        ServerQuery.Info info = new()
        {
            Protocol = 48,
            Address = "1.2.3.4:27015",
            Name = "Tiny",
            Map = "crossfire",
            Folder = "valve",
            Game = "Half-Life",
            AppId = 70,
            Players = 3,
            MaxPlayers = 16,
            Bots = 1,
            Dedicated = true,
            Passworded = false,
            Secure = true,
            Version = "1.0.0.0",
            Tags = string.Empty,
            SpectatorName = string.Empty,
            GamePort = 27015,
            SpectatorPort = 0,
            SteamId = ServerSteamId,
        };

        // Source layout: EDF 0x91, port, SteamID, GameID.
        List<byte> expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'I', 48,
            .. Encoding.UTF8.GetBytes("Tiny\0crossfire\0valve\0Half-Life\0"),
            70, 0, 3, 16, 1, (byte)'d', Os, 0, 1,
            .. Encoding.UTF8.GetBytes("1.0.0.0\0"),
            0x91, 0x87, 0x69,
            .. BitConverter.GetBytes(ServerSteamId),
            .. BitConverter.GetBytes(70ul),
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: false), "S2A_INFO");

        // GoldSrc layout.
        expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'m',
            .. Encoding.UTF8.GetBytes("1.2.3.4:27015\0Tiny\0crossfire\0valve\0Half-Life\0"),
            3, 16, 48, (byte)'D', OperatingSystem.IsWindows() ? (byte)'W' : (byte)'L', 0, 0, 1, 1,
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: true), "S2A_INFO_GOLDSRC");

        // An AppID above 65535 leaves the 16-bit field empty and travels as the GameID; the
        // spectator and keyword fields follow the SteamID, in that order.
        info.AppId = 225840;
        info.Tags = "hidden,coop";
        info.SpectatorPort = 25972;
        info.SpectatorName = "spec";
        expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'I', 48,
            .. Encoding.UTF8.GetBytes("Tiny\0crossfire\0valve\0Half-Life\0"),
            0, 0, 3, 16, 1, (byte)'d', Os, 0, 1,
            .. Encoding.UTF8.GetBytes("1.0.0.0\0"),
            0xF1, 0x87, 0x69,
            .. BitConverter.GetBytes(ServerSteamId),
            0x74, 0x65,
            .. Encoding.UTF8.GetBytes("spec\0hidden,coop\0"),
            .. BitConverter.GetBytes(225840ul),
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: false), "S2A_INFO with every field");

        // What the engine hands over decides how long a reply gets: it stays one datagram.
        info.Name = new string('n', 400);
        info.Tags = new string('t', 400);
        info.SpectatorName = new string('s', 400);
        byte[] longReply = ServerQuery.InfoReply(in info, legacy: false);
        Check.True(longReply.Length <= 1200, $"a reply of {longReply.Length} bytes stays below 1200");
        Check.Equal(128, longReply.AsSpan(6).IndexOf((byte)0), "the name is cut at 128 bytes");
    }

    public static void PlayersAndRules()
    {
        ServerQuery.Player[] players = new ServerQuery.Player[300];
        for (int i = 0; i < players.Length; i++)
        {
            players[i] = new ServerQuery.Player { Name = "bot", Score = i, Duration = i };
        }

        // One byte counts the players: a longer list is cut, not sent malformed.
        byte[] reply = ServerQuery.PlayerReply(players);
        Check.Equal((byte)255, reply[5], "player count");
        Check.Equal(6 + 255 * (1 + 4 + 4 + 4), reply.Length, "player reply length");
        Check.Equal((byte)'D', reply[4], "player reply type");

        reply = ServerQuery.PlayerReply([]);
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'D', 0], reply, "no players");

        // Every rules packet repeats the total count.
        (string, string)[] rules = [("coop", "0"), ("deathmatch", "1")];
        List<byte[]> packets = ServerQuery.RuleReplies(rules);
        Check.Equal(1, packets.Count, "two short rules fit one packet");
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'E', 2, 0, .. Encoding.UTF8.GetBytes("coop\00\0deathmatch\01\0")], packets[0], "rules packet");

        rules = new (string, string)[200];
        for (int i = 0; i < rules.Length; i++)
        {
            rules[i] = ("rule", new string('v', 100));
        }

        packets = ServerQuery.RuleReplies(rules);
        Check.True(packets.Count > 1, "200 long rules need several packets");
        foreach (byte[] packet in packets)
        {
            Check.True(packet.Length <= 1200, $"a packet of {packet.Length} bytes stays below 1200");
            Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'E'], packet.AsSpan(0, 5), "every packet is an S2A_RULES");
            Check.Equal((ushort)200, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(5)), "every packet repeats the count");
        }

        Check.Equal(200, CountRules(packets), "the packets carry 200 rules");

        // A rule longer than a datagram cannot be split: its parts are cut to fit.
        packets = ServerQuery.RuleReplies([("big", new string('v', 5000))]);
        Check.Equal(1, packets.Count, "one oversized rule");
        Check.True(packets[0].Length <= 1200, $"an oversized rule is cut to {packets[0].Length} bytes");
        Check.Equal(1, CountRules(packets), "and stays one rule");
    }

    public static void Challenge()
    {
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'A', 0x78, 0x56, 0x34, 0x12], ServerQuery.ChallengeReply(0x12345678), "S2A_CHALLENGE");
    }

    /// <summary>Rules across packets, counted by walking the NUL-terminated pairs of each.</summary>
    private static int CountRules(List<byte[]> packets)
    {
        int count = 0;
        foreach (byte[] packet in packets)
        {
            int index = 7;
            while (index < packet.Length)
            {
                index = SkipString(packet, index);
                index = SkipString(packet, index);
                count++;
            }
        }

        return count;
    }

    private static int SkipString(byte[] packet, int index)
    {
        while (index < packet.Length && packet[index] != 0)
        {
            index++;
        }

        return index + 1;
    }
}
