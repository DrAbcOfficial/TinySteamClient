using System.Runtime.InteropServices;
using TinySteamClient.Native;
using TinySteamClient.Steam;

namespace TinySteamClient;

/// <summary>
/// The C ABI of the core, function for function as declared in include/tinysteam.h. Only integers,
/// pointers and caller-allocated structs cross the boundary; the C++ wrapper (native/) owns the C++
/// interface objects. An exception leaving an export has no handler above it and would end the host
/// process, so every export goes through a Safe helper that logs and answers neutrally instead.
/// </summary>
internal static unsafe class CoreApi
{
    /// <summary>Must equal TINYSTEAM_ABI_VERSION in tinysteam.h.</summary>
    private const uint AbiVersion = 3;

    // EBeginAuthSessionResult; SteamKit has no enum for it.
    private const int EBeginAuthSessionResultInvalidTicket = 1;

    /// <summary>tinysteam.h TinySteamCallbackMsg.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CallbackMessage
    {
        public int User;
        public int Id;
        public nint Payload;
        public int Size;
    }

    /// <summary>
    /// tinysteam.h TinySteamIPAddress: IPv4 in the first four bytes (host order) or 16-byte IPv6,
    /// followed by the address type (20 bytes total, matching the native union layout).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    public struct IPAddress
    {
        [FieldOffset(0)]
        public uint IPv4;

        [FieldOffset(0)]
        public ulong Low;

        [FieldOffset(8)]
        public ulong High;

        [FieldOffset(16)]
        public int Type;
    }

    // ---------------------------------------------------------------------------------------
    // ABI and session
    // ---------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_AbiVersion")]
    public static uint GetAbiVersion() => AbiVersion;

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Log")]
    public static void Log(nint message)
    {
        try
        {
            string? text = NativeText.Read(message);
            if (text != null)
            {
                Runtime.Log(text);
            }
        }
        catch (Exception)
        {
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_CreateLocalUser")]
    public static int CreateLocalUser(int* outPipe, int accountType)
    {
        try
        {
            int user = Runtime.CreateLocalUser(out int pipe, accountType);
            if (outPipe != null)
            {
                *outPipe = pipe;
            }

            return user;
        }
        catch (Exception e)
        {
            return Failed("CreateLocalUser", e, 0);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_ReleaseUser")]
    public static void ReleaseUser(int pipe, int user)
    {
        try
        {
            Runtime.ReleaseUser(pipe, user);
        }
        catch (Exception e)
        {
            Failed("ReleaseUser", e, 0);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_HasGameServer")]
    public static int HasGameServer(int pipe, int user)
    {
        return SafeValue("HasGameServer", 0, (pipe, user), static state => Runtime.HasGameServer(state.pipe, state.user) ? 1 : 0);
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_BGetCallback")]
    public static int BGetCallback(int pipe, CallbackMessage* message)
    {
        if (message == null)
        {
            return 0;
        }

        try
        {
            GameServerSession? session = Runtime.GameServer;
            if (session == null || pipe != Runtime.HSteamPipe
                || !session.Callbacks.TryGet(out int user, out int id, out nint payload, out int size))
            {
                return 0;
            }

            message->User = user;
            message->Id = id;
            message->Payload = payload;
            message->Size = size;
            return 1;
        }
        catch (Exception e)
        {
            return Failed("Steam_BGetCallback", e, 0);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_FreeLastCallback")]
    public static void FreeLastCallback(int pipe)
    {
        try
        {
            // A session that was released between BGetCallback and this call still owns the payload
            // the shim was handed: the queue of the latest session stays reachable for it.
            CallbackQueue? callbacks = Runtime.GameServer?.Callbacks ?? Runtime.LastCallbacks;
            if (callbacks != null && pipe == Runtime.HSteamPipe)
            {
                callbacks.Release();
            }
        }
        catch (Exception e)
        {
            Failed("Steam_FreeLastCallback", e, 0);
        }
    }

    // ---------------------------------------------------------------------------------------
    // ISteamGameServer
    // ---------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_InitGameServer")]
    public static int InitGameServer(uint ip, ushort port, ushort query, uint flags, uint app, nint versionString)
    {
        return Safe(
            "InitGameServer",
            0,
            (ip, port, query, flags, app, versionString),
            static (s, state) => s.InitGameServer(state.ip, state.port, state.query, state.flags, state.app, NativeText.Read(state.versionString)) ? 1 : 0);
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetProduct")]
    public static void SetProduct(nint value) => Safe("SetProduct", value, static (s, v) => s.SetProduct(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetGameDescription")]
    public static void SetGameDescription(nint value) => Safe("SetGameDescription", value, static (s, v) => s.SetGameDescription(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetModDir")]
    public static void SetModDir(nint value) => Safe("SetModDir", value, static (s, v) => s.SetModDir(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetDedicatedServer")]
    public static void SetDedicatedServer(int value) => Safe("SetDedicatedServer", value, static (s, v) => s.SetDedicatedServer(v != 0));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_LogOn")]
    public static void LogOn(nint token) => Safe("LogOn", token, static (s, t) => s.LogOn(NativeText.Read(t)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_LogOnAnonymous")]
    public static void LogOnAnonymous() => Safe("LogOnAnonymous", static s => s.LogOn(null));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_LogOff")]
    public static void LogOff() => Safe("LogOff", static s => s.LogOff());

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_BLoggedOn")]
    public static int BLoggedOn() => Safe("BLoggedOn", 0, static s => s.LoggedOn ? 1 : 0);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_BSecure")]
    public static int BSecure() => Safe("BSecure", 0, static s => s.Secure ? 1 : 0);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_GetSteamID")]
    public static ulong GetSteamID() => Safe("GetSteamID", 0ul, static s => s.SteamId);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_WasRestartRequested")]
    public static int WasRestartRequested() => Safe("WasRestartRequested", 0, static s => s.RestartRequested ? 1 : 0);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetMaxPlayerCount")]
    public static void SetMaxPlayerCount(int count) => Safe("SetMaxPlayerCount", count, static (s, c) => s.SetMaxPlayerCount(c));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetBotPlayerCount")]
    public static void SetBotPlayerCount(int count) => Safe("SetBotPlayerCount", count, static (s, c) => s.SetBotPlayerCount(c));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetServerName")]
    public static void SetServerName(nint value) => Safe("SetServerName", value, static (s, v) => s.SetServerName(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetMapName")]
    public static void SetMapName(nint value) => Safe("SetMapName", value, static (s, v) => s.SetMapName(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetPasswordProtected")]
    public static void SetPasswordProtected(int value) => Safe("SetPasswordProtected", value, static (s, v) => s.SetPasswordProtected(v != 0));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetSpectatorPort")]
    public static void SetSpectatorPort(ushort port) => Safe("SetSpectatorPort", port, static (s, p) => s.SetSpectatorPort(p));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetSpectatorServerName")]
    public static void SetSpectatorServerName(nint value) => Safe("SetSpectatorServerName", value, static (s, v) => s.SetSpectatorServerName(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_ClearAllKeyValues")]
    public static void ClearAllKeyValues() => Safe("ClearAllKeyValues", static s => s.ClearAllKeyValues());

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetKeyValue")]
    public static void SetKeyValue(nint key, nint value) => Safe("SetKeyValue", (key, value), static (s, kv) => s.SetKeyValue(NativeText.Read(kv.key), NativeText.Read(kv.value)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetGameTags")]
    public static void SetGameTags(nint value) => Safe("SetGameTags", value, static (s, v) => s.SetGameTags(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetGameData")]
    public static void SetGameData(nint value) => Safe("SetGameData", value, static (s, v) => s.SetGameData(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetRegion")]
    public static void SetRegion(nint value) => Safe("SetRegion", value, static (s, v) => s.SetRegion(NativeText.Read(v)));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetAdvertiseServerActive")]
    public static void SetAdvertiseServerActive(int value) => Safe("SetAdvertiseServerActive", value, static (s, v) => s.SetAdvertiseServerActive(v != 0));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_BeginAuthSession")]
    public static int BeginAuthSession(nint ticket, int ticketSize, ulong steamId)
    {
        if (ticket == 0 || ticketSize <= 0 || ticketSize > GameServerSession.MaxTicketBytes)
        {
            return EBeginAuthSessionResultInvalidTicket;
        }

        try
        {
            GameServerSession? session = Runtime.GameServer;
            return session != null
                ? session.BeginAuthSession(new ReadOnlySpan<byte>((void*)ticket, ticketSize), steamId)
                : EBeginAuthSessionResultInvalidTicket;
        }
        catch (Exception e)
        {
            return Failed("BeginAuthSession", e, EBeginAuthSessionResultInvalidTicket);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_EndAuthSession")]
    public static void EndAuthSession(ulong steamId) => Safe("EndAuthSession", steamId, static (s, id) => s.EndAuthSession(id));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_RequestUserGroupStatus")]
    public static int RequestUserGroupStatus(ulong user, ulong group)
    {
        return Safe("RequestUserGroupStatus", 0, (user, group), static (s, ids) => s.RequestUserGroupStatus(ids.user, ids.group) ? 1 : 0);
    }

    /// <summary>Fills the address struct; k_ESteamIPTypeIPv4 == 0, so an unset address is all zero.</summary>
    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_GetPublicIP")]
    public static void GetPublicIP(IPAddress* address)
    {
        if (address == null)
        {
            return;
        }

        *address = default;
        address->IPv4 = Safe("GetPublicIP", 0u, static s => s.PublicIP);
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_HandleIncomingPacket")]
    public static int HandleIncomingPacket(nint data, int size, uint srcIp, ushort srcPort)
    {
        if (data == 0 || size <= 0 || size > GameServerSession.MaxBlobBytes)
        {
            return 0;
        }

        try
        {
            GameServerSession? session = Runtime.GameServer;
            return session != null && session.HandleIncomingPacket(new ReadOnlySpan<byte>((void*)data, size), srcIp, srcPort) ? 1 : 0;
        }
        catch (Exception e)
        {
            return Failed("HandleIncomingPacket", e, 0);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_GetNextOutgoingPacket")]
    public static int GetNextOutgoingPacket(nint buffer, int capacity, uint* netAdr, ushort* port)
    {
        if (buffer == 0 || capacity <= 0)
        {
            return 0;
        }

        try
        {
            GameServerSession? session = Runtime.GameServer;
            if (session == null)
            {
                return 0;
            }

            int length = session.GetNextOutgoingPacket(new Span<byte>((void*)buffer, capacity), out uint ip, out ushort remotePort);
            if (netAdr != null)
            {
                *netAdr = ip;
            }

            if (port != null)
            {
                *port = remotePort;
            }

            return length;
        }
        catch (Exception e)
        {
            return Failed("GetNextOutgoingPacket", e, 0);
        }
    }

    /// <summary>
    /// steamIdUser may be null, as the engine's pSteamIDUser may be. The real client reports a
    /// blob it refuses to an engine that handed it over without a SteamID to fill in; an engine
    /// that asked for one gets 0 back and no report.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SendUserConnectAndAuthenticate")]
    public static int SendUserConnectAndAuthenticate(uint clientIp, nint blob, uint blobSize, ulong* steamIdUser)
    {
        if (steamIdUser != null)
        {
            *steamIdUser = 0;
        }

        if (blob == 0 || blobSize == 0 || blobSize > GameServerSession.MaxBlobBytes)
        {
            return 0;
        }

        try
        {
            GameServerSession? session = Runtime.GameServer;
            if (session == null
                || !session.SendUserConnectAndAuthenticate(clientIp, new ReadOnlySpan<byte>((void*)blob, (int)blobSize), out ulong steamId, steamIdUser != null))
            {
                return 0;
            }

            if (steamIdUser != null)
            {
                *steamIdUser = steamId;
            }

            return 1;
        }
        catch (Exception e)
        {
            return Failed("SendUserConnectAndAuthenticate", e, 0);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_CreateUnauthenticatedUserConnection")]
    public static ulong CreateUnauthenticatedUserConnection()
    {
        return Safe("CreateUnauthenticatedUserConnection", 0ul, static s => s.CreateUnauthenticatedUserConnection());
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SendUserDisconnect")]
    public static void SendUserDisconnect(ulong steamId) => Safe("SendUserDisconnect", steamId, static (s, id) => s.SendUserDisconnect(id));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_BUpdateUserData")]
    public static int BUpdateUserData(ulong steamId, nint name, uint score)
    {
        return Safe("BUpdateUserData", 0, (steamId, name, score), static (s, args) => s.UpdateUserData(args.steamId, NativeText.Read(args.name), args.score) ? 1 : 0);
    }

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_SetMasterServerHeartbeatInterval")]
    public static void SetMasterServerHeartbeatInterval(int seconds) => Safe("SetMasterServerHeartbeatInterval", seconds, static (s, sec) => s.SetMasterServerHeartbeatInterval(sec));

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_GS_ForceMasterServerHeartbeat")]
    public static void ForceMasterServerHeartbeat() => Safe("ForceMasterServerHeartbeat", static s => s.ForceMasterServerHeartbeat());

    // ---------------------------------------------------------------------------------------
    // ISteamUtils
    // ---------------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetSecondsSinceAppActive")]
    public static uint GetSecondsSinceAppActive() => SafeValue("GetSecondsSinceAppActive", 0u, static () => Utils.SecondsSinceAppActive);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetSecondsSinceComputerActive")]
    public static uint GetSecondsSinceComputerActive() => SafeValue("GetSecondsSinceComputerActive", 0u, static () => Utils.SecondsSinceComputerActive);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetConnectedUniverse")]
    public static int GetConnectedUniverse() => Utils.ConnectedUniverse;

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetServerRealTime")]
    public static uint GetServerRealTime() => SafeValue("GetServerRealTime", 0u, static () => Utils.ServerRealTime);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetIPCountry")]
    public static nint GetIPCountry() => SafeValue("GetIPCountry", 0, static () => Utils.IpCountry);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetCurrentBatteryPower")]
    public static byte GetCurrentBatteryPower() => 255;

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetAppID")]
    public static uint GetAppID() => SafeValue("GetAppID", 0u, static () => Utils.AppId);

    [UnmanagedCallersOnly(EntryPoint = "TinySteam_Utils_GetSteamUILanguage")]
    public static nint GetSteamUILanguage() => SafeValue("GetSteamUILanguage", 0, static () => Utils.SteamUILanguage);

    // ---------------------------------------------------------------------------------------
    // Guards: no exception may leave an export
    // ---------------------------------------------------------------------------------------

    /// <summary>Runs <paramref name="call"/> on the session, or answers <paramref name="neutral"/> when there is none.</summary>
    private static T Safe<T>(string name, T neutral, Func<GameServerSession, T> call)
    {
        try
        {
            GameServerSession? session = Runtime.GameServer;
            return session != null ? call(session) : neutral;
        }
        catch (Exception e)
        {
            return Failed(name, e, neutral);
        }
    }

    private static T Safe<TState, T>(string name, T neutral, TState state, Func<GameServerSession, TState, T> call)
    {
        try
        {
            GameServerSession? session = Runtime.GameServer;
            return session != null ? call(session, state) : neutral;
        }
        catch (Exception e)
        {
            return Failed(name, e, neutral);
        }
    }

    private static void Safe(string name, Action<GameServerSession> call)
    {
        try
        {
            GameServerSession? session = Runtime.GameServer;
            if (session != null)
            {
                call(session);
            }
        }
        catch (Exception e)
        {
            Failed(name, e, 0);
        }
    }

    private static void Safe<TState>(string name, TState state, Action<GameServerSession, TState> call)
    {
        try
        {
            GameServerSession? session = Runtime.GameServer;
            if (session != null)
            {
                call(session, state);
            }
        }
        catch (Exception e)
        {
            Failed(name, e, 0);
        }
    }

    private static T SafeValue<T>(string name, T neutral, Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception e)
        {
            return Failed(name, e, neutral);
        }
    }

    private static T SafeValue<TState, T>(string name, T neutral, TState state, Func<TState, T> call)
    {
        try
        {
            return call(state);
        }
        catch (Exception e)
        {
            return Failed(name, e, neutral);
        }
    }

    private static T Failed<T>(string name, Exception e, T neutral)
    {
        Runtime.Log($"{name} failed: {e}");
        return neutral;
    }
}
