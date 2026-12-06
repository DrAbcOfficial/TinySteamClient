namespace TinySteamClient.Steam.Network;

/// <summary>One heartbeat's worth of server state, captured under the session lock.</summary>
internal sealed record ServerStatus(
    uint AppId,
    ushort GamePort,
    ushort QueryPort,
    /// <summary>Host-order IPv4 the engine bound to; 0 lets Steam use the address it sees us connect from.</summary>
    uint Address,
    string GameDirectory,
    string Version,
    bool Dedicated,
    bool Passworded,
    bool SecureRequested,
    bool AdvertiseActive);
