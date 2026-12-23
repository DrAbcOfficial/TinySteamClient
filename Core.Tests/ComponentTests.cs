using TinySteamClient.Steam;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Tests;

internal static class ComponentTests
{
    public static void Run()
    {
        // ReplayTokenCache: rejects replays within the window, expires old entries, enforces capacity cap.
        ReplayTokenCache tokens = new(lifetimeMilliseconds: 1000, maxEntries: 2);
        Check.False(tokens.TryMarkUsed(1, 100, nowMilliseconds: 1000), "first token accepted");
        Check.True(tokens.TryMarkUsed(1, 100, nowMilliseconds: 1500), "replayed token rejected");
        Check.False(tokens.TryMarkUsed(2, 100, nowMilliseconds: 1500), "second distinct token accepted");
        Check.False(tokens.TryMarkUsed(3, 100, nowMilliseconds: 1600), "third token evicts oldest at capacity");
        Check.False(tokens.TryMarkUsed(1, 100, nowMilliseconds: 1700), "evicted token can be re-inserted");
        Check.False(tokens.TryMarkUsed(3, 100, nowMilliseconds: 2700), "expired token cleared after lifetime");

        // HeartbeatScheduler: periodic interval, burst debounce, force without announcing, backwards clock.
        HeartbeatScheduler scheduler = new();
        long now = 1_000_000;
        uint initialRevision = scheduler.Revision;
        scheduler.MarkDirty(now);
        scheduler.MarkDirty(now + 100);
        Check.Equal(initialRevision + 1, scheduler.Revision, "burst increments revision once");
        scheduler.Force(now);
        Check.False(scheduler.OnAdvertisingStopped(), "force alone does not announce server");
        Check.True(scheduler.TakeDue(now, advertiseActive: true, loggedOn: true, hasServerName: true), "first heartbeat due");
        Check.True(scheduler.OnAdvertisingStopped(), "stop after heartbeat reports removal");
        Check.False(scheduler.OnAdvertisingStopped(), "second stop does not report removal");

        // A2SChallengeGuard: loopback bypasses, current and previous slices pass, sender-scoped, never 0xFFFFFFFF.
        A2SChallengeGuard guard = new(lifetimeMilliseconds: 15_000);
        Check.True(guard.Verify(0x7F000001, 27015, 0, nowMilliseconds: 30_000, out _), "loopback needs no challenge");
        Check.False(guard.Verify(0x0A000001, 27015, 0, nowMilliseconds: 30_000, out uint challenge), "remote without challenge rejected");
        Check.True(challenge != ServerQuery.NoChallenge, "issued challenge is never NoChallenge");
        Check.True(guard.Verify(0x0A000001, 27015, challenge, nowMilliseconds: 30_000, out _), "current slice accepted");
        Check.True(guard.Verify(0x0A000001, 27015, challenge, nowMilliseconds: 45_000, out _), "next slice still accepts previous challenge");
        Check.False(guard.Verify(0x0A000001, 27015, challenge, nowMilliseconds: 60_000, out _), "expired slice rejected");
        Check.False(guard.Verify(0x0A000002, 27015, challenge, nowMilliseconds: 30_000, out _), "challenge is bound to sender IP");

        // A2SRateLimiter: loopback exempt, per-IP spacing enforced, clock backwards tolerated, bounded table.
        A2SRateLimiter limiter = new(sets: 4);
        Check.True(limiter.Allow(0x7F000001, 1000, 200), "loopback first query allowed");
        Check.True(limiter.Allow(0x7F000001, 1001, 200), "loopback bypasses rate limit");
        Check.True(limiter.Allow(0x0A000001, 1000, 200), "remote first query allowed");
        Check.False(limiter.Allow(0x0A000001, 1100, 200), "remote query within interval blocked");
        Check.True(limiter.Allow(0x0A000002, 1100, 200), "different remote IP unaffected");
        Check.True(limiter.Allow(0x0A000001, 1200, 200), "remote query allowed once interval elapsed");
        Check.True(limiter.Allow(0x0A000001, 900, 200), "clock going backwards does not lock out sender");
        Check.True(limiter.Allow(0x0A000001, 901, 0), "zero interval disables rate limiting");
    }
}
