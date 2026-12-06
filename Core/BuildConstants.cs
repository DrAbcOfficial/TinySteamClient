namespace TinySteamClient;

/// <summary>
/// Constants fixed at build time: the protocol sizes and the hard bounds the core works within.
/// They never change with a deployment, so they are not environment variables: the root
/// CMakeLists.txt takes them as TINYSTEAM_* cache variables and generates the other half of this
/// class from BuildConstants.cs.in, which it names in TINYSTEAM_CONSTANTS_FILE. A build without
/// that file - dotnet build, the offline checks - compiles the values below.
/// </summary>
internal static partial class BuildConstants
{
#if !TINYSTEAM_BUILD_CONSTANTS
    /// <summary>Largest server-browser reply sent in one datagram; rules beyond that continue in further packets.</summary>
    public const int A2SMaxDatagram = 1200;

    /// <summary>Longest string of an A2S_INFO reply, in bytes.</summary>
    public const int A2SMaxStringBytes = 128;

    /// <summary>How many server-browser replies may wait for the engine; a flood beyond that is dropped.</summary>
    public const int A2SMaxQueuedPackets = 256;

    /// <summary>How long an A2S challenge stays valid, in seconds.</summary>
    public const int A2SChallengeSeconds = 30;

    /// <summary>Largest blob the engine may hand over in a single call: a connect blob or a server browser query.</summary>
    public const int MaxBlobBytes = 1024;

    /// <summary>Largest ticket handed to BeginAuthSession.</summary>
    public const int MaxTicketBytes = 4096;

    /// <summary>How long a game connect token is remembered after it was used once, in minutes.</summary>
    public const int TokenMemoryMinutes = 30;

    /// <summary>How many used game connect tokens are remembered.</summary>
    public const int MaxRememberedTokens = 4096;
#endif
}
