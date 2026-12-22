using System.Runtime.InteropServices;

namespace TinySteamClient.Native;

/// <summary>Callback ids as steam_api_internal.h declares them (k_iSteamUserCallbacks + n, k_iSteamGameServerCallbacks + n).
/// SteamKit has no enum for them.</summary>
internal enum CallbackId
{
    SteamServersConnected = 101,
    SteamServerConnectFailure = 102,
    SteamServersDisconnected = 103,
    GSPolicyResponse = 115,
    ValidateAuthTicketResponse = 143,
    GSClientApprove = 201,
    GSClientDeny = 202,
    GSClientKick = 203,
    GSClientGroupStatus = 208,
}

/// <summary>
/// Hands callbacks to the SDK shim the way Valve's client does: Steam_BGetCallback hands out a
/// pointer to a native copy of the payload, the shim dispatches it, and only then calls
/// Steam_FreeLastCallback.
/// </summary>
/// <remarks>
/// One consumer - the thread the shim pumps callbacks on - and several producers: the pump thread
/// and SteamKit's connection thread. <see cref="_gate"/> is what keeps those apart, and the critical
/// sections are a queue operation and a free. The payload is copied before the lock is taken.
/// </remarks>
internal sealed unsafe class CallbackQueue(int userHandle)
{
    private readonly record struct Entry(int User, int Id, nint Payload, int Size);

    /// <summary>Guards <see cref="_queue"/> and <see cref="_last"/>, which together are the
    /// "one callback handed out at a time" protocol the shim relies on.</summary>
    private readonly Lock _gate = new();

    private readonly Queue<Entry> _queue = new();
    private Entry _last;

    /// <summary>Queues a copy of <paramref name="payload"/>, which may live on the caller's stack.</summary>
    public void Post(CallbackId id, ReadOnlySpan<byte> payload)
    {
        nint memory = (nint)NativeMemory.AllocZeroed((nuint)Math.Max(payload.Length, 1));
        payload.CopyTo(new Span<byte>((void*)memory, payload.Length));
        lock (_gate)
        {
            _queue.Enqueue(new Entry(userHandle, (int)id, memory, payload.Length));
        }
    }

    /// <summary>Queues a callback without a payload (SteamServersConnected_t).</summary>
    public void PostEmpty(CallbackId id)
    {
        // The empty struct is still one byte wide.
        nint memory = (nint)NativeMemory.AllocZeroed(1);
        lock (_gate)
        {
            _queue.Enqueue(new Entry(userHandle, (int)id, memory, 1));
        }
    }

    public bool TryGet(out int user, out int id, out nint payload, out int size)
    {
        lock (_gate)
        {
            // The previous callback has to be released before the next one is fetched.
            if (_last.Payload != 0 || !_queue.TryDequeue(out Entry entry))
            {
                user = 0;
                id = 0;
                payload = 0;
                size = 0;
                return false;
            }

            _last = entry;
            user = entry.User;
            id = entry.Id;
            payload = entry.Payload;
            size = entry.Size;
            return true;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_last.Payload != 0)
            {
                NativeMemory.Free((void*)_last.Payload);
                _last = default;
            }
        }
    }

    /// <summary>
    /// Drops everything that was queued but never delivered, e.g. after a logoff. The callback the
    /// shim was handed last stays: its payload is valid until the matching FreeLastCallback, which
    /// Runtime.LastCallbacks lets reach this queue after the session is gone.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            while (_queue.TryDequeue(out Entry entry))
            {
                NativeMemory.Free((void*)entry.Payload);
            }
        }
    }
}
