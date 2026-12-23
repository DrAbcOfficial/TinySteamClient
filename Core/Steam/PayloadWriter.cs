using System.Buffers.Binary;
using System.Text;

namespace TinySteamClient.Steam;

/// <summary>
/// Lays out a callback payload the way the Steamworks headers lay out their structs. Their
/// CSteamID member is packed to 1 byte and every other member is at most 4 bytes wide, so on
/// every supported platform each field starts on a 4-byte boundary and the struct ends on one.
/// </summary>
internal ref struct PayloadWriter
{
    private readonly Span<byte> _buffer;
    private int _offset;

    public PayloadWriter(Span<byte> buffer)
    {
        _buffer = buffer;
        _offset = 0;
    }

    private void Align4() => _offset = (_offset + 3) & ~3;

    public void Write(uint value)
    {
        Align4();
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer[_offset..], value);
        _offset += 4;
    }

    public void Write(int value) => Write(unchecked((uint)value));

    public void Write(ulong value)
    {
        Align4();
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer[_offset..], value);
        _offset += 8;
    }

    public void Write(bool value) => _buffer[_offset++] = value ? (byte)1 : (byte)0;

    /// <summary>A fixed-size char array holding a NUL-terminated UTF-8 string, zero filled behind it.</summary>
    public void WriteText(string text, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        Span<byte> destination = _buffer.Slice(_offset, capacity);
        destination.Clear();
        if (capacity > 1 && !string.IsNullOrEmpty(text))
        {
            int maxBytes = capacity - 1;
            int byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount <= maxBytes)
            {
                Encoding.UTF8.GetBytes(text, destination);
            }
            else
            {
                // Cut on a UTF-8 code-point boundary so a multi-byte character is never split.
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                int length = maxBytes;
                while (length > 0 && (bytes[length] & 0xC0) == 0x80)
                {
                    length--;
                }

                bytes.AsSpan(0, length).CopyTo(destination);
            }
        }

        _offset += capacity;
    }

    /// <summary>
    /// The bytes up to the end of the struct, optionally aligned to a 4-byte boundary. Structs
    /// whose trailing alignment is 1 (such as 18-byte GSClientGroupStatus_t) pass
    /// <paramref name="align4"/> = false rather than relying on buffer truncation.
    /// </summary>
    public ReadOnlySpan<byte> Finish(bool align4 = true)
    {
        if (align4)
        {
            Align4();
        }

        return _buffer[..Math.Min(_offset, _buffer.Length)];
    }
}
