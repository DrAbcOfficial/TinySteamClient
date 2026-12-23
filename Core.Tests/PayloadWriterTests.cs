using System.Buffers.Binary;
using SteamKit2;
using TinySteamClient.Steam;

namespace TinySteamClient.Tests;

internal static class PayloadWriterTests
{
    /// <summary>The callback payloads the core lays out itself, against the SDK's structs.</summary>
    public static void Run()
    {
        // ValidateAuthTicketResponse_t: CSteamID, EAuthSessionResponse, CSteamID - 20 bytes.
        Span<byte> buffer = stackalloc byte[20];
        PayloadWriter writer = new(buffer);
        writer.Write(0x0110000100000001ul);
        writer.Write(2);
        writer.Write(0x0110000100000002ul);
        ReadOnlySpan<byte> payload = writer.Finish();
        Check.Equal(20, payload.Length, "ValidateAuthTicketResponse_t size");
        Check.Equal(0x0110000100000001ul, BinaryPrimitives.ReadUInt64LittleEndian(payload), "SteamID");
        Check.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(payload[8..]), "response");
        Check.Equal(0x0110000100000002ul, BinaryPrimitives.ReadUInt64LittleEndian(payload[12..]), "owner");

        // GSClientDeny_t: CSteamID, EDenyReason, char[128] - 140 bytes.
        buffer = stackalloc byte[144];
        writer = new PayloadWriter(buffer);
        writer.Write(1ul);
        writer.Write(4);
        writer.WriteText("no license", 128);
        payload = writer.Finish();
        Check.Equal(140, payload.Length, "GSClientDeny_t size");
        Check.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(payload[8..]), "reason");
        Check.Bytes("no license\0"u8, payload.Slice(12, 11), "text");
        Check.Equal((byte)0, payload[139], "the text array ends zeroed");

        // GSClientGroupStatus_t: two CSteamIDs and two bools - 18 bytes, independent of scratch buffer size.
        buffer = stackalloc byte[32];
        writer = new PayloadWriter(buffer);
        writer.Write(1ul);
        writer.Write(2ul);
        writer.Write(true);
        writer.Write(false);
        payload = writer.Finish(align4: false);
        Check.Equal(18, payload.Length, "GSClientGroupStatus_t size without trailing alignment");
        Check.Equal((byte)1, payload[16], "member");
        Check.Equal((byte)0, payload[17], "officer");

        // SteamServerConnectFailure_t: EResult, bool - 8 bytes with the padding.
        buffer = stackalloc byte[8];
        writer = new PayloadWriter(buffer);
        writer.Write((int)EResult.NoConnection);
        writer.Write(value: true);
        payload = writer.Finish();
        Check.Equal(8, payload.Length, "SteamServerConnectFailure_t size");
        Check.Equal((int)EResult.NoConnection, BinaryPrimitives.ReadInt32LittleEndian(payload), "result");
        Check.Equal((byte)1, payload[4], "still retrying");
        Check.Equal((byte)0, payload[5], "padding");

        // GSClientKick_t: CSteamID, EDenyReason - 12 bytes.
        buffer = stackalloc byte[12];
        writer = new PayloadWriter(buffer);
        writer.Write(1ul);
        writer.Write(5);
        Check.Equal(12, writer.Finish().Length, "GSClientKick_t size");

        // A text longer than its array is cut, and the rest is zero.
        buffer = stackalloc byte[8];
        writer = new PayloadWriter(buffer);
        writer.WriteText("abcdefgh", 4);
        Check.Bytes("abc\0"u8, writer.Finish(), "cut text");

        // Multi-byte UTF-8 text is cut on a code-point boundary, never mid-character.
        buffer = stackalloc byte[8];
        writer = new PayloadWriter(buffer);
        writer.WriteText("中文测试", 8);
        Check.Bytes([0xE4, 0xB8, 0xAD, 0xE6, 0x96, 0x87, 0, 0], writer.Finish(), "UTF-8 cut on code-point boundary");

        Check.Throws<ArgumentOutOfRangeException>(() =>
        {
            Span<byte> tiny = stackalloc byte[4];
            PayloadWriter bad = new(tiny);
            bad.WriteText("x", 0);
        }, "zero capacity rejected");
    }
}
