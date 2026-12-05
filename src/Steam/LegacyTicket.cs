using System.Buffers.Binary;

namespace TinySteamClient.Steam;

/// <summary>
/// The blob a GoldSrc client appends to its "connect" command, produced by the real client's
/// InitiateGameConnection_DEPRECATED (and by GoldsrcNetClient.SteamKitAuthProvider):
/// <code>
/// u32 tokenLength = 20 | GC token: nonce u64 | steamID u64 | tokenTime u32
/// u32 certLength   | App Ownership Certificate v4, 178 bytes:
///                    u32 headerLength = 50 | u32 version = 4 | u64 steamID | u32 appID | u32 externalIP
///                    | u32 internalIP | u32 flags | u32 timeGenerated | u32 timeExpires
///                    | u16 licenseCount | u32 licenses[] | u16 dlcCount | u16 reserved
///                    | RSA-1024 signature over the header (128 bytes)
/// </code>
/// The certificate is signed by Valve and checked locally; whether the token was really issued to
/// this user and not used before is something only Steam can answer.
/// </summary>
internal sealed class LegacyTicket
{
    public const int TokenLength = 20;
    public const int CertificateHeaderLength = 50;
    public const int SignatureLength = 128;
    public const int CertificateLength = CertificateHeaderLength + SignatureLength;

    public uint Version { get; init; }

    /// <summary>The account the certificate was issued to. This is the identity to trust.</summary>
    public ulong SteamID { get; init; }

    /// <summary>The account named in the token; has to agree with <see cref="SteamID"/>.</summary>
    public ulong TokenSteamID { get; init; }

    /// <summary>The token's nonce; with the SteamID it identifies the token.</summary>
    public ulong TokenNonce { get; init; }

    /// <summary>When the token was generated (unix time).</summary>
    public uint TokenTime { get; init; }

    public uint AppId { get; init; }
    public uint TimeIssued { get; init; }
    public uint TimeExpires { get; init; }

    /// <summary>The 20-byte game connect token: nonce, SteamID, issue time.</summary>
    public byte[] Token { get; init; } = [];

    /// <summary>The 50 signed bytes of the certificate.</summary>
    public byte[] CertificateHeader { get; init; } = [];

    /// <summary>The certificate signature as transmitted.</summary>
    public byte[] Signature { get; init; } = [];

    /// <summary>The complete blob as the client sent it.</summary>
    public byte[] Blob { get; init; } = [];

    public static bool TryParse(ReadOnlySpan<byte> blob, out LegacyTicket ticket, out string error)
    {
        const int HeaderLength = 4 + TokenLength + 4;

        if (blob.Length < HeaderLength + CertificateLength)
        {
            error = $"auth blob is {blob.Length} bytes, expected at least {HeaderLength + CertificateLength}";
            ticket = null!;
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(blob) != TokenLength)
        {
            error = "auth blob token length is not 20";
            ticket = null!;
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(4 + TokenLength)) != CertificateLength)
        {
            error = "auth blob certificate length is not 178";
            ticket = null!;
            return false;
        }

        ReadOnlySpan<byte> certificate = blob.Slice(HeaderLength, CertificateLength);
        uint declaredHeader = BinaryPrimitives.ReadUInt32LittleEndian(certificate);
        if (declaredHeader != CertificateHeaderLength)
        {
            error = $"auth blob certificate header length is {declaredHeader}, expected {CertificateHeaderLength}";
            ticket = null!;
            return false;
        }

        ReadOnlySpan<byte> token = blob.Slice(4, TokenLength);
        ReadOnlySpan<byte> header = certificate[..CertificateHeaderLength];
        ticket = new LegacyTicket
        {
            Version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]),
            SteamID = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]),
            TokenNonce = BinaryPrimitives.ReadUInt64LittleEndian(token),
            TokenSteamID = BinaryPrimitives.ReadUInt64LittleEndian(token[8..]),
            TokenTime = BinaryPrimitives.ReadUInt32LittleEndian(token[16..]),
            AppId = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]),
            TimeIssued = BinaryPrimitives.ReadUInt32LittleEndian(header[32..]),
            TimeExpires = BinaryPrimitives.ReadUInt32LittleEndian(header[36..]),
            Token = token.ToArray(),
            CertificateHeader = certificate[..CertificateHeaderLength].ToArray(),
            Signature = certificate[CertificateHeaderLength..].ToArray(),
            Blob = blob.ToArray(),
        };

        error = string.Empty;
        return true;
    }
}
