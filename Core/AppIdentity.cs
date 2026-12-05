using System.Globalization;
using TinySteamClient.Steam;

namespace TinySteamClient;

/// <summary>
/// The AppID the shim asks for before InitGameServer(). Resolved the way the real client does:
/// steam_appid.txt in the working directory (the engine writes it from the game directory), then
/// the SteamAppId / SteamGameId environment. TINYSTEAM_APPID overrides both.
/// </summary>
internal static class AppIdentity
{
    private const string FileName = "steam_appid.txt";

    private static readonly object s_lock = new();
    private static uint s_current;
    private static volatile bool s_resolved;

    public static uint Current
    {
        get
        {
            if (!s_resolved)
            {
                Resolve();
            }

            return Volatile.Read(ref s_current);
        }
    }

    /// <summary>InitGameServer passes the AppID explicitly; that value is authoritative.</summary>
    public static void Set(uint appId)
    {
        if (appId != 0)
        {
            lock (s_lock)
            {
                Volatile.Write(ref s_current, appId);
                s_resolved = true;
            }
        }
    }

    private static void Resolve()
    {
        lock (s_lock)
        {
            if (s_resolved)
            {
                return;
            }

            uint appId = 0;
            if (!TryParse(Runtime.GetEnv("TINYSTEAM_APPID"), out appId)
                && !TryParse(ReadFile(), out appId)
                && !TryParse(Runtime.GetEnv("SteamAppId"), out appId)
                && !TryParse(Runtime.GetEnv("SteamGameId"), out appId, mask: 0xFFFFFF))
            {
                Runtime.Log("AppID: none of " + FileName + ", SteamAppId or SteamGameId is set");
            }

            Volatile.Write(ref s_current, appId);
            s_resolved = true;
        }
    }

    private static string? ReadFile()
    {
        try
        {
            string path = Path.Combine(Environment.CurrentDirectory, FileName);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e)
        {
            Runtime.Log("AppID: cannot read " + FileName + ": " + e.Message);
            return null;
        }
    }

    private static bool TryParse(string? text, out uint appId, uint mask = uint.MaxValue)
    {
        if (ulong.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value) && value != 0)
        {
            appId = (uint)(value & mask);
            return appId != 0;
        }

        appId = 0;
        return false;
    }
}
