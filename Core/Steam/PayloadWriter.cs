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
        _buffer.Slice(_offset, capacity).Clear();
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        bytes.AsSpan(0, Math.Min(bytes.Length, capacity - 1)).CopyTo(_buffer[_offset..]);
        _offset += capacity;
    }

    /// <summary>
    /// The bytes up to the end of the struct, trailing alignment included. A struct that ends
    /// without padding (GSClientGroupStatus_t is two 8-byte IDs and two flags, 18 bytes) ends
    /// where its last member does.
    /// </summary>
    public ReadOnlySpan<byte> Finish()
    {
        Align4();
        return _buffer[..Math.Min(_offset, _buffer.Length)];
    }
}
