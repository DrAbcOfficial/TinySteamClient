using System.Buffers.Binary;
using System.Text;

namespace TinySteamClient.Steam.A2S;

/// <summary>
/// Server browser queries, answered the way the real steamclient answers them: Source style
/// 'I' / 'D' / 'E', outright - no challenge handshake, which is what Valve's own steamclient64.dll
/// does for a five-byte A2S_PLAYER / A2S_RULES - and only while the engine says the server is
/// advertised. TINYSTEAM_A2S_CHALLENGE adds the handshake for A2S_PLAYER and A2S_RULES.
/// </summary>
internal static class ServerQuery
{
    public const byte A2S_INFO = (byte)'T';
    public const byte A2S_PLAYER = (byte)'U';
    public const byte A2S_RULES = (byte)'V';
    public const byte S2A_INFO_SRC = (byte)'I';
    public const byte S2A_INFO_GOLDSRC = (byte)'m';
    public const byte S2A_PLAYER = (byte)'D';
    public const byte S2A_RULES = (byte)'E';
    public const byte S2A_CHALLENGE = (byte)'A';

    /// <summary>The challenge of a request that has none yet.</summary>
    public const uint NoChallenge = 0xFFFFFFFF;

    /// <summary>A2S_INFO requests repeat this string after the header.</summary>
    public static readonly byte[] InfoRequest = Encoding.UTF8.GetBytes("Source Engine Query");

    /// <summary>Largest reply sent in one datagram; rules beyond that continue in further packets.</summary>
    private const int MaxDatagram = BuildConstants.A2SMaxDatagram;

    /// <summary>
    /// Longest string of an info reply. The engine decides how long a server name or a tag list
    /// is, and a reply has to fit one datagram: seven strings of this length and the fixed fields
    /// stay below <see cref="MaxDatagram"/>, which is what the build checks for the values it is given.
    /// </summary>
    private const int MaxInfoStringBytes = BuildConstants.A2SMaxStringBytes;

    /// <summary>Everything the info reply needs, copied out of the session under its lock.</summary>
    public struct Info
    {
        public byte Protocol;
        public string Address;
        public string Name;
        public string Map;
        public string Folder;
        public string Game;
        public uint AppId;
        public int Players;
        public int MaxPlayers;
        public int Bots;
        public bool Dedicated;
        public bool Passworded;
        public bool Secure;
        public string Version;
        public string Tags;
        public string SpectatorName;
        public ushort GamePort;
        public ushort SpectatorPort;
        public ulong SteamId;
    }

    public struct Player
    {
        public string Name;
        public int Score;
        public float Duration;
    }

    /// <summary>'T' + key: Source format, or the GoldSrc 'm' layout when requested.</summary>
    public static byte[] InfoReply(in Info info, bool legacy)
    {
        MemoryStream stream = new(256);
        if (legacy)
        {
            WriteHeader(stream, S2A_INFO_GOLDSRC);
            WriteString(stream, info.Address, "0.0.0.0:0", MaxInfoStringBytes);
            WriteString(stream, info.Name, maxBytes: MaxInfoStringBytes);
            WriteString(stream, info.Map, maxBytes: MaxInfoStringBytes);
            WriteString(stream, info.Folder, maxBytes: MaxInfoStringBytes);
            WriteString(stream, info.Game, maxBytes: MaxInfoStringBytes);
            WriteByte(stream, info.Players);
            WriteByte(stream, info.MaxPlayers);
            stream.WriteByte(info.Protocol);
            stream.WriteByte(info.Dedicated ? (byte)'D' : (byte)'L');
            stream.WriteByte(OperatingSystem.IsWindows() ? (byte)'W' : (byte)'L');
            stream.WriteByte(info.Passworded ? (byte)1 : (byte)0);
            // Mod: 0 for Half-Life itself; a mod info block is not known to the Steam API.
            stream.WriteByte(0);
            stream.WriteByte(info.Secure ? (byte)1 : (byte)0);
            WriteByte(stream, info.Bots);
            return stream.ToArray();
        }

        WriteHeader(stream, S2A_INFO_SRC);
        stream.WriteByte(info.Protocol);
        WriteString(stream, info.Name, maxBytes: MaxInfoStringBytes);
        WriteString(stream, info.Map, maxBytes: MaxInfoStringBytes);
        WriteString(stream, info.Folder, maxBytes: MaxInfoStringBytes);
        WriteString(stream, info.Game, maxBytes: MaxInfoStringBytes);
        // The 16-bit ID cannot hold AppIDs above 65535 (Sven Co-op's 225840 for one); the real
        // client writes 0 here and carries the full ID as the GameID at the end of the reply.
        WriteUInt16LittleEndian(stream, info.AppId > 0xFFFF ? (ushort)0 : (ushort)info.AppId);
        WriteByte(stream, info.Players);
        WriteByte(stream, info.MaxPlayers);
        WriteByte(stream, info.Bots);
        stream.WriteByte(info.Dedicated ? (byte)'d' : (byte)'l');
        stream.WriteByte(OperatingSystem.IsMacOS() ? (byte)'m' : OperatingSystem.IsWindows() ? (byte)'w' : (byte)'l');
        stream.WriteByte(info.Passworded ? (byte)1 : (byte)0);
        stream.WriteByte(info.Secure ? (byte)1 : (byte)0);
        WriteString(stream, info.Version, maxBytes: MaxInfoStringBytes);

        // Valve's extra-data flags; the fields follow in this order: port, SteamID, spectator,
        // keywords, GameID. The real client sends 0x91: port, SteamID, GameID.
        const byte EdfGamePort = 0x01;
        const byte EdfSteamId = 0x10;
        const byte EdfSpectator = 0x20;
        const byte EdfTags = 0x40;
        const byte EdfGameId = 0x80;

        byte flags = EdfGamePort | EdfSteamId | EdfGameId;
        if (info.Tags.Length > 0)
        {
            flags |= EdfTags;
        }

        if (info.SpectatorPort != 0)
        {
            flags |= EdfSpectator;
        }

        stream.WriteByte(flags);
        WriteUInt16LittleEndian(stream, info.GamePort);
        WriteUInt64LittleEndian(stream, info.SteamId);
        if (info.SpectatorPort != 0)
        {
            WriteUInt16LittleEndian(stream, info.SpectatorPort);
            WriteString(stream, info.SpectatorName, maxBytes: MaxInfoStringBytes);
        }

        if (info.Tags.Length > 0)
        {
            WriteString(stream, info.Tags, maxBytes: MaxInfoStringBytes);
        }

        WriteUInt64LittleEndian(stream, info.AppId);
        return stream.ToArray();
    }

    public static byte[] PlayerReply(ReadOnlySpan<Player> players)
    {
        // The count is one byte: a longer list is cut, not sent malformed.
        int count = Math.Min(players.Length, byte.MaxValue);
        MemoryStream stream = new(16 + count * 32);
        WriteHeader(stream, S2A_PLAYER);
        WriteByte(stream, count);
        for (int i = 0; i < count; i++)
        {
            stream.WriteByte((byte)i);
            WriteString(stream, players[i].Name);
            WriteInt32LittleEndian(stream, players[i].Score);
            WriteSingleLittleEndian(stream, players[i].Duration);
        }

        return stream.ToArray();
    }

    /// <summary>'E' replies; every packet repeats the total rule count so the client can reassemble.</summary>
    public static List<byte[]> RuleReplies(ReadOnlySpan<(string Name, string Value)> rules)
    {
        int count = Math.Min(rules.Length, ushort.MaxValue);
        List<byte[]> packets = new(1);
        MemoryStream stream = new(MaxDatagram);
        WriteHeader(stream, S2A_RULES);
        WriteUInt16LittleEndian(stream, (ushort)count);

        for (int i = 0; i < count; i++)
        {
            byte[] bytes = RuleEntry(rules[i].Name, rules[i].Value);
            if (stream.Length + bytes.Length > MaxDatagram && stream.Length > 7)
            {
                packets.Add(stream.ToArray());
                stream = new MemoryStream(MaxDatagram);
                WriteHeader(stream, S2A_RULES);
                WriteUInt16LittleEndian(stream, (ushort)count);
            }

            stream.Write(bytes);
        }

        packets.Add(stream.ToArray());
        return packets;
    }

    /// <summary>'A' and the challenge to echo: what a query gets when it has none yet.</summary>
    public static byte[] ChallengeReply(uint challenge)
    {
        byte[] reply = new byte[9];
        reply[0] = reply[1] = reply[2] = reply[3] = 0xFF;
        reply[4] = S2A_CHALLENGE;
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(5), challenge);
        return reply;
    }

    /// <summary>
    /// One "name\0value\0" pair. A rule cannot be split across packets, so one longer than a
    /// datagram has its parts cut to fit.
    /// </summary>
    private static byte[] RuleEntry(string name, string value)
    {
        // The packet header takes 7 bytes, the two terminators one each.
        const int NameBytes = MaxDatagram / 2;
        MemoryStream entry = new(64);
        WriteString(entry, name, maxBytes: NameBytes);
        WriteString(entry, value, maxBytes: MaxDatagram - 7 - NameBytes - 2);
        return entry.ToArray();
    }

    private static void WriteHeader(MemoryStream stream, byte type)
    {
        stream.WriteByte(0xFF);
        stream.WriteByte(0xFF);
        stream.WriteByte(0xFF);
        stream.WriteByte(0xFF);
        stream.WriteByte(type);
    }

    /// <summary>
    /// Writes a string as UTF-8 followed by NUL; an embedded NUL would truncate the field, and
    /// more than <paramref name="maxBytes"/> bytes are cut at a character boundary.
    /// </summary>
    private static void WriteString(MemoryStream stream, string value, string fallback = "", int maxBytes = int.MaxValue)
    {
        string text = string.IsNullOrEmpty(value) ? fallback : value.Replace('\0', ' ');
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > maxBytes)
        {
            bytes = TruncateUtf8(bytes, maxBytes);
        }

        stream.Write(bytes);
        stream.WriteByte(0);
    }

    /// <summary>The first <paramref name="maxBytes"/> bytes, never splitting a UTF-8 sequence. The
    /// session's setters keep what the engine tells them through it as well.</summary>
    internal static byte[] TruncateUtf8(byte[] bytes, int maxBytes)
    {
        int length = maxBytes;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return bytes[..length];
    }

    private static void WriteByte(MemoryStream stream, int value)
    {
        stream.WriteByte((byte)Math.Clamp(value, 0, 255));
    }

    private static void WriteInt32LittleEndian(MemoryStream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt16LittleEndian(MemoryStream stream, ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt64LittleEndian(MemoryStream stream, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteSingleLittleEndian(MemoryStream stream, float value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buffer, value);
        stream.Write(buffer);
    }
}
