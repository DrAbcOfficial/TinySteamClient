using SteamKit2;
using SteamKit2.Discovery;

namespace TinySteamClient.Steam.Network;

/// <summary>
/// Remembers, for the life of the process, which CM endpoints an attempt failed on. SteamKit only
/// does that per SteamClient and only for transport errors, so every retry and every new session
/// would otherwise start on the same server - and wait out the same timeout again.
/// </summary>
internal static class ServerMemory
{
    private readonly record struct EndpointKey(string Host, int Port) : IEquatable<EndpointKey>
    {
        public bool Equals(EndpointKey other) => Port == other.Port && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Host), Port);
    }

    private static readonly TimeSpan s_memory = TimeSpan.FromMinutes(5);
    private static readonly Lock s_gate = new();
    private static readonly Dictionary<EndpointKey, DateTime> s_badSince = [];
    private static EndpointKey? s_lastAttempt;

    public static string Describe(ServerRecord record) => $"{record.GetHost()}:{record.GetPort()}";

    private static EndpointKey KeyOf(ServerRecord record) => new(record.GetHost(), record.GetPort());

    /// <summary>
    /// Picks the best supported CM endpoint: prefers endpoints that failed longest ago (never-failed
    /// first), prefers TCP over WebSocket among equally healthy candidates, and avoids repeating the
    /// last attempt when another equally ranked candidate exists.
    /// </summary>
    public static ServerRecord? Pick(IReadOnlyCollection<ServerRecord> candidates, ProtocolTypes allowed = CmServerList.SupportedProtocols)
    {
        DateTime now = DateTime.UtcNow;
        lock (s_gate)
        {
            PruneExpiredLocked(now);

            ServerRecord? best = null;
            EndpointKey bestKey = default;
            DateTime bestFailedAt = DateTime.MaxValue;
            int bestProtocolRank = int.MaxValue;
            foreach (ServerRecord candidate in candidates)
            {
                ProtocolTypes matched = candidate.ProtocolTypes & allowed;
                if (matched == 0)
                {
                    continue;
                }

                // Prefer TCP (rank 0) over WebSocket (rank 1) when failure timestamps tie.
                int protocolRank = (matched & ProtocolTypes.Tcp) != 0 ? 0 : 1;
                EndpointKey key = KeyOf(candidate);
                DateTime failedAt = s_badSince.TryGetValue(key, out DateTime since) ? since : DateTime.MinValue;
                bool better = best == null
                    || failedAt < bestFailedAt
                    || (failedAt == bestFailedAt && protocolRank < bestProtocolRank)
                    || (failedAt == bestFailedAt && protocolRank == bestProtocolRank && s_lastAttempt == bestKey && s_lastAttempt != key);
                if (better)
                {
                    best = candidate;
                    bestKey = key;
                    bestFailedAt = failedAt;
                    bestProtocolRank = protocolRank;
                }
            }

            s_lastAttempt = best != null ? bestKey : null;
            return best;
        }
    }

    public static void MarkBad(ServerRecord record)
    {
        lock (s_gate)
        {
            s_badSince[KeyOf(record)] = DateTime.UtcNow;
        }
    }

    public static void MarkGood(ServerRecord record)
    {
        lock (s_gate)
        {
            s_badSince.Remove(KeyOf(record));
        }
    }

    private static void PruneExpiredLocked(DateTime now)
    {
        if (s_badSince.Count == 0)
        {
            return;
        }

        List<EndpointKey>? expired = null;
        foreach (KeyValuePair<EndpointKey, DateTime> entry in s_badSince)
        {
            if (now - entry.Value >= s_memory)
            {
                expired ??= [];
                expired.Add(entry.Key);
            }
        }

        if (expired != null)
        {
            foreach (EndpointKey key in expired)
            {
                s_badSince.Remove(key);
            }
        }
    }
}
