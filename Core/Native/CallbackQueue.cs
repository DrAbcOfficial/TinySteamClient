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
internal sealed unsafe class CallbackQueue(int userHandle, int maxQueued = CallbackQueue.DefaultMaxQueuedCallbacks) : IDisposable
{
    /// <summary>Upper bound on queued callbacks so a stalled consumer cannot exhaust native memory.</summary>
    public const int DefaultMaxQueuedCallbacks = 4096;

    private readonly record struct Entry(int User, int Id, nint Payload, int Size);

    /// <summary>Guards <see cref="_queue"/>, <see cref="_last"/> and <see cref="_closed"/>, which
    /// together are the "one callback handed out at a time" protocol the shim relies on.</summary>
    private readonly Lock _gate = new();

    private readonly Queue<Entry> _queue = new();
    private Entry _last;
    private volatile bool _closed;

    ~CallbackQueue()
    {
        DisposeCore();
    }

    /// <summary>Queues a copy of <paramref name="payload"/>, which may live on the caller's stack.</summary>
    public void Post(CallbackId id, ReadOnlySpan<byte> payload)
    {
        if (_closed)
        {
            return;
        }

        nint memory = (nint)NativeMemory.AllocZeroed((nuint)Math.Max(payload.Length, 1));
        payload.CopyTo(new Span<byte>((void*)memory, payload.Length));
        Enqueue(id, memory, payload.Length);
    }

    /// <summary>Queues a callback without a payload (SteamServersConnected_t).</summary>
    public void PostEmpty(CallbackId id)
    {
        if (_closed)
        {
            return;
        }

        // The empty struct is still one byte wide.
        nint memory = (nint)NativeMemory.AllocZeroed(1);
        Enqueue(id, memory, 1);
    }

    private void Enqueue(CallbackId id, nint memory, int size)
    {
        lock (_gate)
        {
            if (_closed || _queue.Count >= maxQueued)
            {
                NativeMemory.Free((void*)memory);
                return;
            }

            _queue.Enqueue(new Entry(userHandle, (int)id, memory, size));
        }
    }

    /// <summary>Whether a payload handed out by <see cref="TryGet"/> is still awaiting <see cref="Release"/>.</summary>
    public bool HasPendingRelease
    {
        get
        {
            lock (_gate)
            {
                return _last.Payload != 0;
            }
        }
    }

    public bool TryGet(out int user, out int id, out nint payload, out int size)
    {
        lock (_gate)
        {
            // The previous callback has to be released before the next one is fetched.
            if (_closed || _last.Payload != 0 || !_queue.TryDequeue(out Entry entry))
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
    /// Releases the last handed-out payload (if any) and reports whether this queue is already
    /// closed with nothing left to free.
    /// </summary>
    public bool ReleaseAndCheckClosed()
    {
        lock (_gate)
        {
            if (_last.Payload != 0)
            {
                NativeMemory.Free((void*)_last.Payload);
                _last = default;
            }

            return _closed;
        }
    }

    /// <summary>
    /// Drops everything that was queued but never delivered, e.g. after a logoff. The callback the
    /// shim was handed last stays: its payload is valid until the matching FreeLastCallback, which
    /// Runtime keeps reachable by pipe after the session is gone.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            DrainLocked();
        }
    }

    /// <summary>
    /// Closes the queue to any further posts and frees everything still queued, while leaving the
    /// last handed-out payload valid until the matching FreeLastCallback or <see cref="Dispose"/>.
    /// </summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            DrainLocked();
        }
    }

    /// <summary>Closes the queue and frees every remaining payload, including any unreleased last callback.</summary>
    public void Dispose()
    {
        DisposeCore();
        GC.SuppressFinalize(this);
    }

    private void DisposeCore()
    {
        lock (_gate)
        {
            _closed = true;
            DrainLocked();
            if (_last.Payload != 0)
            {
                NativeMemory.Free((void*)_last.Payload);
                _last = default;
            }
        }
    }

    private void DrainLocked()
    {
        while (_queue.TryDequeue(out Entry entry))
        {
            NativeMemory.Free((void*)entry.Payload);
        }
    }
}
