using System.Buffers.Binary;
using System.Text;

namespace TinySteamClient.Steam.A2S;

/// <summary>
/// Server browser queries, answered the way the real steamclient answers them: Source style
/// 'I' / 'D' / 'E', each in one packet. When a query is answered at all, and the challenge
/// handshake, are the session's (GameServerSession.A2S.cs); this is the layout of the replies,
/// as the real client writes them.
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

    /// <summary>A2S_INFO requests repeat this string, and a NUL, after the header.</summary>
    public static readonly byte[] InfoRequest = Encoding.UTF8.GetBytes("Source Engine Query");

    /// <summary>
    /// The buffer a reply is written into, and all that is sent: the real client fills one of
    /// 2048 bytes for A2S_RULES and A2S_PLAYER and sends it as it is, whatever did not fit.
    /// </summary>
    public const int MaxReplyBytes = BuildConstants.A2SMaxDatagram;

    /// <summary>
    /// Longest string of an info reply. The engine decides how long a server name or a tag list
    /// is, and a reply has to fit one datagram: seven strings of this length and the fixed fields
    /// stay below <see cref="MaxReplyBytes"/>, which is what the build checks for the values it is given.
    /// </summary>
    private const int MaxInfoStringBytes = BuildConstants.A2SMaxStringBytes;

    /// <summary>Everything the info reply needs, copied out of the session under its lock.</summary>
    public struct Info
    {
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

    /// <summary>
    /// The protocol byte of an info reply, by the real client's rule: 17 for an app id above
    /// 199, 48 for the old GoldSrc ones below.
    /// </summary>
    public static byte ProtocolFor(uint appId) => appId > 199 ? (byte)0x11 : (byte)0x30;

    /// <summary>
    /// 'T' + key: Source format, or the GoldSrc 'm' layout when requested.
    /// </summary>
    /// <remarks>
    /// <paramref name="identity"/> is whether the request left the server's SteamID and game ID to
    /// be named: the real client writes both for a request that carries nothing behind its
    /// challenge, which every request by the protocol does, and leaves them out for one that
    /// carries a revision it already has.
    /// </remarks>
    public static byte[] InfoReply(in Info info, bool legacy, bool identity)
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
            stream.WriteByte(ProtocolFor(info.AppId));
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
        stream.WriteByte(ProtocolFor(info.AppId));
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

        // The real client has no version to name here: an empty string.
        WriteString(stream, string.Empty, maxBytes: MaxInfoStringBytes);

        // Valve's extra-data flags; the fields follow in this order: port, SteamID, spectator,
        // keywords, GameID. The tags are always there, the port whenever the server has one, the
        // SteamID only for a server that has one to name.
        const byte EdfGamePort = 0x80;
        const byte EdfSteamId = 0x10;
        const byte EdfSpectator = 0x40;
        const byte EdfTags = 0x20;
        const byte EdfGameId = 0x01;

        byte flags = EdfTags;
        if (info.GamePort != 0)
        {
            flags |= EdfGamePort;
        }

        bool steamId = identity && info.SteamId != 0;
        if (steamId)
        {
            flags |= EdfSteamId;
        }

        if (info.SpectatorPort != 0)
        {
            flags |= EdfSpectator;
        }

        if (identity)
        {
            flags |= EdfGameId;
        }

        stream.WriteByte(flags);
        if (info.GamePort != 0)
        {
            WriteUInt16LittleEndian(stream, info.GamePort);
        }

        if (steamId)
        {
            WriteUInt64LittleEndian(stream, info.SteamId);
        }

        if (info.SpectatorPort != 0)
        {
            WriteUInt16LittleEndian(stream, info.SpectatorPort);
            WriteString(stream, info.SpectatorName, maxBytes: MaxInfoStringBytes);
        }

        WriteString(stream, info.Tags, maxBytes: MaxInfoStringBytes);
        if (identity)
        {
            WriteUInt64LittleEndian(stream, GameIdFor(info.AppId));
        }

        return stream.ToArray();
    }

    /// <summary>The game ID of an app: what the real client makes of the app id where 64 bits are asked for.</summary>
    public static ulong GameIdFor(uint appId) => ((appId & 0xFF000000) << 2) | (appId & 0xFFFFFF);

    /// <summary>
    /// The 'D' reply: one packet. Its count is one byte, and what does not fit the buffer is left
    /// out, as in the real client - with the count of what is there, so that the reply reads
    /// back. The real client numbers no players: the index of each is 0.
    /// </summary>
    public static byte[] PlayerReply(ReadOnlySpan<Player> players)
    {
        MemoryStream stream = new(MaxReplyBytes);
        WriteHeader(stream, S2A_PLAYER);
        long countAt = stream.Length;
        stream.WriteByte(0);
        int count = 0;
        for (int i = 0; i < players.Length && count < byte.MaxValue; i++)
        {
            long before = stream.Length;
            stream.WriteByte(0);
            WriteString(stream, players[i].Name, maxBytes: MaxReplyBytes);
            WriteInt32LittleEndian(stream, players[i].Score);
            WriteSingleLittleEndian(stream, players[i].Duration);
            if (stream.Length > MaxReplyBytes)
            {
                // Out of the buffer: this player is not in the reply.
                stream.SetLength(before);
                break;
            }

            count++;
        }

        stream.Seek(countAt, SeekOrigin.Begin);
        stream.WriteByte((byte)count);
        return stream.ToArray();
    }

    /// <summary>
    /// The 'E' reply: one packet, as the real client's, with the count of all the rules up front
    /// and the rules in order until the buffer is full - a rule that does not fit is left out
    /// whole. Null when there are no rules: the real client sends nothing then.
    /// </summary>
    public static byte[]? RuleReply(ReadOnlySpan<(string Name, string Value)> rules)
    {
        if (rules.Length == 0)
        {
            return null;
        }

        MemoryStream stream = new(MaxReplyBytes);
        WriteHeader(stream, S2A_RULES);
        WriteUInt16LittleEndian(stream, (ushort)Math.Min(rules.Length, ushort.MaxValue));
        for (int i = 0; i < rules.Length; i++)
        {
            long before = stream.Length;
            // The packet header takes 7 bytes, the two terminators one each.
            const int NameBytes = MaxReplyBytes / 2;
            WriteString(stream, rules[i].Name, maxBytes: NameBytes);
            WriteString(stream, rules[i].Value, maxBytes: MaxReplyBytes - 7 - NameBytes - 2);
            if (stream.Length > MaxReplyBytes)
            {
                stream.SetLength(before);
                break;
            }
        }

        return stream.ToArray();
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
