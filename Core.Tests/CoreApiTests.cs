using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TinySteamClient.Steam;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Tests;

internal static unsafe class CoreApiTests
{
    // The exports cannot be called like methods: they are entry points for native callers, and
    // are reached through their function pointers here, the way the wrapper reaches them.
    private static readonly delegate* unmanaged<uint> s_abiVersion = &CoreApi.GetAbiVersion;
    private static readonly delegate* unmanaged<nint, void> s_log = &CoreApi.Log;
    private static readonly delegate* unmanaged<int, int, int> s_hasGameServer = &CoreApi.HasGameServer;
    private static readonly delegate* unmanaged<int> s_loggedOn = &CoreApi.BLoggedOn;
    private static readonly delegate* unmanaged<int> s_secure = &CoreApi.BSecure;
    private static readonly delegate* unmanaged<ulong> s_steamId = &CoreApi.GetSteamID;
    private static readonly delegate* unmanaged<CoreApi.IPAddress*, void> s_getPublicIp = &CoreApi.GetPublicIP;
    private static readonly delegate* unmanaged<nint, int, ulong, int> s_beginAuthSession = &CoreApi.BeginAuthSession;
    private static readonly delegate* unmanaged<nint, int, uint, ushort, int> s_handleIncomingPacket = &CoreApi.HandleIncomingPacket;
    private static readonly delegate* unmanaged<nint, int, uint*, ushort*, int> s_getNextOutgoingPacket = &CoreApi.GetNextOutgoingPacket;

    /// <summary>The structs that cross the C ABI have to be the size the native side allocates.</summary>
    public static void Layout()
    {
        // tinysteam.h TinySteamIPAddress: 16 bytes of address, then the type. With the default
        // packing the two 8-byte members would round this up to 24 and write past the caller's 20.
        Check.Equal(20, Unsafe.SizeOf<CoreApi.IPAddress>(), "sizeof(IPAddress)");
        Check.Equal(0, Marshal.OffsetOf<CoreApi.IPAddress>(nameof(CoreApi.IPAddress.IPv4)).ToInt32(), "IPAddress.IPv4");
        Check.Equal(0, Marshal.OffsetOf<CoreApi.IPAddress>(nameof(CoreApi.IPAddress.Low)).ToInt32(), "IPAddress.Low");
        Check.Equal(8, Marshal.OffsetOf<CoreApi.IPAddress>(nameof(CoreApi.IPAddress.High)).ToInt32(), "IPAddress.High");
        Check.Equal(16, Marshal.OffsetOf<CoreApi.IPAddress>(nameof(CoreApi.IPAddress.Type)).ToInt32(), "IPAddress.Type");

        // tinysteam.h TinySteamCallbackMsg { int32_t; int32_t; void*; int32_t }.
        Check.Equal(IntPtr.Size == 8 ? 24 : 16, Unsafe.SizeOf<CoreApi.CallbackMessage>(), "sizeof(CallbackMessage)");
        Check.Equal(8, Marshal.OffsetOf<CoreApi.CallbackMessage>(nameof(CoreApi.CallbackMessage.Payload)).ToInt32(), "CallbackMessage.Payload");
        Check.Equal(IntPtr.Size == 8 ? 16 : 12, Marshal.OffsetOf<CoreApi.CallbackMessage>(nameof(CoreApi.CallbackMessage.Size)).ToInt32(), "CallbackMessage.Size");
    }

    /// <summary>The server browser path through the exports, with the session the core hands out.</summary>
    public static void Exports()
    {
        Check.Equal(3u, s_abiVersion(), "ABI version");
        s_log(0);

        // Exports answer neutrally without an active session and tolerate null pointers.
        Check.Equal(0, s_hasGameServer(Runtime.HSteamPipe, Runtime.HSteamUser), "HasGameServer without session");
        Check.Equal(0, s_loggedOn(), "BLoggedOn without session");
        Check.Equal(0, s_secure(), "BSecure without session");
        Check.Equal(0ul, s_steamId(), "GetSteamID without session");
        Check.Equal(1, s_beginAuthSession(0, 0, 0), "BeginAuthSession rejects null ticket");
        s_getPublicIp(null);
        CoreApi.IPAddress addr = new() { IPv4 = 0x12345678, Type = 99 };
        s_getPublicIp(&addr);
        Check.Equal(0u, addr.IPv4, "GetPublicIP zeroes address without session");
        Check.Equal(0, addr.Type, "GetPublicIP zeroes type without session");

        SessionTests.WithSession(session =>
        {
            // Nothing is answered for a server without a name.
            session.SetServerName("Tiny");
            byte[] query = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. ServerQuery.InfoRequest, 0];
            byte[] reply = new byte[2048];
            // From loopback: the real client's dispatcher asks the others for a challenge first.
            const uint Sender = 0x7F000001;
            const ushort SenderPort = 27015;

            fixed (byte* p = query)
            fixed (byte* r = reply)
            {
                Check.Equal(1, s_handleIncomingPacket((nint)p, query.Length, Sender, SenderPort), "HandleIncomingPacket");

                uint ip = 0;
                ushort port = 0;
                int length = s_getNextOutgoingPacket((nint)r, reply.Length, &ip, &port);
                Check.True(length > 5 && reply[4] == (byte)'I', "the reply is S2A_INFO");
                Check.Equal(Sender, ip, "the reply goes to the sender");
                Check.Equal(SenderPort, port, "the reply port is the sender's");

                // Nothing left, and a buffer too small for the reply drops it instead of cutting it.
                Check.Equal(0, s_getNextOutgoingPacket((nint)r, reply.Length, &ip, &port), "empty queue");
                Check.Equal(1, s_handleIncomingPacket((nint)p, query.Length, Sender, SenderPort), "second query");
                Check.Equal(0, s_getNextOutgoingPacket((nint)r, 4, &ip, &port), "a reply that does not fit");
                Check.Equal(0, s_getNextOutgoingPacket((nint)r, reply.Length, &ip, &port), "the dropped reply is gone");
            }

            Check.Equal(0, s_handleIncomingPacket(0, 10, 1, 1), "null data");
            Check.Equal(0, s_handleIncomingPacket(0, 0, 1, 1), "no data");
            Check.Equal(0, s_handleIncomingPacket(0, GameServerSession.MaxBlobBytes + 1, 1, 1), "oversized data");
        });
    }
}
