using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SteamKit2;
using TinySteamClient.Steam;
using TinySteamClient.Steam.Network;

namespace TinySteamClient.Tests;

/// <summary>
/// The connect blob flow, as steamclient64.dll runs it: what makes a blob refused and who is told
/// of it, what goes to Steam for a user that connected, and what the engine hears about the user.
/// The certificates are signed with a key of this file's own, put in place of Valve's for the
/// duration: the check of the signature itself is CertificateVerifierTests'.
/// </summary>
internal static class ConnectTests
{
    private const ulong Player = 0x0110000100000001;
    private const uint AppId = 480;
    private const uint Client = 0x0A000001;

    /// <summary>With a key of its own standing in for Valve's, for the body's duration.</summary>
    private static void WithSignedBlobs(Action<RSA, BigInteger, BigInteger> body)
    {
        using RSA rsa = RSA.Create(1024);
        RSAParameters key = rsa.ExportParameters(includePrivateParameters: false);
        BigInteger modulus = new(key.Modulus, isUnsigned: true, isBigEndian: true);
        BigInteger exponent = new(key.Exponent, isUnsigned: true, isBigEndian: true);

        CertificateVerifier.Check = (data, signature, out reason) =>
        {
            BigInteger keyModulus = modulus, keyExponent = exponent;
            return CertificateVerifier.Verify(data, signature, keyModulus, 128, keyExponent, out reason);
        };
        try
        {
            body(rsa, modulus, exponent);
        }
        finally
        {
            CertificateVerifier.Check = null;
        }
    }

    /// <summary>
    /// A blob a refused one is told from a certificate: the real client reports the latter to an
    /// engine that handed it over without a SteamID to check, and reports nothing to one that
    /// asked, or about a blob that is not even laid out like one.
    /// </summary>
    public static void Refusal()
    {
        WithSignedBlobs((rsa, _, _) =>
        {
            SessionTests.WithSession(session =>
            {
                SteamBackend backend = new(session, AppId);
                session.UseBackend(backend);
                byte[] unsigned = Blob(rsa, Player, AppId, Utils.ServerRealTime + 3600, 1, sign: false);
                byte[] replayed = Blob(rsa, Player, AppId, Utils.ServerRealTime + 3600, 2);

                // A certificate that does not verify: quietly to an engine that asked for a SteamID.
                Check.False(session.SendUserConnectAndAuthenticate(Client, unsigned, out ulong steamId, steamIdWanted: true), "a blob with an unsigned certificate");
                Check.Equal(0ul, steamId, "no SteamID for a refused blob");
                Check.True(Next(session) == null, "and nothing told to an engine that asked for the SteamID");

                // The same to an engine that did not ask: GSClientDeny_t, NotLoggedOn, no SteamID to name.
                Check.False(session.SendUserConnectAndAuthenticate(Client, unsigned, out _, steamIdWanted: false), "refused again");
                (int id, byte[] payload)? callback = Next(session);
                Check.True(callback != null, "the engine is told");
                Check.Equal(202, callback!.Value.id, "GSClientDeny_t");
                (ulong denied, int reason, string text) = Deny(callback.Value.payload);
                Check.Equal(0ul, denied, "with no SteamID");
                Check.Equal((int)EDenyReason.NotLoggedOn, reason, "and NotLoggedOn for the reason");
                Check.Equal(string.Empty, text, "and no text");

                // Another app's certificate: a certificate at fault, told the same way.
                Check.False(session.SendUserConnectAndAuthenticate(Client, Blob(rsa, Player, 70, Utils.ServerRealTime + 3600, 3), out _, steamIdWanted: false), "a certificate for another app");
                Check.Equal(202, Next(session)!.Value.id, "the engine is told");

                // A token spent once: refused, and told, the second time.
                Check.True(session.SendUserConnectAndAuthenticate(Client, replayed, out steamId, steamIdWanted: false), "a token's first use");
                Check.Equal(Player, steamId, "the certificate's SteamID");
                Check.True(Next(session) == null, "nothing to tell about a user that was let in");
                Check.False(session.SendUserConnectAndAuthenticate(Client, replayed, out steamId, steamIdWanted: false), "the same token again");
                Check.Equal(0ul, steamId, "no SteamID for a refused blob");
                Check.Equal(202, Next(session)!.Value.id, "a spent token is told of");

                // A blob that is not laid out like one is refused without a word, whoever asked.
                Check.False(session.SendUserConnectAndAuthenticate(Client, new byte[27], out _, steamIdWanted: false), "shorter than a token");
                Check.False(session.SendUserConnectAndAuthenticate(Client, new byte[202], out _, steamIdWanted: false), "an empty blob");
                byte[] tokenOf21 = (byte[])replayed.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(tokenOf21, 21);
                Check.False(session.SendUserConnectAndAuthenticate(Client, tokenOf21, out _, steamIdWanted: false), "a token of 21 bytes");
                byte[] certificateTooShort = (byte[])replayed.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(certificateTooShort.AsSpan(24), 173);
                Check.False(session.SendUserConnectAndAuthenticate(Client, certificateTooShort, out _, steamIdWanted: false), "a certificate shorter than a header and a signature");
                Check.Equal(202, Next(session)!.Value.id, "a certificate that is not one is a certificate at fault");
                Check.True(Next(session) == null, "and the rest is not told");
                backend.Shutdown();
            });
        });
    }

    /// <summary>
    /// A user that gets in: what goes to Steam for it, and what the engine hears about it - an
    /// approval is GSClientApprove_t and nothing else, a silence of five minutes is
    /// SteamValidationStalled, a denial is GSClientDeny_t and the end of the user's record.
    /// </summary>
    public static void Verdicts()
    {
        WithSignedBlobs((rsa, _, _) =>
        {
            SessionTests.WithSession(session =>
            {
                SteamBackend backend = new(session, AppId);
                session.UseBackend(backend);
                try
                {
                    long now = 1_700_000_000_000L;
                    session.Clock = () => now;
                    uint expires = Utils.ServerRealTime + 3600;
                    byte[] second = Blob(rsa, Player + 1, AppId, expires, 2);

                    // Let in: GSUserPlaying is the pump's to send.
                    Check.True(session.SendUserConnectAndAuthenticate(Client, Blob(rsa, Player, AppId, expires, 1), out ulong steamId, steamIdWanted: true), "a user connects");
                    Check.Equal(Player, steamId, "the certificate's SteamID");
                    Check.Equal(1, backend.PendingWork, "GSUserPlaying is queued");

                    // The user is in the GSPlayerList of the next logon, with its address and token.
                    (ulong SteamId, uint Ip, byte[] Token)[] users = session.CaptureConnectedUsers();
                    Check.Equal(1, users.Length, "one user connected by a connect blob");
                    Check.Equal(Player, users[0].SteamId, "by SteamID");
                    Check.Equal(Client, users[0].Ip, "with the address it connected from");
                    Check.Equal(20, users[0].Token.Length, "and its token");

                    // Approved: GSClientApprove_t, and no ValidateAuthTicketResponse_t - the user
                    // did not come in through BeginAuthSession.
                    session.OnClientApproved(Player, Player);
                    (int id, byte[] payload)? callback = Next(session);
                    Check.Equal(201, callback!.Value.id, "GSClientApprove_t");
                    Check.Bytes([.. BitConverter.GetBytes(Player), .. BitConverter.GetBytes(Player)], callback.Value.payload, "the user and the owner");
                    Check.True(Next(session) == null, "and nothing else");

                    // An approved user is never stalled, however long the clock runs on.
                    now += 10 * GameServerSession.LegacyVerdictMilliseconds;
                    session.ReportStalledVerdicts();
                    Check.True(Next(session) == null, "no stall report for an approved user");

                    // A user Steam says nothing about: told of after five minutes, once, with the
                    // record staying until the engine lets the user go.
                    Check.True(session.SendUserConnectAndAuthenticate(Client + 1, second, out steamId, steamIdWanted: true), "a second user connects");
                    now = 1_700_000_000_000L + (10 * GameServerSession.LegacyVerdictMilliseconds);
                    session.ReportStalledVerdicts();
                    now += GameServerSession.LegacyVerdictMilliseconds;
                    session.ReportStalledVerdicts();
                    Check.True(Next(session) == null, "nothing before the five minutes are up");
                    now++;
                    session.ReportStalledVerdicts();
                    callback = Next(session);
                    Check.Equal(202, callback!.Value.id, "GSClientDeny_t");
                    (ulong stalled, int reason, string text) = Deny(callback.Value.payload);
                    Check.Equal(Player + 1, stalled, "the second user");
                    Check.Equal((int)EDenyReason.SteamValidationStalled, reason, "SteamValidationStalled");
                    Check.Equal(string.Empty, text, "with no text");
                    session.ReportStalledVerdicts();
                    now += GameServerSession.LegacyVerdictMilliseconds;
                    session.ReportStalledVerdicts();
                    Check.True(Next(session) == null, "and once only");
                    Check.Equal(2, session.CaptureHeartbeat().Players.Length, "the user is still playing as far as the record goes");

                    // Steam denies: GSClientDeny_t with what Steam says, and the record goes.
                    session.OnClientDenied(Player + 1, EDenyReason.Cheater, "banned by VAC");
                    callback = Next(session);
                    Check.Equal(202, callback!.Value.id, "GSClientDeny_t");
                    (ulong denied, int why, string message) = Deny(callback.Value.payload);
                    Check.Equal(Player + 1, denied, "the second user");
                    Check.Equal((int)EDenyReason.Cheater, why, "with Steam's reason");
                    Check.Equal("banned by VAC", message, "and Steam's text");
                    Check.Equal(1, session.CaptureHeartbeat().Players.Length, "and the record is gone");

                    // Leaving: GSDisconnectNotice for a user that came in with a connect blob,
                    // nothing for a bot.
                    int queued = backend.PendingWork;
                    session.SendUserDisconnect(Player);
                    Check.Equal(queued + 1, backend.PendingWork, "the user's GSDisconnectNotice");
                    ulong bot = session.CreateUnauthenticatedUserConnection();
                    session.SendUserDisconnect(bot);
                    Check.Equal(queued + 1, backend.PendingWork, "nothing goes to Steam for a bot");

                    // EndAuthSession on a bot is a disconnect.
                    bot = session.CreateUnauthenticatedUserConnection();
                    session.EndAuthSession(bot);
                    Check.Equal(0, session.CaptureHeartbeat().Players.Length, "and that is how a bot leaves");
                    Check.Equal(queued + 1, backend.PendingWork, "with nothing for Steam either");
                }
                finally
                {
                    backend.Shutdown();
                }
            });
        });
    }

    /// <summary>
    /// The verdict of a BeginAuthSession ticket: ValidateAuthTicketResponse_t, with the owner,
    /// once Steam's state for the ticket is past its pending ones. After an initial OK, subsequent
    /// mid-session revocations (VACBanned, AuthTicketCanceled, disconnect) still reach the engine
    /// until EndAuthSession; a terminal non-OK verdict closes further reports.
    /// </summary>
    public static void TicketVerdicts()
    {
        SessionTests.WithSession(session =>
        {
            // A backend that is never started: the ticket is queued for the pump, and Steam's
            // answer is the test's to give.
            SteamBackend backend = new(session, AppId);
            session.UseBackend(backend);
            long now = 1_700_000_000_000L;
            backend.BeginAttempt();
            backend.OnConnected(now);
            backend.OnLoggedOn(now, EResult.OK, 1ul << 56, 0x0A000001, "DE");
            Check.Equal(101, Next(session)!.Value.id, "SteamServersConnected_t");
            Check.Equal(0, session.BeginAuthSession([1, 2, 3], Player), "BeginAuthSession");

            // Steam's first word about a ticket is that it has it: not a verdict yet.
            session.OnTicketVerdict(Player, EAuthSessionResponse.OK, state: 1, 0);
            session.OnTicketVerdict(Player, EAuthSessionResponse.OK, state: 2, 0);
            Check.True(Next(session) == null, "nothing is reported while the session is pending");

            const ulong Owner = 0x0110000100000009;
            // Initial OK verdict keeps the session subscribed so mid-session revocations arrive.
            session.OnTicketVerdict(Player, EAuthSessionResponse.OK, state: 3, Owner);
            (int id, byte[] payload)? callback = Next(session);
            Check.Equal(143, callback!.Value.id, "ValidateAuthTicketResponse_t (OK)");
            Check.Bytes(
                [.. BitConverter.GetBytes(Player), .. BitConverter.GetBytes((int)EAuthSessionResponse.OK), .. BitConverter.GetBytes(Owner)],
                callback.Value.payload,
                "initial OK verdict carries user, OK, and owner");

            // Mid-session revocation arrives while the session is open, and closes further verdicts.
            session.OnTicketVerdict(Player, EAuthSessionResponse.VACBanned, state: 3, Owner);
            callback = Next(session);
            Check.Equal(143, callback!.Value.id, "ValidateAuthTicketResponse_t (revocation)");
            Check.Bytes(
                [.. BitConverter.GetBytes(Player), .. BitConverter.GetBytes((int)EAuthSessionResponse.VACBanned), .. BitConverter.GetBytes(Owner)],
                callback.Value.payload,
                "mid-session VACBanned revocation reaches the engine");

            session.OnTicketVerdict(Player, EAuthSessionResponse.OK, state: 4, Owner);
            Check.True(Next(session) == null, "and a terminal non-OK verdict closes further reports");

            // ClientAuthList is a full snapshot of active tickets: adding player 2 keeps player 1,
            // continuous joins do not starve the 1s batch timer, and EndAuthSession removes tickets.
            backend.QueueAuthTicket(Player + 10, [10, 11], AppId, now);
            long scheduledAt = backend.AuthListDueAt;
            Check.Equal(now + 1000, scheduledAt, "first ticket schedules ClientAuthList 1s out");
            backend.QueueAuthTicket(Player + 11, [12, 13], AppId, now + 500);
            Check.Equal(scheduledAt, backend.AuthListDueAt, "subsequent tickets do not push back the batch deadline");

            SteamKit2.Internal.CMsgClientAuthList firstList = backend.BuildAuthList();
            Check.Equal(0u, firstList.tokens_left, "tokens_left is 0 for game servers");
            Check.Equal(2, firstList.tickets.Count, "first snapshot has both active tickets");
            Check.Equal((uint)session.Pipe, firstList.tickets[0].h_steam_pipe, "ticket carries the session pipe");

            // A third player arriving after the first snapshot keeps the existing two in the next snapshot.
            backend.QueueAuthTicket(Player + 12, [14, 15], AppId, now + 2000);
            SteamKit2.Internal.CMsgClientAuthList secondList = backend.BuildAuthList();
            Check.Equal(3, secondList.tickets.Count, "subsequent snapshot preserves earlier active tickets");

            // Cancelling a ticket removes it from the active snapshot and schedules an update.
            backend.CancelAuthTicket(Player + 10, now + 2500);
            SteamKit2.Internal.CMsgClientAuthList thirdList = backend.BuildAuthList();
            Check.Equal(2, thirdList.tickets.Count, "cancelled ticket is removed from snapshot");
            Check.True(thirdList.tickets.All(t => t.steamid != Player + 10), "removed player no longer listed");

            // Disconnecting drops active tickets and notifies waiting subscribers.
            Check.Equal(0, session.BeginAuthSession([4, 5, 6], Player + 1), "BeginAuthSession before disconnect");
            backend.QueueAuthTicket(Player + 1, [4, 5, 6], AppId, now + 2600);
            backend.OnDisconnected(now + 2700, userInitiated: false);
            List<(int id, byte[] payload)> afterDisconnect = [];
            while (Next(session) is (int cbId, byte[] cbData))
            {
                afterDisconnect.Add((cbId, cbData));
            }

            Check.True(
                afterDisconnect.Any(cb => cb.id == 143
                    && BinaryPrimitives.ReadUInt64LittleEndian(cb.payload) == Player + 1
                    && BinaryPrimitives.ReadInt32LittleEndian(cb.payload.AsSpan(8)) == (int)EAuthSessionResponse.UserNotConnectedToSteam),
                "disconnect notifies active BeginAuthSession ticket with UserNotConnectedToSteam");
            Check.Equal(0, backend.BuildAuthList().tickets.Count, "disconnect clears active tickets");

            // Queueing a ticket after disconnect notifies immediately rather than stranding it.
            session.OnLogOnSucceeded(1ul << 56, 0x0A000001, "DE");
            _ = Next(session);
            Check.Equal(0, session.BeginAuthSession([7, 8, 9], Player + 2), "BeginAuthSession");
            backend.QueueAuthTicket(Player + 2, [7, 8, 9], AppId, now + 2800);
            callback = Next(session);
            Check.Equal(143, callback!.Value.id, "offline QueueAuthTicket drops immediately");
            Check.Bytes(
                [.. BitConverter.GetBytes(Player + 2), .. BitConverter.GetBytes((int)EAuthSessionResponse.UserNotConnectedToSteam), .. new byte[8]],
                callback.Value.payload,
                "UserNotConnectedToSteam, no owner");
            backend.Shutdown();
        });
    }

    /// <summary>
    /// A connect blob as a client sends it: the 20-byte token, then the certificate with its
    /// signature - made with the test's key, or not made at all.
    /// </summary>
    private static byte[] Blob(RSA rsa, ulong steamId, uint appId, uint expires, ulong nonce, bool sign = true)
    {
        const int HeaderLength = 46;
        byte[] blob = new byte[4 + LegacyTicket.TokenLength + 4 + HeaderLength + LegacyTicket.SignatureLength];
        BinaryPrimitives.WriteUInt32LittleEndian(blob, LegacyTicket.TokenLength);
        BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(4), nonce);
        BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(12), steamId);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20), Utils.ServerRealTime);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24), HeaderLength + LegacyTicket.SignatureLength);

        Span<byte> header = blob.AsSpan(28, HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header, HeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 4);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], steamId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], appId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], 0x0A000002);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], 0xC0A80105);
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], Utils.ServerRealTime);
        BinaryPrimitives.WriteUInt32LittleEndian(header[36..], expires);

        if (sign)
        {
            rsa.SignData(header, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1).CopyTo(blob.AsSpan(28 + HeaderLength));
        }

        return blob;
    }

    /// <summary>
    /// An engine that named the server private, 0x20 of its flags, is not told of a user Steam
    /// denies - a LAN server hears nothing of it - while the user's record goes all the same. The
    /// five-minute report is told either way: the real client's ten-second check does not look.
    /// </summary>
    public static void Private()
    {
        WithSignedBlobs((rsa, _, _) =>
        {
            SessionTests.WithSession(session =>
            {
                const uint Private = 0x20;
                long now = 1_700_000_000_000L;
                session.Clock = () => now;
                uint expires = Utils.ServerRealTime + 3600;

                Check.True(session.Init(Client, 27015, 27005, Private, AppId, "1.0"), "a private server");
                SteamBackend backend = new(session, AppId);
                session.UseBackend(backend);
                try
                {
                    Check.True(session.SendUserConnectAndAuthenticate(Client, Blob(rsa, Player, AppId, expires, 1), out _, steamIdWanted: true), "a user connects");

                    // Steam denies: nothing for the engine, and the record goes.
                    session.OnClientDenied(Player, EDenyReason.Cheater, "banned by VAC");
                    Check.True(Next(session) == null, "the engine is not told");
                    Check.Equal(0, session.CaptureHeartbeat().Players.Length, "but the record goes");

                    // A user Steam says nothing about: the five-minute report is told here too.
                    Check.True(session.SendUserConnectAndAuthenticate(Client, Blob(rsa, Player + 1, AppId, expires, 2), out _, steamIdWanted: true), "a second user connects");
                    now += GameServerSession.LegacyVerdictMilliseconds + 1;
                    session.ReportStalledVerdicts();
                    (int id, byte[] payload)? callback = Next(session);
                    Check.Equal(202, callback!.Value.id, "GSClientDeny_t");
                    (ulong stalled, int reason, string text) = Deny(callback.Value.payload);
                    Check.Equal(Player + 1, stalled, "the second user");
                    Check.Equal((int)EDenyReason.SteamValidationStalled, reason, "SteamValidationStalled");
                    Check.Equal(string.Empty, text, "with no text");

                    // Not private: told of a denial like any server.
                    Check.True(session.Init(Client, 27015, 27005, 0, AppId, "1.0"), "a public server");
                    Check.True(session.SendUserConnectAndAuthenticate(Client, Blob(rsa, Player + 2, AppId, expires, 3), out _, steamIdWanted: true), "a third user connects");
                    session.OnClientDenied(Player + 2, EDenyReason.Cheater, "banned by VAC");
                    callback = Next(session);
                    Check.Equal(202, callback!.Value.id, "GSClientDeny_t");
                    (ulong denied, int why, string message) = Deny(callback.Value.payload);
                    Check.Equal(Player + 2, denied, "the third user");
                    Check.Equal((int)EDenyReason.Cheater, why, "with Steam's reason");
                    Check.Equal("banned by VAC", message, "and Steam's text");
                    Check.Equal(1, session.CaptureHeartbeat().Players.Length, "only the stalled user's record is left");
                }
                finally
                {
                    backend.Shutdown();
                }
            });
        });
    }

    /// <summary>The next callback, or null; GSClientDeny_t read apart.</summary>
    internal static (int id, byte[] payload)? Next(GameServerSession session)
    {
        if (!session.Callbacks.TryGet(out int user, out int id, out nint payload, out int size))
        {
            return null;
        }

        Check.Equal(session.User, user, "the callback belongs to the engine's user");
        byte[] bytes = new byte[size];
        Marshal.Copy(payload, bytes, 0, size);
        session.Callbacks.Release();
        return (id, bytes);
    }

    private static (ulong SteamId, int Reason, string Text) Deny(byte[] payload)
    {
        ulong steamId = BinaryPrimitives.ReadUInt64LittleEndian(payload);
        int reason = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(8));
        int end = Array.IndexOf(payload, (byte)0, 12);
        return (steamId, reason, System.Text.Encoding.UTF8.GetString(payload, 12, end - 12));
    }
}
