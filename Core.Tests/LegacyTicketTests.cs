using System.Buffers.Binary;
using TinySteamClient.Steam;

namespace TinySteamClient.Tests;

internal static class LegacyTicketTests
{
    private const ulong SteamId = 0x0110000100000001;
    private const uint AppId = 70;
    private const uint TokenTime = 1700000000;
    private const uint Issued = 1700000000;
    private const uint Expires = 1700003600;

    public static void Run()
    {
        // The smallest blob there is: a 20-byte token, a 46-byte header, a 128-byte signature.
        Check.True(LegacyTicket.TryParse(Ticket(), out LegacyTicket ticket, out string error), "a bare certificate: " + error);
        Check.Equal(202, ticket.Blob.Length, "blob length");
        Check.Equal(4u, ticket.Version, "version");
        Check.Equal(SteamId, ticket.SteamID, "certificate SteamID");
        Check.Equal(SteamId, ticket.TokenSteamID, "token SteamID");
        Check.Equal(0x1122334455667788ul, ticket.TokenNonce, "token nonce");
        Check.Equal(TokenTime, ticket.TokenTime, "token time");
        Check.Equal(AppId, ticket.AppId, "app id");
        Check.Equal(Issued, ticket.TimeIssued, "time generated");
        Check.Equal(Expires, ticket.TimeExpires, "time expires");
        Check.Equal(20, ticket.Token.Length, "token length");
        Check.Equal(46, ticket.CertificateHeader.Length, "header length");
        Check.Equal(128, ticket.Signature.Length, "signature length");

        // The header is as long as it declares: licenses follow the fixed fields.
        Check.True(LegacyTicket.TryParse(Ticket(licenses: 2), out ticket, out error), "two licenses: " + error);
        Check.Equal(54, ticket.CertificateHeader.Length, "header length with two licenses");
        Check.Equal(210, ticket.Blob.Length, "blob length with two licenses");

        // The signature is what follows the header, wherever the certificate ends.
        byte[] withTrailer = Ticket(trailing: 4);
        Check.True(LegacyTicket.TryParse(withTrailer, out ticket, out error), "bytes behind the signature: " + error);
        Check.Equal(46, ticket.CertificateHeader.Length, "header length");
        Check.Bytes(withTrailer.AsSpan(28 + 46, 128), ticket.Signature, "signature");

        // A certificate of another version has other fields.
        Check.False(LegacyTicket.TryParse(Ticket(version: 3), out _, out error), "version 3");
        Check.True(error.Contains("version 3"), "the reason names the version: " + error);

        // The lengths have to add up.
        Check.False(LegacyTicket.TryParse(new byte[27], out _, out error), "shorter than a token");
        Check.False(LegacyTicket.TryParse(WithUInt32(Ticket(), 0, 21), out _, out error), "a token of 21 bytes");
        Check.False(LegacyTicket.TryParse(WithUInt32(Ticket(), 24, 173), out _, out error), "a certificate shorter than a header and a signature");
        Check.False(LegacyTicket.TryParse(WithUInt32(Ticket(), 24, 175), out _, out error), "a certificate longer than the blob");
        Check.False(LegacyTicket.TryParse(WithUInt32(Ticket(), 28, 45), out _, out error), "a header of 45 bytes");
        Check.False(LegacyTicket.TryParse(WithUInt32(Ticket(), 28, 47), out _, out error), "a header overlapping the signature");
    }

    /// <summary>
    /// A connect blob laid out as the client sends it. The signature is filler: nothing here
    /// verifies it, that is CertificateVerifier's business.
    /// </summary>
    private static byte[] Ticket(uint version = 4, int licenses = 0, int trailing = 0)
    {
        int headerLength = 46 + 4 * licenses;
        int certificateLength = headerLength + 128 + trailing;
        byte[] blob = new byte[4 + 20 + 4 + certificateLength];

        BinaryPrimitives.WriteUInt32LittleEndian(blob, 20);
        BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(4), 0x1122334455667788);
        BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(12), SteamId);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20), TokenTime);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24), (uint)certificateLength);

        Span<byte> header = blob.AsSpan(28, headerLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)headerLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], version);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], SteamId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], AppId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], 0x0A000001);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], 0xC0A80105);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], Issued);
        BinaryPrimitives.WriteUInt32LittleEndian(header[36..], Expires);
        BinaryPrimitives.WriteUInt16LittleEndian(header[40..], (ushort)licenses);

        // The license list, the DLC count and the reserved word stay zero; the signature is zero.
        return blob;
    }

    private static byte[] WithUInt32(byte[] blob, int offset, uint value)
    {
        byte[] copy = (byte[])blob.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }
}
