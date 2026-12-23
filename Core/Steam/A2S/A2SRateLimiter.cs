using System.Security.Cryptography;

namespace TinySteamClient.Steam.A2S;

/// <summary>
/// Fixed-memory, zero-allocation per-IPv4 rate limiter for A2S server browser queries.
/// Uses a 2-way set-associative table with a per-process random hash salt so spoofed random-IP
/// floods cannot grow memory or cause hash collisions. Loopback (127.0.0.0/8) bypasses limiting.
/// </summary>
internal sealed class A2SRateLimiter
{
    private const int DefaultSets = 1024;
    private const int Ways = 2;

    private struct Slot
    {
        public uint Ip;
        public long LastAllowedAt;
        public bool Occupied;
    }

    private readonly Lock _gate = new();
    private readonly Slot[] _slots;
    private readonly int _setMask;
    private readonly uint _salt;

    public A2SRateLimiter(int sets = DefaultSets)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sets, 1);
        int powerOfTwo = 1;
        while (powerOfTwo < sets && powerOfTwo <= (1 << 16))
        {
            powerOfTwo <<= 1;
        }

        _slots = new Slot[powerOfTwo * Ways];
        _setMask = powerOfTwo - 1;
        _salt = (uint)RandomNumberGenerator.GetInt32(int.MinValue, int.MaxValue);
    }

    /// <summary>
    /// Returns true if <paramref name="ip"/> is permitted to send a query at <paramref name="nowMilliseconds"/>
    /// given <paramref name="minIntervalMilliseconds"/>; returns false when rate-limited.
    /// </summary>
    public bool Allow(uint ip, long nowMilliseconds, int minIntervalMilliseconds)
    {
        if (minIntervalMilliseconds <= 0 || (ip >> 24) == 127)
        {
            return true;
        }

        int baseIndex = (int)(Mix(ip ^ _salt) & (uint)_setMask) * Ways;
        lock (_gate)
        {
            int victimIndex = baseIndex;
            long oldestAt = long.MaxValue;

            for (int i = 0; i < Ways; i++)
            {
                ref Slot slot = ref _slots[baseIndex + i];
                if (slot.Occupied && slot.Ip == ip)
                {
                    long elapsed = nowMilliseconds - slot.LastAllowedAt;
                    if (elapsed >= 0 && elapsed < minIntervalMilliseconds)
                    {
                        return false;
                    }

                    slot.LastAllowedAt = nowMilliseconds;
                    return true;
                }

                if (!slot.Occupied)
                {
                    victimIndex = baseIndex + i;
                    oldestAt = long.MinValue;
                }
                else if (slot.LastAllowedAt < oldestAt)
                {
                    victimIndex = baseIndex + i;
                    oldestAt = slot.LastAllowedAt;
                }
            }

            ref Slot target = ref _slots[victimIndex];
            target.Ip = ip;
            target.LastAllowedAt = nowMilliseconds;
            target.Occupied = true;
            return true;
        }
    }

    private static uint Mix(uint value)
    {
        value ^= value >> 16;
        value *= 0x7FEB352Du;
        value ^= value >> 15;
        value *= 0x846CA68Bu;
        value ^= value >> 16;
        return value;
    }
}
