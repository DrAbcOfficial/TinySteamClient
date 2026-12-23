using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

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
    public static ReadOnlySpan<byte> InfoRequest => "Source Engine Query"u8;

    /// <summary>
    /// The buffer a reply is written into, and all that is sent: the real client fills one of
    /// 2048 bytes for A2S_RULES and A2S_PLAYER and sends it as it is, whatever did not fit.
    /// </summary>
    public const int MaxReplyBytes = BuildConstants.A2SMaxDatagram;

    /// <summary>Stack buffer threshold above which pooled memory is rented instead of stackalloc.</summary>
    private const int StackBufferLimit = 4096;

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

    private static byte[]? RentIfLarge(int size) => size > StackBufferLimit ? ArrayPool<byte>.Shared.Rent(size) : null;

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
        byte[]? rented = RentIfLarge(MaxReplyBytes);
        try
        {
            Span<byte> buffer = rented != null ? rented.AsSpan(0, MaxReplyBytes) : stackalloc byte[MaxReplyBytes <= StackBufferLimit ? MaxReplyBytes : 0];
            DatagramWriter writer = new(buffer);
            WriteInfo(ref writer, in info, legacy, identity);
            return writer.ToArray();
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void WriteInfo(ref DatagramWriter writer, in Info info, bool legacy, bool identity)
    {
        if (legacy)
        {
            writer.WriteHeader(S2A_INFO_GOLDSRC);
            writer.WriteString(info.Address, "0.0.0.0:0", MaxInfoStringBytes);
            writer.WriteString(info.Name, maxBytes: MaxInfoStringBytes);
            writer.WriteString(info.Map, maxBytes: MaxInfoStringBytes);
            writer.WriteString(info.Folder, maxBytes: MaxInfoStringBytes);
            writer.WriteString(info.Game, maxBytes: MaxInfoStringBytes);
            writer.WriteClampedByte(info.Players);
            writer.WriteClampedByte(info.MaxPlayers);
            writer.WriteByte(ProtocolFor(info.AppId));
            writer.WriteByte(info.Dedicated ? (byte)'D' : (byte)'L');
            writer.WriteByte(OperatingSystem.IsWindows() ? (byte)'W' : (byte)'L');
            writer.WriteByte(info.Passworded ? (byte)1 : (byte)0);
            // Mod: 0 for Half-Life itself; a mod info block is not known to the Steam API.
            writer.WriteByte(0);
            writer.WriteByte(info.Secure ? (byte)1 : (byte)0);
            writer.WriteClampedByte(info.Bots);
            return;
        }

        writer.WriteHeader(S2A_INFO_SRC);
        writer.WriteByte(ProtocolFor(info.AppId));
        writer.WriteString(info.Name, maxBytes: MaxInfoStringBytes);
        writer.WriteString(info.Map, maxBytes: MaxInfoStringBytes);
        writer.WriteString(info.Folder, maxBytes: MaxInfoStringBytes);
        writer.WriteString(info.Game, maxBytes: MaxInfoStringBytes);
        // The 16-bit ID cannot hold AppIDs above 65535 (Sven Co-op's 225840 for one); the real
        // client writes 0 here and carries the full ID as the GameID at the end of the reply.
        writer.WriteUInt16LittleEndian(info.AppId > 0xFFFF ? (ushort)0 : (ushort)info.AppId);
        writer.WriteClampedByte(info.Players);
        writer.WriteClampedByte(info.MaxPlayers);
        writer.WriteClampedByte(info.Bots);
        writer.WriteByte(info.Dedicated ? (byte)'d' : (byte)'l');
        writer.WriteByte(OperatingSystem.IsMacOS() ? (byte)'m' : OperatingSystem.IsWindows() ? (byte)'w' : (byte)'l');
        writer.WriteByte(info.Passworded ? (byte)1 : (byte)0);
        writer.WriteByte(info.Secure ? (byte)1 : (byte)0);

        // The real client has no version to name here: an empty string.
        writer.WriteString(string.Empty, maxBytes: MaxInfoStringBytes);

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

        writer.WriteByte(flags);
        if (info.GamePort != 0)
        {
            writer.WriteUInt16LittleEndian(info.GamePort);
        }

        if (steamId)
        {
            writer.WriteUInt64LittleEndian(info.SteamId);
        }

        if (info.SpectatorPort != 0)
        {
            writer.WriteUInt16LittleEndian(info.SpectatorPort);
            writer.WriteString(info.SpectatorName, maxBytes: MaxInfoStringBytes);
        }

        writer.WriteString(info.Tags, maxBytes: MaxInfoStringBytes);
        if (identity)
        {
            writer.WriteUInt64LittleEndian(GameIdFor(info.AppId));
        }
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
        byte[]? rented = RentIfLarge(MaxReplyBytes);
        try
        {
            Span<byte> buffer = rented != null ? rented.AsSpan(0, MaxReplyBytes) : stackalloc byte[MaxReplyBytes <= StackBufferLimit ? MaxReplyBytes : 0];
            DatagramWriter writer = new(buffer);
            writer.WriteHeader(S2A_PLAYER);
            int countAt = writer.Length;
            writer.WriteByte(0);

            int count = 0;
            for (int i = 0; i < players.Length && count < byte.MaxValue; i++)
            {
                int before = writer.Length;
                writer.WriteByte(0);
                writer.WriteString(players[i].Name, maxBytes: MaxReplyBytes);
                writer.WriteInt32LittleEndian(players[i].Score);
                writer.WriteSingleLittleEndian(players[i].Duration);
                if (writer.Overflowed)
                {
                    // Out of the buffer: this player is not in the reply.
                    writer.Rewind(before);
                    break;
                }

                count++;
            }

            buffer[countAt] = (byte)count;
            return writer.ToArray();
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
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

        byte[]? rented = RentIfLarge(MaxReplyBytes);
        try
        {
            Span<byte> buffer = rented != null ? rented.AsSpan(0, MaxReplyBytes) : stackalloc byte[MaxReplyBytes <= StackBufferLimit ? MaxReplyBytes : 0];
            DatagramWriter writer = new(buffer);
            writer.WriteHeader(S2A_RULES);
            writer.WriteUInt16LittleEndian((ushort)Math.Min(rules.Length, ushort.MaxValue));

            // The packet header takes 7 bytes, the two terminators one each.
            const int NameBytes = MaxReplyBytes / 2;
            const int ValueBytes = MaxReplyBytes - 7 - NameBytes - 2;
            for (int i = 0; i < rules.Length; i++)
            {
                int before = writer.Length;
                writer.WriteString(rules[i].Name, maxBytes: NameBytes);
                writer.WriteString(rules[i].Value, maxBytes: ValueBytes);
                if (writer.Overflowed)
                {
                    writer.Rewind(before);
                    break;
                }
            }

            return writer.ToArray();
        }
        finally
        {
            if (rented != null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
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

    /// <summary>The first <paramref name="maxBytes"/> bytes, never splitting a UTF-8 sequence. The
    /// session's setters keep what the engine tells them through it as well.</summary>
    internal static ReadOnlySpan<byte> TruncateUtf8(ReadOnlySpan<byte> bytes, int maxBytes)
    {
        if (bytes.Length <= maxBytes)
        {
            return bytes;
        }

        int length = maxBytes;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return bytes[..length];
    }

    /// <summary>Zero-allocation datagram builder over a caller-owned buffer.</summary>
    private ref struct DatagramWriter(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;
        private int _offset;
        private bool _overflowed;

        public readonly int Length => _offset;
        public readonly bool Overflowed => _overflowed;

        public void Rewind(int offset)
        {
            _offset = offset;
            _overflowed = false;
        }

        public readonly byte[] ToArray() => _buffer[.._offset].ToArray();

        public void WriteHeader(byte type)
        {
            if (_overflowed || _buffer.Length - _offset < 5)
            {
                _overflowed = true;
                return;
            }

            _buffer[_offset++] = 0xFF;
            _buffer[_offset++] = 0xFF;
            _buffer[_offset++] = 0xFF;
            _buffer[_offset++] = 0xFF;
            _buffer[_offset++] = type;
        }

        public void WriteByte(byte value)
        {
            if (_overflowed || _offset >= _buffer.Length)
            {
                _overflowed = true;
                return;
            }

            _buffer[_offset++] = value;
        }

        public void WriteClampedByte(int value) => WriteByte((byte)Math.Clamp(value, 0, 255));

        public void WriteInt32LittleEndian(int value)
        {
            if (_overflowed || _buffer.Length - _offset < 4)
            {
                _overflowed = true;
                return;
            }

            BinaryPrimitives.WriteInt32LittleEndian(_buffer[_offset..], value);
            _offset += 4;
        }

        public void WriteUInt16LittleEndian(ushort value)
        {
            if (_overflowed || _buffer.Length - _offset < 2)
            {
                _overflowed = true;
                return;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(_buffer[_offset..], value);
            _offset += 2;
        }

        public void WriteUInt64LittleEndian(ulong value)
        {
            if (_overflowed || _buffer.Length - _offset < 8)
            {
                _overflowed = true;
                return;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(_buffer[_offset..], value);
            _offset += 8;
        }

        public void WriteSingleLittleEndian(float value)
        {
            if (_overflowed || _buffer.Length - _offset < 4)
            {
                _overflowed = true;
                return;
            }

            BinaryPrimitives.WriteSingleLittleEndian(_buffer[_offset..], value);
            _offset += 4;
        }

        /// <summary>
        /// Writes a string as UTF-8 followed by NUL directly into the buffer; embedded NULs are
        /// replaced with spaces, and strings exceeding <paramref name="maxBytes"/> are cut at a
        /// code-point boundary. Marks <see cref="Overflowed"/> when the truncated string does not
        /// fit the remaining datagram space.
        /// </summary>
        public void WriteString(string value, string fallback = "", int maxBytes = int.MaxValue)
        {
            if (_overflowed)
            {
                return;
            }

            int remaining = _buffer.Length - _offset;
            if (remaining <= 0)
            {
                _overflowed = true;
                return;
            }

            ReadOnlySpan<char> source = string.IsNullOrEmpty(value) ? fallback.AsSpan() : value.AsSpan();
            int fieldCap = Math.Min(maxBytes, remaining - 1);
            Span<byte> target = _buffer.Slice(_offset, fieldCap);
            OperationStatus status = Utf8.FromUtf16(source, target, out int charsRead, out int bytesWritten, replaceInvalidSequences: true);

            if (status == OperationStatus.DestinationTooSmall && remaining - 1 < maxBytes)
            {
                // Check whether the next code point would still have fit inside maxBytes: if so,
                // it was the packet buffer that ran out rather than the field's own limit.
                int nextBytes = Rune.DecodeFromUtf16(source[charsRead..], out Rune nextRune, out _) == OperationStatus.Done
                    ? nextRune.Utf8SequenceLength
                    : 3;
                if (bytesWritten + nextBytes <= maxBytes)
                {
                    _overflowed = true;
                    return;
                }
            }

            // In UTF-8 a 0x00 byte only ever represents U+0000, so replacing it in place is exact.
            _buffer.Slice(_offset, bytesWritten).Replace((byte)0, (byte)' ');
            _offset += bytesWritten;
            _buffer[_offset++] = 0;
        }
    }
}
