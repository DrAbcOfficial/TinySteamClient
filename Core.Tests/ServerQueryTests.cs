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
            Tags = string.Empty,
            SpectatorName = string.Empty,
            GamePort = 27015,
            SpectatorPort = 0,
            SteamId = ServerSteamId,
        };

        // Source layout, for a request by the protocol: EDF 0xB1 - port, SteamID, keywords, GameID -
        // an empty version, and protocol 48 for an app id the old GoldSrc games have.
        List<byte> expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'I', 48,
            .. Encoding.UTF8.GetBytes("Tiny\0crossfire\0valve\0Half-Life\0"),
            70, 0, 3, 16, 1, (byte)'d', Os, 0, 1,
            0,
            0xB1, 0x87, 0x69,
            .. BitConverter.GetBytes(ServerSteamId),
            0,
            .. BitConverter.GetBytes(70ul),
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: false, identity: true), "S2A_INFO");

        // GoldSrc layout.
        expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'m',
            .. Encoding.UTF8.GetBytes("1.2.3.4:27015\0Tiny\0crossfire\0valve\0Half-Life\0"),
            3, 16, 48, (byte)'D', OperatingSystem.IsWindows() ? (byte)'W' : (byte)'L', 0, 0, 1, 1,
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: true, identity: true), "S2A_INFO_GOLDSRC");

        // An AppID above 199 answers protocol 17; above 65535 it leaves the 16-bit field empty and
        // travels as the GameID. The spectator and keyword fields follow the SteamID, in that order.
        info.AppId = 225840;
        info.Tags = "hidden,coop";
        info.SpectatorPort = 25972;
        info.SpectatorName = "spec";
        expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'I', 17,
            .. Encoding.UTF8.GetBytes("Tiny\0crossfire\0valve\0Half-Life\0"),
            0, 0, 3, 16, 1, (byte)'d', Os, 0, 1,
            0,
            0xF1, 0x87, 0x69,
            .. BitConverter.GetBytes(ServerSteamId),
            0x74, 0x65,
            .. Encoding.UTF8.GetBytes("spec\0hidden,coop\0"),
            .. BitConverter.GetBytes(225840ul),
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: false, identity: true), "S2A_INFO with every field");

        // The keywords are always there, the port whenever the server has one, the SteamID only for
        // a server with one to name, and the two identities only for a request by the protocol:
        // a request that carries a revision gets neither.
        info = info with { SpectatorPort = 0 };
        expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'I', 17,
            .. Encoding.UTF8.GetBytes("Tiny\0crossfire\0valve\0Half-Life\0"),
            0, 0, 3, 16, 1, (byte)'d', Os, 0, 1,
            0,
            0xA0, 0x87, 0x69,
            .. Encoding.UTF8.GetBytes("hidden,coop\0"),
        ];
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in info, legacy: false, identity: false), "keywords, but no SteamID and no GameID");

        expected =
        [
            0xFF, 0xFF, 0xFF, 0xFF, (byte)'I', 17,
            .. Encoding.UTF8.GetBytes("Tiny\0crossfire\0valve\0Half-Life\0"),
            0, 0, 3, 16, 1, (byte)'d', Os, 0, 1,
            0,
            0x21,
            .. Encoding.UTF8.GetBytes("hidden,coop\0"),
            .. BitConverter.GetBytes(225840ul),
        ];
        ServerQuery.Info unnamed = info with { GamePort = 0, SteamId = 0 };
        Check.Bytes(expected.ToArray(), ServerQuery.InfoReply(in unnamed, legacy: false, identity: true), "no port, no SteamID before the logon, keywords first of all");

        // What the engine hands over decides how long a reply gets: it stays one datagram.
        info.Name = new string('n', 400);
        info.Tags = new string('t', 400);
        info.SpectatorName = new string('s', 400);
        ServerQuery.Info everyField = info with { GamePort = 27015, SteamId = ServerSteamId, SpectatorPort = 27020 };
        byte[] longReply = ServerQuery.InfoReply(in everyField, legacy: false, identity: true);
        Check.True(longReply.Length <= 2048, $"a reply of {longReply.Length} bytes stays below 2048");
        Check.Equal(128, longReply.AsSpan(6).IndexOf((byte)0), "the name is cut at 128 bytes");

        Check.Equal((byte)17, ServerQuery.ProtocolFor(200), "protocol 17 from app id 200");
        Check.Equal((byte)48, ServerQuery.ProtocolFor(199), "protocol 48 up to app id 199");
        Check.Equal(225840ul, ServerQuery.GameIdFor(225840), "the game ID of an app id");
        Check.Equal(0x04000070ul, ServerQuery.GameIdFor(0x01000070), "and of one with a high byte");
    }

    public static void PlayersAndRules()
    {
        // One byte counts the players, each of them is index 0, and the reply is one packet of
        // 2048 bytes: a player of 13 bytes makes 157.
        const int EntryBytes = 1 + 4 + 4 + 4;
        const int Fit = (ServerQuery.MaxReplyBytes - 6) / EntryBytes;
        ServerQuery.Player[] players = new ServerQuery.Player[300];
        for (int i = 0; i < players.Length; i++)
        {
            players[i] = new ServerQuery.Player { Name = "bot", Score = i, Duration = i };
        }

        byte[] reply = ServerQuery.PlayerReply(players);
        Check.Equal((byte)Fit, reply[5], "player count: as many as fit the packet");
        Check.Equal(6 + (Fit * EntryBytes), reply.Length, "player reply length");
        Check.Equal((byte)'D', reply[4], "player reply type");
        for (int i = 0; i < Fit; i++)
        {
            Check.Equal((byte)0, reply[6 + (i * EntryBytes)], "the index of a player is 0");
            Check.Equal(i, BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(6 + (i * EntryBytes) + 5)), "its score");
        }

        reply = ServerQuery.PlayerReply(players.AsSpan()[..200]);
        Check.Equal((byte)Fit, reply[5], "a list too long for the packet is cut at the packet");

        reply = ServerQuery.PlayerReply(players.AsSpan()[..16]);
        Check.Equal((byte)16, reply[5], "a list that fits is whole");
        Check.Equal(6 + (16 * EntryBytes), reply.Length, "player reply length");

        reply = ServerQuery.PlayerReply([]);
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'D', 0], reply, "no players");

        // The rules are one packet, with the count of all of them up front.
        (string, string)[] rules = [("coop", "0"), ("deathmatch", "1")];
        byte[] packet = ServerQuery.RuleReply(rules) ?? throw new Exception("no rules packet");
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'E', 2, 0, .. Encoding.UTF8.GetBytes("coop\00\0deathmatch\01\0")], packet, "rules packet");

        // A rule is 5 + 101 bytes: 19 of 200 fit, and the count says 200, as the real client's does.
        const int RuleBytes = 5 + 101;
        rules = new (string, string)[200];
        for (int i = 0; i < rules.Length; i++)
        {
            rules[i] = ("rule", new string('v', 100));
        }

        packet = ServerQuery.RuleReply(rules) ?? throw new Exception("no rules packet");
        Check.True(packet.Length <= 2048, $"a packet of {packet.Length} bytes stays below 2048");
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'E'], packet.AsSpan(0, 5), "an S2A_RULES");
        Check.Equal((ushort)200, BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(5)), "the count of all the rules");
        Check.Equal(7 + ((ServerQuery.MaxReplyBytes - 7) / RuleBytes * RuleBytes), packet.Length, "whole rules, and nothing cut");
        Check.Equal((ServerQuery.MaxReplyBytes - 7) / RuleBytes, CountRules([packet]), "the rules that fit");

        // A rule longer than a datagram is cut to fit one.
        packet = ServerQuery.RuleReply([("big", new string('v', 5000))]) ?? throw new Exception("no rules packet");
        Check.True(packet.Length <= 2048, $"an oversized rule is cut to {packet.Length} bytes");
        Check.Equal(1, CountRules([packet]), "and stays one rule");

        // No rules, no reply: the real client sends nothing.
        Check.True(ServerQuery.RuleReply([]) == null, "no rules");
    }

    public static void Challenge()
    {
        Check.Bytes([0xFF, 0xFF, 0xFF, 0xFF, (byte)'A', 0x78, 0x56, 0x34, 0x12], ServerQuery.ChallengeReply(0x12345678), "S2A_CHALLENGE");
    }

    /// <summary>Rules of a packet, counted by walking the NUL-terminated pairs.</summary>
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
