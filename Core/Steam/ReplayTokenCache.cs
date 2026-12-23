namespace TinySteamClient.Steam;

/// <summary>
/// Bounded, time-windowed cache of spent game connect tokens to reject replay attempts.
/// Not thread-safe on its own; callers synchronize access.
/// </summary>
internal sealed class ReplayTokenCache(int lifetimeMilliseconds, int maxEntries)
{
    private readonly HashSet<(ulong Nonce, ulong SteamId)> _tokens = [];
    private readonly Queue<((ulong Nonce, ulong SteamId) Token, long UsedAt)> _order = new();

    /// <summary>
    /// Returns true if <paramref name="nonce"/> for <paramref name="steamId"/> is already recorded
    /// within the active window; otherwise records it and returns false.
    /// </summary>
    public bool TryMarkUsed(ulong nonce, ulong steamId, long nowMilliseconds)
    {
        long cutoff = nowMilliseconds - lifetimeMilliseconds;
        while (_order.TryPeek(out ((ulong Nonce, ulong SteamId) Token, long UsedAt) oldest) && oldest.UsedAt < cutoff)
        {
            _tokens.Remove(_order.Dequeue().Token);
        }

        (ulong, ulong) key = (nonce, steamId);
        if (_tokens.Contains(key))
        {
            return true;
        }

        while (_order.Count >= maxEntries)
        {
            _tokens.Remove(_order.Dequeue().Token);
        }

        _tokens.Add(key);
        _order.Enqueue((key, nowMilliseconds));
        return false;
    }
}
