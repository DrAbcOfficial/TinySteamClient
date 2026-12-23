using System.Buffers.Binary;

namespace TinySteamClient.Steam;

/// <summary>
/// The blob a GoldSrc client appends to its "connect" command, produced by the real client's
/// InitiateGameConnection_DEPRECATED (and by GoldsrcNetClient.SteamKitAuthProvider):
/// <code>
/// u32 tokenLength = 20 | GC token: nonce u64 | steamID u64 | tokenTime u32
/// u32 certLength   | App Ownership Certificate v4: a header, then an RSA-1024 signature over it (128 bytes):
///                    u32 headerLength | u32 version = 4 | u64 steamID | u32 appID | u32 externalIP
///                    | u32 internalIP | u32 flags | u32 timeGenerated | u32 timeExpires
///                    | u16 licenseCount | u32 licenses[] | u16 dlcCount | DLC entries | u16 reserved
/// </code>
/// The header is as long as its first field says: the license and DLC lists belong to the account and
/// the app, so the certificate has no fixed size. 46 bytes with neither (the fixed fields, the two
/// counts and the reserved word), 50 for a Spacewar certificate with one license, 62 for a Sven Co-op
/// certificate with one license and two DLC entries. The signature covers exactly the header, so the
/// declared length is what gets hashed.
/// The certificate is signed by Valve and checked locally; whether the token was really issued to
/// this user and not used before is something only Steam can answer.
/// </summary>
internal sealed class LegacyTicket
{
    public const int TokenLength = 20;
    public const int SignatureLength = 128;

    /// <summary>The smallest header there is: no license, no DLC.</summary>
    public const int CertificateHeaderMinLength = 46;

    /// <summary>The certificate's version, 4 for every App Ownership Certificate in a connect blob.</summary>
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

    /// <summary>The signed header of the certificate: as long as its own first field says.</summary>
    public byte[] CertificateHeader { get; init; } = [];

    /// <summary>The certificate signature: the 128 bytes that follow the header.</summary>
    public byte[] Signature { get; init; } = [];

    /// <summary>The complete blob as the client sent it.</summary>
    public byte[] Blob { get; init; } = [];

    /// <summary>
    /// Why a blob is refused, as far as the real client distinguishes: one that is not even laid
    /// out like a connect blob it answers quietly, and one whose certificate is at fault it also
    /// reports to an engine that handed the blob over without asking for a SteamID.
    /// </summary>
    public enum Rejection
    {
        /// <summary>Not refused.</summary>
        None,

        /// <summary>The length fields do not add up: there is no certificate to judge.</summary>
        Layout,

        /// <summary>There is a certificate, and it is not one this server can accept.</summary>
        Certificate,
    }

    /// <summary>Zero-allocation parsed view over a connect blob for validation on the hot path.</summary>
    internal readonly ref struct View
    {
        public uint Version { get; init; }
        public ulong SteamID { get; init; }
        public ulong TokenSteamID { get; init; }
        public ulong TokenNonce { get; init; }
        public uint TokenTime { get; init; }
        public uint AppId { get; init; }
        public uint TimeIssued { get; init; }
        public uint TimeExpires { get; init; }
        public ReadOnlySpan<byte> Token { get; init; }
        public ReadOnlySpan<byte> CertificateHeader { get; init; }
        public ReadOnlySpan<byte> Signature { get; init; }
    }

    public static bool TryParse(ReadOnlySpan<byte> blob, out LegacyTicket ticket, out string error)
        => TryParse(blob, out ticket, out error, out _);

    public static bool TryParse(ReadOnlySpan<byte> blob, out LegacyTicket ticket, out string error, out Rejection rejection)
    {
        if (!TryParseView(blob, out View view, out error, out rejection))
        {
            ticket = null!;
            return false;
        }

        ticket = new LegacyTicket
        {
            Version = view.Version,
            SteamID = view.SteamID,
            TokenNonce = view.TokenNonce,
            TokenSteamID = view.TokenSteamID,
            TokenTime = view.TokenTime,
            AppId = view.AppId,
            TimeIssued = view.TimeIssued,
            TimeExpires = view.TimeExpires,
            Token = view.Token.ToArray(),
            CertificateHeader = view.CertificateHeader.ToArray(),
            Signature = view.Signature.ToArray(),
            Blob = blob.ToArray(),
        };
        return true;
    }

    public static bool TryParseView(ReadOnlySpan<byte> blob, out View view, out string error, out Rejection rejection)
    {
        view = default;
        rejection = Rejection.Layout;

        // The length fields in front of the token and of the certificate.
        const int BlobHeaderLength = 4 + TokenLength + 4;

        if (blob.Length < BlobHeaderLength || BinaryPrimitives.ReadUInt32LittleEndian(blob) != TokenLength)
        {
            error = "auth blob token length is not 20";
            return false;
        }

        // From here on there is a certificate, and anything wrong is wrong with it.

        // The certificate follows whole: anything shorter than a bare header with its signature is
        // not one, and longer than the rest of the blob it cannot be.
        rejection = Rejection.Certificate;
        uint certificateLength = BinaryPrimitives.ReadUInt32LittleEndian(blob[(BlobHeaderLength - 4)..]);
        int certificateMinLength = CertificateHeaderMinLength + SignatureLength;
        if (certificateLength < certificateMinLength || certificateLength > blob.Length - BlobHeaderLength)
        {
            error = $"auth blob declares a {certificateLength}-byte certificate after {blob.Length - BlobHeaderLength} bytes, expected {certificateMinLength} or more";
            return false;
        }

        ReadOnlySpan<byte> certificate = blob.Slice(BlobHeaderLength, (int)certificateLength);
        uint headerLength = BinaryPrimitives.ReadUInt32LittleEndian(certificate);
        if (headerLength < CertificateHeaderMinLength || headerLength > certificate.Length - SignatureLength)
        {
            error = $"auth blob certificate header length is {headerLength}, expected {CertificateHeaderMinLength} to {certificate.Length - SignatureLength}";
            return false;
        }

        ReadOnlySpan<byte> token = blob.Slice(4, TokenLength);
        ReadOnlySpan<byte> header = certificate[..(int)headerLength];

        // The signature covers the version, so a signed header of another version is a
        // certificate of another kind: its fields are not the ones read below.
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (version != 4)
        {
            error = $"auth blob certificate is version {version}, only 4 is known";
            return false;
        }

        view = new View
        {
            Version = version,
            SteamID = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]),
            TokenNonce = BinaryPrimitives.ReadUInt64LittleEndian(token),
            TokenSteamID = BinaryPrimitives.ReadUInt64LittleEndian(token[8..]),
            TokenTime = BinaryPrimitives.ReadUInt32LittleEndian(token[16..]),
            AppId = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]),
            TimeIssued = BinaryPrimitives.ReadUInt32LittleEndian(header[32..]),
            TimeExpires = BinaryPrimitives.ReadUInt32LittleEndian(header[36..]),
            Token = token,
            CertificateHeader = header,
            Signature = certificate.Slice(header.Length, SignatureLength),
        };

        error = string.Empty;
        rejection = Rejection.None;
        return true;
    }
}
