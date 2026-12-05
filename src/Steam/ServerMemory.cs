using SteamKit2;
using SteamKit2.Discovery;

namespace TinySteamClient.Steam;

/// <summary>
/// Remembers, for the life of the process, which CM endpoints an attempt failed on. SteamKit only
/// does that per SteamClient and only for transport errors, so every retry and every new session
/// would otherwise start on the same server - and wait out the same timeout again.
/// </summary>
internal static class ServerMemory
{
    private static readonly TimeSpan Memory = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, DateTime> s_badSince = new(StringComparer.OrdinalIgnoreCase);
    private static string? s_lastAttempt;

    private static object Sync => s_badSince;

    public static string Describe(ServerRecord record) => $"{record.GetHost()}:{record.GetPort()}";

    /// <summary>The TCP-capable candidate that failed longest ago, preferring one other than the last attempt.</summary>
    public static ServerRecord? Pick(IReadOnlyCollection<ServerRecord> candidates)
    {
        DateTime now = DateTime.UtcNow;
        lock (Sync)
        {
            ServerRecord? best = null;
            DateTime bestFailedAt = DateTime.MaxValue;
            foreach (ServerRecord candidate in candidates)
            {
                if ((candidate.ProtocolTypes & ProtocolTypes.Tcp) == 0)
                {
                    continue;
                }

                DateTime failedAt = s_badSince.TryGetValue(Describe(candidate), out DateTime since) && now - since < Memory ? since : DateTime.MinValue;
                if (best == null
                    || failedAt < bestFailedAt
                    || (failedAt == bestFailedAt && Describe(best) == s_lastAttempt && Describe(candidate) != s_lastAttempt))
                {
                    best = candidate;
                    bestFailedAt = failedAt;
                }
            }

            s_lastAttempt = best != null ? Describe(best) : null;
            return best;
        }
    }

    public static void MarkBad(ServerRecord record)
    {
        lock (Sync)
        {
            s_badSince[Describe(record)] = DateTime.UtcNow;
        }
    }

    public static void MarkGood(ServerRecord record)
    {
        lock (Sync)
        {
            s_badSince.Remove(Describe(record));
        }
    }
}
