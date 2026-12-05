using TinySteamClient.Native;

namespace TinySteamClient.Steam;

/// <summary>
/// ISteamUtils (SteamUtils011) as far as a game server goes: the SDK shim reads the AppID while
/// initialising, the engine may ask for the country of its public IP and the UI language.
/// </summary>
internal static class Utils
{
    /// <summary>k_EUniversePublic</summary>
    public const int ConnectedUniverse = 1;

    private static readonly nint s_english = NativeText.Intern("english");
    private static readonly long s_loadedAt = Environment.TickCount64;
    private static string s_ipCountry = string.Empty;

    /// <summary>Country of the public IP as reported at logon; empty until then.</summary>
    public static string IpCountryCode
    {
        set => Volatile.Write(ref s_ipCountry, value ?? string.Empty);
    }

    public static uint SecondsSinceAppActive => (uint)((Environment.TickCount64 - s_loadedAt) / 1000);

    public static uint SecondsSinceComputerActive => (uint)(Environment.TickCount64 / 1000);

    public static uint ServerRealTime => unchecked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>A NUL-terminated pointer that stays valid for the life of the core.</summary>
    public static nint IpCountry => NativeText.Intern(Volatile.Read(ref s_ipCountry));

    public static uint AppId => AppIdentity.Current;

    /// <summary>English: the server runs without a Steam client to ask for a language.</summary>
    public static nint SteamUILanguage => s_english;
}
