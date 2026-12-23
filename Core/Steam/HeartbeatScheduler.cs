using System.Security.Cryptography;

namespace TinySteamClient.Steam;

/// <summary>
/// Tracks when a game server heartbeat is due and maintains the description revision counter,
/// matching the real client's periodic and 10-second burst-settle schedule.
/// Not thread-safe on its own; callers synchronize access.
/// </summary>
internal sealed class HeartbeatScheduler
{
    /// <summary>How long after the first change of the description a heartbeat reports it.</summary>
    private const int StatusSettleMilliseconds = 10_000;

    /// <summary>The heartbeat interval until the engine sets another: the one the real client starts with.</summary>
    public const int DefaultIntervalSeconds = 300;

    private int _intervalSeconds = DefaultIntervalSeconds;
    private long _lastHeartbeatAt;
    private bool _announcedOnMasterServer;
    private long _statusDirtySince = -1;
    private uint _revision = (uint)RandomNumberGenerator.GetInt32(1 << 24) + 2;

    public uint Revision => _revision;

    /// <summary>Starts a change burst if one is not already active, bumping <see cref="Revision"/> once.</summary>
    public void MarkDirty(long nowMilliseconds)
    {
        if (_statusDirtySince < 0)
        {
            _revision++;
            _statusDirtySince = nowMilliseconds;
        }
    }

    /// <summary>Sets the periodic interval in seconds; negative values restore <see cref="DefaultIntervalSeconds"/>.</summary>
    public void SetInterval(int seconds)
    {
        _intervalSeconds = seconds >= 0 ? seconds : DefaultIntervalSeconds;
    }

    /// <summary>Backdates the last heartbeat so the next due check fires immediately.</summary>
    public void Force(long nowMilliseconds)
    {
        _lastHeartbeatAt = nowMilliseconds - (_intervalSeconds * 1000L);
    }

    /// <summary>
    /// Updates scheduling state when advertising turns off and returns whether the server had been
    /// announced and therefore needs an AMGameServerRemove notification.
    /// </summary>
    public bool OnAdvertisingStopped()
    {
        bool remove = _announcedOnMasterServer;
        _lastHeartbeatAt = 0;
        _announcedOnMasterServer = false;
        return remove;
    }

    /// <summary>
    /// Returns true when a heartbeat should be sent now, advancing the schedule and marking the
    /// server as announced on the master server list.
    /// </summary>
    public bool TakeDue(long nowMilliseconds, bool advertiseActive, bool loggedOn, bool hasServerName)
    {
        if (!advertiseActive || !loggedOn || !hasServerName)
        {
            return false;
        }

        long sinceLast = nowMilliseconds - _lastHeartbeatAt;
        if (sinceLast < 0)
        {
            // The clock went backwards. Start counting from now rather than send at once.
            _lastHeartbeatAt = nowMilliseconds;
            return false;
        }

        bool due = sinceLast >= _intervalSeconds * 1000L
            || (_statusDirtySince >= 0 && nowMilliseconds - _statusDirtySince >= StatusSettleMilliseconds);
        if (!due)
        {
            return false;
        }

        _lastHeartbeatAt = nowMilliseconds;
        _announcedOnMasterServer = true;
        _statusDirtySince = -1;
        return true;
    }
}
