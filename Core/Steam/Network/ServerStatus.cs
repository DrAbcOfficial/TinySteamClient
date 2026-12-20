namespace TinySteamClient.Steam.Network;

/// <summary>What the logon status tells Steam, captured under the session lock.</summary>
internal sealed record ServerStatus(
    uint AppId,
    ushort GamePort,
    /// <summary>The query port as the engine named it: the server's own, or the marker of a game socket the queries share.</summary>
    ushort QueryPort,
    ushort SpectatorPort,
    /// <summary>The flags the engine handed InitGameServer, as it handed them.</summary>
    uint EngineFlags,
    string GameDirectory,
    string Version,
    bool Dedicated,
    bool Passworded);

/// <summary>
/// What one heartbeat tells Steam: the description as the engine set it, captured under the
/// session lock. It is laid out as the real client fills CMsgGameServerData.
/// </summary>
internal sealed record HeartbeatStatus
{
    public uint Revision { get; init; }

    public ushort GamePort { get; init; }

    /// <summary>The query port as the engine named it: the server's own, or the marker of a game socket the queries share.</summary>
    public ushort QueryPort { get; init; }

    public ushort SpectatorPort { get; init; }

    public string ServerName { get; init; } = string.Empty;
    public string GameDescription { get; init; } = string.Empty;
    public string SpectatorServerName { get; init; } = string.Empty;
    public uint AppId { get; init; }
    public string GameDirectory { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Product { get; init; } = string.Empty;
    public string Region { get; init; } = string.Empty;

    /// <summary>Everyone playing: users and bots alike, by SteamID.</summary>
    public ulong[] Players { get; init; } = [];

    public int MaxPlayers { get; init; }
    public int BotCount { get; init; }
    public bool Passworded { get; init; }
    public bool Secure { get; init; }
    public bool Dedicated { get; init; }
    public string GameData { get; init; } = string.Empty;

    /// <summary>The game tags: the heartbeat's game_type.</summary>
    public string GameType { get; init; } = string.Empty;

    public string Map { get; init; } = string.Empty;
}
