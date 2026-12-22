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
    private static readonly TimeSpan s_memory = TimeSpan.FromMinutes(5);
    private static readonly Lock s_gate = new();
    private static readonly Dictionary<string, DateTime> s_badSince = new(StringComparer.OrdinalIgnoreCase);
    private static string? s_lastAttempt;

    public static string Describe(ServerRecord record) => $"{record.GetHost()}:{record.GetPort()}";

    /// <summary>The TCP-capable candidate that failed longest ago, preferring one other than the last attempt.</summary>
    public static ServerRecord? Pick(IReadOnlyCollection<ServerRecord> candidates)
    {
        DateTime now = DateTime.UtcNow;
        lock (s_gate)
        {
            ServerRecord? best = null;
            string? bestName = null;
            DateTime bestFailedAt = DateTime.MaxValue;
            foreach (ServerRecord candidate in candidates)
            {
                if ((candidate.ProtocolTypes & ProtocolTypes.Tcp) == 0)
                {
                    continue;
                }

                // Described once per candidate: this walks the whole list on every attempt, and the
                // name is needed for the lookup and for both comparisons.
                string name = Describe(candidate);
                DateTime failedAt = s_badSince.TryGetValue(name, out DateTime since) && now - since < s_memory ? since : DateTime.MinValue;
                if (best == null
                    || failedAt < bestFailedAt
                    || (failedAt == bestFailedAt && bestName == s_lastAttempt && name != s_lastAttempt))
                {
                    best = candidate;
                    bestName = name;
                    bestFailedAt = failedAt;
                }
            }

            s_lastAttempt = bestName;
            return best;
        }
    }

    public static void MarkBad(ServerRecord record)
    {
        lock (s_gate)
        {
            s_badSince[Describe(record)] = DateTime.UtcNow;
        }
    }

    public static void MarkGood(ServerRecord record)
    {
        lock (s_gate)
        {
            s_badSince.Remove(Describe(record));
        }
    }
}
