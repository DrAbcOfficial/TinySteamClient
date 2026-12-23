using SteamKit2;
using System.Buffers.Binary;
using TinySteamClient.Native;

namespace TinySteamClient.Steam;

/// <summary>Serializes Steamworks callback structs and enqueues them onto a <see cref="CallbackQueue"/>.</summary>
internal sealed class SteamCallbackEmitter(CallbackQueue queue)
{
    public void PostServersConnected() => queue.PostEmpty(CallbackId.SteamServersConnected);

    public void PostConnectFailure(EResult result, bool stillRetrying)
    {
        // SteamServerConnectFailure_t: EResult, then the byte and its padding.
        Span<byte> payload = stackalloc byte[8];
        PayloadWriter writer = new(payload);
        writer.Write((int)result);
        writer.Write(stillRetrying);
        queue.Post(CallbackId.SteamServerConnectFailure, writer.Finish());
    }

    public void PostServersDisconnected(EResult result)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, (int)result);
        queue.Post(CallbackId.SteamServersDisconnected, payload);
    }

    public void PostPolicyResponse(bool isSecure)
    {
        Span<byte> payload = [isSecure ? (byte)1 : (byte)0];
        queue.Post(CallbackId.GSPolicyResponse, payload);
    }

    public void PostClientApprove(ulong clientSteamId, ulong ownerSteamId)
    {
        Span<byte> payload = stackalloc byte[16];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write(ownerSteamId);
        queue.Post(CallbackId.GSClientApprove, writer.Finish());
    }

    public void PostClientDeny(ulong clientSteamId, EDenyReason reason, string text)
    {
        // GSClientDeny_t: SteamID, reason, then m_rgchOptionalText[128], which the engine logs.
        Span<byte> payload = stackalloc byte[144];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)reason);
        writer.WriteText(text, 128);
        queue.Post(CallbackId.GSClientDeny, writer.Finish());
    }

    public void PostClientKick(ulong clientSteamId, EDenyReason reason)
    {
        Span<byte> payload = stackalloc byte[12];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)reason);
        queue.Post(CallbackId.GSClientKick, writer.Finish());
    }

    public void PostValidateAuthTicket(ulong clientSteamId, EAuthSessionResponse response, ulong ownerSteamId)
    {
        Span<byte> payload = stackalloc byte[20];
        PayloadWriter writer = new(payload);
        writer.Write(clientSteamId);
        writer.Write((int)response);
        writer.Write(ownerSteamId);
        queue.Post(CallbackId.ValidateAuthTicketResponse, writer.Finish());
    }

    public void PostGroupStatus(ulong user, ulong group, bool member, bool officer)
    {
        Span<byte> payload = stackalloc byte[18];
        PayloadWriter writer = new(payload);
        writer.Write(user);
        writer.Write(group);
        writer.Write(member);
        writer.Write(officer);
        queue.Post(CallbackId.GSClientGroupStatus, writer.Finish(align4: false));
    }
}
