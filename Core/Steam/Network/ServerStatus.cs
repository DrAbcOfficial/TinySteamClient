namespace TinySteamClient.Steam.Network;

/// <summary>One heartbeat's worth of server state, captured under the session lock.</summary>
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
