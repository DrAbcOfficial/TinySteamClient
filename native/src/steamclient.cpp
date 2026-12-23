// steamclient.cpp - the steamclient64.dll / steamclient.so that the Steamworks SDK shim loads.
//
// Two halves meet here. The Steamworks interface objects below are laid out by the compiler from
// the SDK's declarations (steamworks.h), so every C++ detail - vtable order, bool and enum returns,
// the hidden return pointers of CSteamID and SteamIPAddress_t - is handled exactly as Valve's own
// client handles it.
// All behaviour lives in TinySteamCore (TinySteamClient.csproj, .NET Native AOT), reached through
// the C ABI in tinysteam.h.

#include "tinysteam.h"

#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string_view>
#include <type_traits>

#include "steamworks.h"

#ifdef _WIN32
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace
{

// The (pipe, user) pair of the one game server session this module owns, packed into one 64-bit
// atomic so concurrent creates, lookups and releases never observe a torn pair.
std::atomic<uint64_t> g_session{0};

constexpr uint64_t PackSession(HSteamPipe pipe, HSteamUser user) noexcept
{
    return (static_cast<uint64_t>(static_cast<uint32_t>(pipe)) << 32)
        | static_cast<uint64_t>(static_cast<uint32_t>(user));
}

constexpr HSteamPipe SessionPipe(uint64_t packed) noexcept
{
    return static_cast<HSteamPipe>(static_cast<uint32_t>(packed >> 32));
}

constexpr HSteamUser SessionUser(uint64_t packed) noexcept
{
    return static_cast<HSteamUser>(static_cast<uint32_t>(packed & 0xFFFFFFFFU));
}

// The SDK's uint64 is unsigned long long with GCC, not the uint64_t of the C ABI. Setting the bits
// explicitly is the same on every compiler.
CSteamID SteamIDFrom(uint64_t value)
{
    CSteamID steamID;
    steamID.SetFromUint64(value);
    return steamID;
}

// True for the (user, pipe) pair of the one game server session this module handed out.
bool OwnsSession(HSteamUser user, HSteamPipe pipe)
{
    return user != 0 && pipe != 0
        && g_session.load(std::memory_order_acquire) == PackSession(pipe, user);
}

static_assert(std::endian::native == std::endian::little, "TinySteamClient requires a little-endian host");

// The struct the core fills in for a callback lines up with the one the shim gets.
static_assert(offsetof(TinySteamCallbackMsg, user) == offsetof(CallbackMsg_t, m_hSteamUser)
    && offsetof(TinySteamCallbackMsg, id) == offsetof(CallbackMsg_t, m_iCallback)
    && offsetof(TinySteamCallbackMsg, payload) == offsetof(CallbackMsg_t, m_pubParam)
    && offsetof(TinySteamCallbackMsg, size) == offsetof(CallbackMsg_t, m_cubParam),
    "TinySteamCallbackMsg must mirror CallbackMsg_t");

// ---------------------------------------------------------------------------------------
// Interface versions
// ---------------------------------------------------------------------------------------

// Valve's own client serves every version of these interfaces with a vtable of its own. Where the
// versions of a range differ only in how far their vtable reaches, a caller built against an older
// header reaches the same methods through the leading slots, and one object serves the range. Where
// a version reorders or changes methods, it gets an object with its own vtable (steamworks.h says
// which each has). The ranges below are what this module declares, and
// SteamMasterServerUpdater001 with them, which listed the servers of the versions before 011.
// Anything else is refused, and the request is logged.

// The number in a version string such as "SteamGameServer015", or -1 for anything else.
constexpr int InterfaceNumber(const char* version, std::string_view name) noexcept
{
    if (version == nullptr)
        return -1;

    const std::string_view view(version);
    if (view.size() != name.size() + 3 || !view.starts_with(name))
        return -1;

    const std::string_view digits = view.substr(name.size());
    if (digits[0] < '0' || digits[0] > '9' || digits[1] < '0' || digits[1] > '9'
        || digits[2] < '0' || digits[2] > '9')
        return -1;

    return ((digits[0] - '0') * 100) + ((digits[1] - '0') * 10) + (digits[2] - '0');
}

static_assert(InterfaceNumber("SteamClient023", "SteamClient") == 23);
static_assert(InterfaceNumber("SteamGameServer002", "SteamGameServer") == 2);
static_assert(InterfaceNumber("SteamClient23", "SteamClient") == -1);
static_assert(InterfaceNumber(nullptr, "SteamClient") == -1);

constexpr bool IsInterfaceVersion(const char* version, std::string_view name, int oldest, int newest) noexcept
{
    const int number = InterfaceNumber(version, name);
    return number >= oldest && number <= newest;
}

// One exact name, for the interfaces that exist in one version here.
constexpr bool IsVersion(const char* version, std::string_view name) noexcept
{
    return version != nullptr && std::string_view(version) == name;
}

constexpr bool IsSteamClientVersion(const char* version) noexcept { return IsInterfaceVersion(version, "SteamClient", 6, 23); }
constexpr bool IsGameServerVersion(const char* version) noexcept { return IsInterfaceVersion(version, "SteamGameServer", 2, 16); }
constexpr bool IsUtilsVersion(const char* version) noexcept { return IsInterfaceVersion(version, "SteamUtils", 1, 11); }
constexpr bool IsMasterServerUpdaterVersion(const char* version) noexcept
{
    return IsVersion(version, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION);
}

// What the shim asked for, and whether it was served.
void LogInterfaceRequest(const char* version, bool served)
{
    char line[160];
    (void)std::snprintf(line, sizeof line, "shim asks for \"%s\": %s", version != nullptr ? version : "(null)",
        served ? "served" : "not available");
    TinySteam_Log(line);
}

// ---------------------------------------------------------------------------------------
// SteamUtils
// ---------------------------------------------------------------------------------------

// The methods ISteamUtils and ISteamUtils010 share, written once: both declare them with the same
// signatures, so one set of overrides lands in each interface's slot for its method.
template<class Interface>
class CSteamUtilsMethods : public Interface
{
public:
    uint32 GetSecondsSinceAppActive() override { return TinySteam_Utils_GetSecondsSinceAppActive(); }
    uint32 GetSecondsSinceComputerActive() override { return TinySteam_Utils_GetSecondsSinceComputerActive(); }
    EUniverse GetConnectedUniverse() override { return static_cast<EUniverse>(TinySteam_Utils_GetConnectedUniverse()); }
    uint32 GetServerRealTime() override { return TinySteam_Utils_GetServerRealTime(); }
    const char* GetIPCountry() override { return TinySteam_Utils_GetIPCountry(); }

    bool GetImageSize(int, uint32*, uint32*)override { return false; }
    bool GetImageRGBA(int, uint8*, int)override { return false; }
    uint8 GetCurrentBatteryPower() override { return TinySteam_Utils_GetCurrentBatteryPower(); }
    uint32 GetAppID() override { return TinySteam_Utils_GetAppID(); }
    void SetOverlayNotificationPosition(ENotificationPosition)override {}

    // No call results are ever produced: every handle is an unknown, failed call.
    bool IsAPICallCompleted(SteamAPICall_t, bool* pbFailed) override
    {
        if (pbFailed)
            *pbFailed = true;
        return false;
    }
    ESteamAPICallFailure GetAPICallFailureReason(SteamAPICall_t) override
    {
        return k_ESteamAPICallFailureInvalidHandle;
    }
    bool GetAPICallResult(SteamAPICall_t, void*, int, int, bool* pbFailed) override
    {
        if (pbFailed)
            *pbFailed = true;
        return false;
    }
    void RunFrame() override {}
    uint32 GetIPCCallCount() override { return 0; }
    void SetWarningMessageHook(SteamAPIWarningMessageHook_t)override {}

    // Everything from here on belongs to a Steam client that runs beside the game.
    bool IsOverlayEnabled() override { return false; }
    bool BOverlayNeedsPresent() override { return false; }
    SteamAPICall_t CheckFileSignature(const char*)override { return k_uAPICallInvalid; }
    bool ShowGamepadTextInput(EGamepadTextInputMode, EGamepadTextInputLineMode, const char*, uint32, const char*)override { return false; }
    uint32 GetEnteredGamepadTextLength() override { return 0; }
    bool GetEnteredGamepadTextInput(char*, uint32)override { return false; }
    const char* GetSteamUILanguage() override { return TinySteam_Utils_GetSteamUILanguage(); }
    bool IsSteamRunningInVR() override { return false; }
    void SetOverlayNotificationInset(int, int)override {}
    bool IsSteamInBigPictureMode() override { return false; }
    void StartVRDashboard() override {}
    bool IsVRHeadsetStreamingEnabled() override { return false; }
    void SetVRHeadsetStreamingEnabled(bool)override {}
    bool IsSteamChinaLauncher() override { return false; }
    bool InitFilterText(uint32)override { return true; }
    int FilterText(ETextFilteringContext, CSteamID, const char* pchInputMessage, char* pchOutFilteredText, uint32 nByteSizeOutFilteredText) override
    {
        // Nothing filters here: pass the text through untouched, NUL-terminated.
        if (pchOutFilteredText == nullptr || nByteSizeOutFilteredText == 0)
            return 0;

        size_t length = pchInputMessage ? strlen(pchInputMessage) : 0;
        if (length >= nByteSizeOutFilteredText)
            length = nByteSizeOutFilteredText - 1;
        if (length > 0)
            std::memmove(pchOutFilteredText, pchInputMessage, length);
        pchOutFilteredText[length] = '\0';
        return 0;
    }
    ESteamIPv6ConnectivityState GetIPv6ConnectivityState(ESteamIPv6ConnectivityProtocol) override
    {
        return k_ESteamIPv6ConnectivityState_Unknown;
    }
    bool ShowFloatingGamepadTextInput(EFloatingGamepadTextInputMode, int, int, int, int)override { return false; }
    void SetGameLauncherMode(bool)override {}
    bool DismissFloatingGamepadTextInput() override { return false; }
    bool DismissGamepadTextInput() override { return false; }
    ESteamHardwareType IsRunningOnSteamHardware() override { return k_ESteamHardwareTypeNone; }
    ESteamHardwareDefaultConfig GetSteamHardwareDefaultConfig() override { return static_cast<ESteamHardwareDefaultConfig>(0); }
};

// SteamUtils011: the methods above, and IsRunningUnderProton at the end.
class CSteamUtils final : public CSteamUtilsMethods<ISteamUtils>
{
public:
    bool IsRunningUnderProton() override { return false; }
};

// SteamUtils001 to 010: the same methods one slot on, around GetCSERIPPort and the slot 011
// dropped. What a dedicated server asks of the interface - GetAppID above all - is thereby where
// the header it was built against has it.
class CSteamUtils010 final : public CSteamUtilsMethods<ISteamUtils010>
{
public:
    // No CSER server to name.
    bool GetCSERIPPort(uint32* unIP, uint16* usPort) override
    {
        if (unIP)
            *unIP = 0;
        if (usPort)
            *usPort = 0;
        return false;
    }
    bool RemovedIn011() override { return false; }
};

// ---------------------------------------------------------------------------------------
// SteamGameServer
// ---------------------------------------------------------------------------------------

// Servers do not hand out session tickets through this module.
HAuthTicket NoAuthSessionTicket(uint32* pcbTicket)
{
    if (pcbTicket)
        *pcbTicket = 0;
    return k_HAuthTicketInvalid;
}

// The public address Steam told the core.
SteamIPAddress_t PublicIP()
{
    static_assert(sizeof(SteamIPAddress_t) == sizeof(TinySteamIPAddress), "TinySteamIPAddress must mirror SteamIPAddress_t");
    static_assert(offsetof(SteamIPAddress_t, m_eType) == offsetof(TinySteamIPAddress, type), "TinySteamIPAddress must mirror SteamIPAddress_t");

    SteamIPAddress_t address{};
    TinySteam_GS_GetPublicIP(reinterpret_cast<TinySteamIPAddress*>(&address));
    return address;
}

// What SteamGameServer011 to 016 declare alike, written once: every version's class declares these
// methods with one signature, so one set of overrides serves each - instantiated for one of the
// interfaces, every override lands in that interface's slot for its method.
template<class Interface>
class CSteamGameServerMethods : public Interface
{
public:
    bool InitGameServer(uint32 unIP, uint16 usGamePort, uint16 usQueryPort, uint32 unFlags, AppId_t nGameAppId, const char* pchVersionString) override
    {
        return TinySteam_GS_InitGameServer(unIP, usGamePort, usQueryPort, unFlags, nGameAppId, pchVersionString) != 0;
    }
    void SetProduct(const char* pszProduct)override { TinySteam_GS_SetProduct(pszProduct); }
    void SetGameDescription(const char* pszGameDescription)override { TinySteam_GS_SetGameDescription(pszGameDescription); }
    void SetModDir(const char* pszModDir)override { TinySteam_GS_SetModDir(pszModDir); }
    void SetDedicatedServer(bool bDedicated)override { TinySteam_GS_SetDedicatedServer(bDedicated ? 1 : 0); }
    void LogOn(const char* pszToken)override { TinySteam_GS_LogOn(pszToken); }
    void LogOnAnonymous() override { TinySteam_GS_LogOnAnonymous(); }
    void LogOff() override { TinySteam_GS_LogOff(); }
    bool BLoggedOn() override { return TinySteam_GS_BLoggedOn() != 0; }
    bool BSecure() override { return TinySteam_GS_BSecure() != 0; }
    CSteamID GetSteamID() override { return SteamIDFrom(TinySteam_GS_GetSteamID()); }
    bool WasRestartRequested() override { return TinySteam_GS_WasRestartRequested() != 0; }

    void SetMaxPlayerCount(int cPlayersMax)override { TinySteam_GS_SetMaxPlayerCount(cPlayersMax); }
    void SetBotPlayerCount(int cBotplayers)override { TinySteam_GS_SetBotPlayerCount(cBotplayers); }
    void SetServerName(const char* pszServerName)override { TinySteam_GS_SetServerName(pszServerName); }
    void SetMapName(const char* pszMapName)override { TinySteam_GS_SetMapName(pszMapName); }
    void SetPasswordProtected(bool bPasswordProtected)override { TinySteam_GS_SetPasswordProtected(bPasswordProtected ? 1 : 0); }
    void SetSpectatorPort(uint16 unSpectatorPort)override { TinySteam_GS_SetSpectatorPort(unSpectatorPort); }
    void SetSpectatorServerName(const char* pszSpectatorServerName)override { TinySteam_GS_SetSpectatorServerName(pszSpectatorServerName); }
    void ClearAllKeyValues() override { TinySteam_GS_ClearAllKeyValues(); }
    void SetKeyValue(const char* pKey, const char* pValue)override { TinySteam_GS_SetKeyValue(pKey, pValue); }
    void SetGameTags(const char* pchGameTags)override { TinySteam_GS_SetGameTags(pchGameTags); }
    void SetGameData(const char* pchGameData)override { TinySteam_GS_SetGameData(pchGameData); }
    void SetRegion(const char* pszRegion)override { TinySteam_GS_SetRegion(pszRegion); }

    EBeginAuthSessionResult BeginAuthSession(const void* pAuthTicket, int cbAuthTicket, CSteamID steamID) override
    {
        return static_cast<EBeginAuthSessionResult>(TinySteam_GS_BeginAuthSession(pAuthTicket, cbAuthTicket, steamID.ConvertToUint64()));
    }
    void EndAuthSession(CSteamID steamID)override { TinySteam_GS_EndAuthSession(steamID.ConvertToUint64()); }
    void CancelAuthTicket(HAuthTicket)override {}
    EUserHasLicenseForAppResult UserHasLicenseForApp(CSteamID, AppId_t) override
    {
        return k_EUserHasLicenseResultHasLicense;
    }
    bool RequestUserGroupStatus(CSteamID steamIDUser, CSteamID steamIDGroup) override
    {
        return TinySteam_GS_RequestUserGroupStatus(steamIDUser.ConvertToUint64(), steamIDGroup.ConvertToUint64()) != 0;
    }
    void GetGameplayStats() override {}
    SteamAPICall_t GetServerReputation() override { return k_uAPICallInvalid; }
    bool HandleIncomingPacket(const void* pData, int cbData, uint32 srcIP, uint16 srcPort) override
    {
        return TinySteam_GS_HandleIncomingPacket(pData, cbData, srcIP, srcPort) != 0;
    }
    int GetNextOutgoingPacket(void* pOut, int cbMaxOut, uint32* pNetAdr, uint16* pPort) override
    {
        return TinySteam_GS_GetNextOutgoingPacket(pOut, cbMaxOut, pNetAdr, pPort);
    }

    CSteamID CreateUnauthenticatedUserConnection() override { return SteamIDFrom(TinySteam_GS_CreateUnauthenticatedUserConnection()); }
    bool BUpdateUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 uScore) override
    {
        return TinySteam_GS_BUpdateUserData(steamIDUser.ConvertToUint64(), pchPlayerName, uScore) != 0;
    }
};

// SteamGameServer011 to 013: after the server data come the deprecated connect and disconnect,
// the auth session, the heartbeat controls under their first names, and the clan calls. GetPublicIP
// is left to the versions: a number in 011 and 012, an address in 013.
template<class Interface>
class CSteamGameServerMethods011 : public CSteamGameServerMethods<Interface>
{
public:
    bool SendUserConnectAndAuthenticate(uint32 unIPClient, const void* pvAuthBlob, uint32 cubAuthBlobSize, CSteamID* pSteamIDUser) override
    {
        // The core is told whether the engine asked for a SteamID: of a blob it refuses it
        // reports one only to an engine that did not.
        uint64_t steamID = 0;
        const bool accepted = TinySteam_GS_SendUserConnectAndAuthenticate(
            unIPClient, pvAuthBlob, cubAuthBlobSize, pSteamIDUser ? &steamID : nullptr) != 0;
        if (pSteamIDUser)
            *pSteamIDUser = SteamIDFrom(accepted ? steamID : 0);
        return accepted;
    }
    void SendUserDisconnect(CSteamID steamIDUser)override { TinySteam_GS_SendUserDisconnect(steamIDUser.ConvertToUint64()); }
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket) override { return NoAuthSessionTicket(pcbTicket); }
    void EnableHeartbeats(bool bActive)override { TinySteam_GS_SetAdvertiseServerActive(bActive ? 1 : 0); }
    void SetHeartbeatInterval(int iHeartbeatInterval)override { TinySteam_GS_SetMasterServerHeartbeatInterval(iHeartbeatInterval); }
    void ForceHeartbeat() override { TinySteam_GS_ForceMasterServerHeartbeat(); }
    SteamAPICall_t AssociateWithClan(CSteamID)override { return k_uAPICallInvalid; }
    SteamAPICall_t ComputeNewPlayerCompatibility(CSteamID)override { return k_uAPICallInvalid; }
};

// SteamGameServer014 to 016: the advertise switch stands where the connect used to, the auth
// session follows, and GetPublicIP returns an address.
template<class Interface>
class CSteamGameServerMethods014 : public CSteamGameServerMethods<Interface>
{
public:
    void SetAdvertiseServerActive(bool bActive)override { TinySteam_GS_SetAdvertiseServerActive(bActive ? 1 : 0); }
    SteamIPAddress_t GetPublicIP() override { return PublicIP(); }
};

// SteamGameServer014 and 015: the clan calls, the deprecated connect and disconnect, and the
// deprecated heartbeat controls that end the vtable.
template<class Interface>
class CSteamGameServerMethodsDeprecated : public CSteamGameServerMethods014<Interface>
{
public:
    SteamAPICall_t AssociateWithClan(CSteamID)override { return k_uAPICallInvalid; }
    SteamAPICall_t ComputeNewPlayerCompatibility(CSteamID)override { return k_uAPICallInvalid; }
    bool SendUserConnectAndAuthenticate_DEPRECATED(uint32 unIPClient, const void* pvAuthBlob, uint32 cubAuthBlobSize, CSteamID* pSteamIDUser) override
    {
        uint64_t steamID = 0;
        const bool accepted = TinySteam_GS_SendUserConnectAndAuthenticate(
            unIPClient, pvAuthBlob, cubAuthBlobSize, pSteamIDUser ? &steamID : nullptr) != 0;
        if (pSteamIDUser)
            *pSteamIDUser = SteamIDFrom(accepted ? steamID : 0);
        return accepted;
    }
    void SendUserDisconnect_DEPRECATED(CSteamID steamIDUser)override { TinySteam_GS_SendUserDisconnect(steamIDUser.ConvertToUint64()); }
    void SetMasterServerHeartbeatInterval_DEPRECATED(int iHeartbeatInterval)override { TinySteam_GS_SetMasterServerHeartbeatInterval(iHeartbeatInterval); }
    void ForceMasterServerHeartbeat_DEPRECATED() override { TinySteam_GS_ForceMasterServerHeartbeat(); }
};

// SteamGameServer011 and 012, the interface of Steamworks SDK 1.34 - the one GoldSrc's engine was
// built against. A caller built for them must not be handed the 015 object: from slot 24 on it
// would reach other methods than it asked for (GetAuthSessionTicket where it expects
// CreateUnauthenticatedUserConnection, SetAdvertiseServerActive where it expects EnableHeartbeats).
class CSteamGameServer011 final : public CSteamGameServerMethods011<ISteamGameServer011>
{
public:
    // An IPv4 address, or 0 when the public address is IPv6.
    uint32 GetPublicIP() override
    {
        const SteamIPAddress_t address = PublicIP();
        return address.m_eType == k_ESteamIPTypeIPv4 ? address.m_unIPv4 : 0;
    }
};

// SteamGameServer013.
class CSteamGameServer013 final : public CSteamGameServerMethods011<ISteamGameServer013>
{
public:
    SteamIPAddress_t GetPublicIP() override { return PublicIP(); }
};

// SteamGameServer014: the order of 015, the auth session ticket still as in 011.
class CSteamGameServer014 final : public CSteamGameServerMethodsDeprecated<ISteamGameServer014>
{
public:
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket) override { return NoAuthSessionTicket(pcbTicket); }
};

// SteamGameServer015: the common methods, the advertise switch, the auth session, then the clan
// calls, the deprecated connect and disconnect, and the deprecated heartbeat controls that end the
// vtable.
class CSteamGameServer final : public CSteamGameServerMethodsDeprecated<ISteamGameServer>
{
public:
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket, const SteamNetworkingIdentity*) override
    {
        return NoAuthSessionTicket(pcbTicket);
    }
};

// SteamGameServer016: 39 slots.
// The first 36 are SteamGameServer015's, in the same order. Then the vtable goes its own way: the
// deprecated AssociateWithClan, ComputeNewPlayerCompatibility, SendUserConnectAndAuthenticate,
// SendUserDisconnect and the two heartbeat methods are gone, RestrictPlayersToSteamClan is new,
// and CreateUnauthenticatedUserConnection and BUpdateUserData follow it. A caller built against
// 016 must not be handed the object above: past GetNextOutgoingPacket it would reach other
// methods than it asked for.
class CSteamGameServer016 final : public CSteamGameServerMethods014<ISteamGameServer016>
{
public:
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket, const SteamNetworkingIdentity*) override
    {
        return NoAuthSessionTicket(pcbTicket);
    }

    // The real client queues a job for this and reports through a call result. None are produced
    // here, so the request is granted and goes no further.
    bool RestrictPlayersToSteamClan(CSteamID)override { return true; }
};

// ---------------------------------------------------------------------------------------
// SteamGameServer002 to 010 and SteamMasterServerUpdater001
// ---------------------------------------------------------------------------------------

// BSetServerType, GSSetServerType and GSSetServerType2 all end in the one function of the real
// client: the app id, where the version names one - 0 otherwise, which leaves it to steam_appid.txt -
// the flags, the address and the ports go to InitGameServer, and on success the mod directory and
// the spectator port follow. A LAN server gets the private flag and loses the secure one; any
// other loses the private one.
bool SetServerType(AppId_t nGameAppId, uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort,
    uint16 unSpectatorPort, uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode)
{
    const uint32_t flags = bLANMode ? ((unServerFlags & ~0x02U) | 0x20U) : (unServerFlags & ~0x20U);
    if (TinySteam_GS_InitGameServer(unGameIP, unGamePort, usQueryPort, flags, nGameAppId, pchVersion) == 0)
        return false;

    TinySteam_GS_SetModDir(pchGameDir);
    TinySteam_GS_SetSpectatorPort(unSpectatorPort);
    return true;
}

// UpdateServerStatus, GSUpdateStatus and GSUpdateStatus2: the real client keeps the bot count and
// the names of this call - an empty server name leaves the old one standing, a missing spectator
// or map name empties it - takes the player counts from who is connected, and answers true.
bool SetServerStatus(int, int, int cBotPlayers, const char* pchServerName, const char* pSpectatorServerName,
    const char* pchMapName)
{
    TinySteam_GS_SetBotPlayerCount(cBotPlayers);
    TinySteam_GS_SetServerName(pchServerName);
    TinySteam_GS_SetSpectatorServerName(pSpectatorServerName);
    TinySteam_GS_SetMapName(pchMapName);
    return true;
}

// None of the game server templates and classes up to 004 says override, for the reason the
// comments give: what a version does not declare sits behind the last slot of its vtable.
// NOLINTBEGIN(modernize-use-override,cppcoreguidelines-explicit-virtual-functions)
// The class itself, with SendUserConnectAndAuthenticate and BSetServerType as SteamGameServer005
// to 010 declare them, the one form of each those classes have. 004 declares others under the same
// names, and 002 and 003 none: so the two stand where the class declares just these.
template<class Interface>
concept HasModernConnectAndType = requires {
    static_cast<bool (Interface::*)(uint32, const void*, uint32, CSteamID*)>(&Interface::SendUserConnectAndAuthenticate);
    static_cast<bool (Interface::*)(uint32, uint32, uint16, uint16, uint16, const char*, const char*, bool)>(&Interface::BSetServerType);
};

template<class Interface>
struct CSteamGameServerConnectAndType : Interface
{
};

template<HasModernConnectAndType Interface>
struct CSteamGameServerConnectAndType<Interface> : Interface
{
    bool SendUserConnectAndAuthenticate(uint32 unIPClient, const void* pvAuthBlob, uint32 cubAuthBlobSize, CSteamID* pSteamIDUser) override
    {
        uint64_t steamID = 0;
        const bool accepted = TinySteam_GS_SendUserConnectAndAuthenticate(
            unIPClient, pvAuthBlob, cubAuthBlobSize, pSteamIDUser ? &steamID : nullptr) != 0;
        if (pSteamIDUser)
            *pSteamIDUser = SteamIDFrom(accepted ? steamID : 0);
        return accepted;
    }
    // Without the app id: the real client hands 0 to InitGameServer here, and so leaves it to
    // steam_appid.txt.
    bool BSetServerType(uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort, uint16 unSpectatorPort,
        uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode) override
    {
        return SetServerType(0, unServerFlags, unGameIP, unGamePort, unSpectatorPort, usQueryPort, pchGameDir, pchVersion, bLANMode);
    }
};

// What SteamGameServer004 to 010 declare alike, written once: as with 011 to 016, one set of
// implementations serves each class, and a class that does not declare one of them never reaches
// it through its vtable. The two of 005 on come from CSteamGameServerConnectAndType; 004's own
// forms of them, and the Steam2 and GS names of 002 and 003, are left to those.
template<class Interface>
class CSteamGameServerBefore011 : public CSteamGameServerConnectAndType<Interface>
{
public:
    void LogOn() { TinySteam_GS_LogOnAnonymous(); }    // the logon of no credentials
    void LogOff() { TinySteam_GS_LogOff(); }
    bool BLoggedOn() { return TinySteam_GS_BLoggedOn() != 0; }
    bool BSecure() { return TinySteam_GS_BSecure() != 0; }
    CSteamID GetSteamID() { return SteamIDFrom(TinySteam_GS_GetSteamID()); }
    CSteamID CreateUnauthenticatedUserConnection() { return SteamIDFrom(TinySteam_GS_CreateUnauthenticatedUserConnection()); }
    void SendUserDisconnect(CSteamID steamIDUser) { TinySteam_GS_SendUserDisconnect(steamIDUser.ConvertToUint64()); }
    bool BUpdateUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 uScore)
    {
        return TinySteam_GS_BUpdateUserData(steamIDUser.ConvertToUint64(), pchPlayerName, uScore) != 0;
    }
    void UpdateSpectatorPort(uint16 unSpectatorPort) { TinySteam_GS_SetSpectatorPort(unSpectatorPort); }
    void SetGameType(const char* pchGameType) { TinySteam_GS_SetGameTags(pchGameType); }
    void SetGameTags(const char* pchGameTags) { TinySteam_GS_SetGameTags(pchGameTags); }
    void GetGameplayStats() {}
    bool RequestUserGroupStatus(CSteamID steamIDUser, CSteamID steamIDGroup)
    {
        return TinySteam_GS_RequestUserGroupStatus(steamIDUser.ConvertToUint64(), steamIDGroup.ConvertToUint64()) != 0;
    }
    // An IPv4 address, or 0 when the public address is IPv6.
    uint32 GetPublicIP()
    {
        const SteamIPAddress_t address = PublicIP();
        return address.m_eType == k_ESteamIPTypeIPv4 ? address.m_unIPv4 : 0;
    }
    void SetGameData(const char* pchGameData) { TinySteam_GS_SetGameData(pchGameData); }
    EUserHasLicenseForAppResult UserHasLicenseForApp(CSteamID, AppId_t) { return k_EUserHasLicenseResultHasLicense; }
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket) { return NoAuthSessionTicket(pcbTicket); }
    EBeginAuthSessionResult BeginAuthSession(const void* pAuthTicket, int cbAuthTicket, CSteamID steamID)
    {
        return static_cast<EBeginAuthSessionResult>(TinySteam_GS_BeginAuthSession(pAuthTicket, cbAuthTicket, steamID.ConvertToUint64()));
    }
    void EndAuthSession(CSteamID steamID) { TinySteam_GS_EndAuthSession(steamID.ConvertToUint64()); }
    void CancelAuthTicket(HAuthTicket) {}
    SteamAPICall_t GetServerReputation() { return k_uAPICallInvalid; }

    // Achievements are the user's: a game server here has no way to know.
    bool BGetUserAchievementStatus(CSteamID, const char*) { return false; }
    bool GSGetUserAchievementStatus(CSteamID, const char*) { return false; }

    void UpdateServerStatus(int cPlayers, int cPlayersMax, int cBotPlayers, const char* pchServerName,
        const char* pSpectatorServerName, const char* pchMapName)
    {
        SetServerStatus(cPlayers, cPlayersMax, cBotPlayers, pchServerName, pSpectatorServerName, pchMapName);
    }
};

// What SteamGameServer002 and 003 share: the Steam2 authentication of 0.99, and the GS names.
template<class Interface>
class CSteamGameServerSteam2 : public CSteamGameServerBefore011<Interface>
{
public:
    void GSSetSpawnCount(uint32) {}

    // The key the Steam2 wrapper of the time encrypted with: 27 bytes with the terminator. The
    // real client zeroes the room, names the length, and answers false without room for the key.
    bool GSGetSteam2GetEncryptionKeyToSendToNewClient(void* pvEncryptionKey, uint32* pcbEncryptionKey, uint32 cbMaxEncryptionKey)
    {
        static const char key[] = "Steam2WrapperEncryptionKey";
        if (pvEncryptionKey != nullptr)
            memset(pvEncryptionKey, 0, cbMaxEncryptionKey);
        if (pcbEncryptionKey != nullptr)
            *pcbEncryptionKey = sizeof key;
        if (pvEncryptionKey == nullptr || cbMaxEncryptionKey < sizeof key)
            return false;

        memcpy(pvEncryptionKey, key, sizeof key);
        return true;
    }

    bool GSRemoveUserConnect(uint32) { return false; }    // as the real client answers

    // The real client looks the user up by the SteamID alone; the number beside it is not used.
    bool GSSendUserDisconnect(CSteamID steamID, uint32)
    {
        TinySteam_GS_SendUserDisconnect(steamID.ConvertToUint64());
        return true;
    }
    bool GSCreateUnauthenticatedUser(CSteamID* pSteamID)
    {
        if (pSteamID == nullptr)
            return false;
        *pSteamID = SteamIDFrom(TinySteam_GS_CreateUnauthenticatedUserConnection());
        return true;
    }
    bool GSSetUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 nFrags)
    {
        return TinySteam_GS_BUpdateUserData(steamIDUser.ConvertToUint64(), pchPlayerName, nFrags) != 0;
    }
    void GSUpdateSpectatorPort(uint16 unSpectatorPort) { TinySteam_GS_SetSpectatorPort(unSpectatorPort); }
    void GSSetGameType(const char* pchType) { TinySteam_GS_SetGameTags(pchType); }
};

// SteamGameServer002, 21 slots. The Steam2 and Steam3 connects are refused: Steam checked their
// keys and cookies, and nothing here can.
class CSteamGameServer002 final : public CSteamGameServerSteam2<ISteamGameServer002>
{
public:
    bool GSSendSteam2UserConnect(uint32, const void*, uint32, uint32, uint16, const void*, uint32) { return false; }
    bool GSSendSteam3UserConnect(CSteamID, uint32, const void*, uint32) { return false; }
    bool GSSendUserStatusResponse(CSteamID, int, int) { return false; }    // as the real client answers

    // Obsolete in 0.99 already: the type and the status in one call, without an address, the port
    // named standing for the game, spectator and query port alike.
    bool Obsolete_GSSetStatus(int32 nAppIdServed, uint32 unServerFlags, int cPlayers, int cPlayersMax, int cBotPlayers,
        int unGamePort, const char* pchServerName, const char* pchGameDir, const char* pchMapName, const char* pchVersion)
    {
        const auto port = static_cast<uint16>(unGamePort);
        return SetServerType(nAppIdServed, unServerFlags, 0, port, port, port, pchGameDir, pchVersion, false)
            && SetServerStatus(cPlayers, cPlayersMax, cBotPlayers, pchServerName, nullptr, pchMapName);
    }
    bool GSUpdateStatus(int cPlayers, int cPlayersMax, int cBotPlayers, const char* pchServerName, const char* pchMapName)
    {
        return SetServerStatus(cPlayers, cPlayersMax, cBotPlayers, pchServerName, nullptr, pchMapName);
    }
    // Without the spectator and query ports: the real client passes zeroes for both.
    bool GSSetServerType(int32 nAppIdServed, uint32 unServerFlags, uint32 unGameIP, uint32 unGamePort,
        const char* pchGameDir, const char* pchVersion)
    {
        return SetServerType(nAppIdServed, unServerFlags, unGameIP, static_cast<uint16>(unGamePort), 0, 0,
            pchGameDir, pchVersion, false);
    }
    bool GSSetServerType2(int32 nAppIdServed, uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort,
        uint16 unSpectatorPort, uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode)
    {
        return SetServerType(nAppIdServed, unServerFlags, unGameIP, unGamePort, unSpectatorPort, usQueryPort,
            pchGameDir, pchVersion, bLANMode);
    }
    bool GSUpdateStatus2(int cPlayers, int cPlayersMax, int cBotPlayers, const char* pchServerName,
        const char* pSpectatorServerName, const char* pchMapName)
    {
        return SetServerStatus(cPlayers, cPlayersMax, cBotPlayers, pchServerName, pSpectatorServerName, pchMapName);
    }
};

// SteamGameServer003, 17 slots: Steam2's user connect is still in the interface, and refused.
class CSteamGameServer003 final : public CSteamGameServerSteam2<ISteamGameServer003>
{
public:
    bool GSSendUserConnect(uint32, uint32, uint16, const void*, uint32) { return false; }
    bool GSSetServerType(int32 nAppIdServed, uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort,
        uint16 unSpectatorPort, uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode)
    {
        return SetServerType(nAppIdServed, unServerFlags, unGameIP, unGamePort, unSpectatorPort, usQueryPort,
            pchGameDir, pchVersion, bLANMode);
    }
    bool GSUpdateStatus(int cPlayers, int cPlayersMax, int cBotPlayers, const char* pchServerName,
        const char* pSpectatorServerName, const char* pchMapName)
    {
        return SetServerStatus(cPlayers, cPlayersMax, cBotPlayers, pchServerName, pSpectatorServerName, pchMapName);
    }
};

// SteamGameServer004, 14 slots: SendUserConnectAndAuthenticate took the SteamID first and returned
// nothing, and BSetServerType named the app id.
class CSteamGameServer004 final : public CSteamGameServerBefore011<ISteamGameServer004>
{
public:
    // The real client leaves the core no place for a SteamID: the engine learns it from
    // the callbacks alone.
    void SendUserConnectAndAuthenticate(CSteamID, uint32 unIPClient, void* pvAuthBlob, uint32 cubAuthBlobSize)
    {
        TinySteam_GS_SendUserConnectAndAuthenticate(unIPClient, pvAuthBlob, cubAuthBlobSize, nullptr);
    }
    bool BSetServerType(int32 nGameAppId, uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort,
        uint16 unSpectatorPort, uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode)
    {
        return SetServerType(nGameAppId, unServerFlags, unGameIP, unGamePort, unSpectatorPort, usQueryPort,
            pchGameDir, pchVersion, bLANMode);
    }
};
// NOLINTEND(modernize-use-override,cppcoreguidelines-explicit-virtual-functions)

// SteamGameServer005 (and 006, which has the same vtable), 007, 008, 009 and 010 are the methods
// of the template above and nothing else, each in the vtable of its own.

// ISteamMasterServerUpdater001, 14 slots: what listed the servers before 011. Every slot goes
// where the game server of the day reaches by another name - the advertise switch, the heartbeat
// controls, the socket sharing and the setters of the server's data; the four about master server
// addresses answer false and 0, as the real client does.
class CSteamMasterServerUpdater final : public ISteamMasterServerUpdater
{
public:
    void SetActive(bool bActive) override { TinySteam_GS_SetAdvertiseServerActive(bActive ? 1 : 0); }
    void SetHeartbeatInterval(int iHeartbeatInterval) override { TinySteam_GS_SetMasterServerHeartbeatInterval(iHeartbeatInterval); }
    bool HandleIncomingPacket(const void* pData, int cbData, uint32 srcIP, uint16 srcPort) override
    {
        return TinySteam_GS_HandleIncomingPacket(pData, cbData, srcIP, srcPort) != 0;
    }
    int GetNextOutgoingPacket(void* pOut, int cbMaxOut, uint32* pNetAdr, uint16* pPort) override
    {
        return TinySteam_GS_GetNextOutgoingPacket(pOut, cbMaxOut, pNetAdr, pPort);
    }
    // The protocol version is not kept by the real client either.
    void SetBasicServerData(unsigned short, bool bDedicatedServer, const char* pRegionName, const char* pProductName,
        const char* pGameDescription, unsigned short nMaxReportedClients, bool bPasswordProtected, const char* pGameDir) override
    {
        TinySteam_GS_SetDedicatedServer(bDedicatedServer ? 1 : 0);
        TinySteam_GS_SetMaxPlayerCount(nMaxReportedClients);
        TinySteam_GS_SetPasswordProtected(bPasswordProtected ? 1 : 0);
        TinySteam_GS_SetRegion(pRegionName);
        TinySteam_GS_SetProduct(pProductName);
        TinySteam_GS_SetGameDescription(pGameDescription);
        TinySteam_GS_SetModDir(pGameDir);
    }
    void ClearAllKeyValues() override { TinySteam_GS_ClearAllKeyValues(); }
    void SetKeyValue(const char* pKey, const char* pValue) override { TinySteam_GS_SetKeyValue(pKey, pValue); }
    // The real client answers this with the advertise switch off: the server leaves the list.
    void NotifyShutdown() override { TinySteam_GS_SetAdvertiseServerActive(0); }
    bool WasRestartRequested() override { return TinySteam_GS_WasRestartRequested() != 0; }
    void ForceHeartbeat() override { TinySteam_GS_ForceMasterServerHeartbeat(); }
    bool AddMasterServer(const char*) override { return false; }
    bool RemoveMasterServer(const char*) override { return false; }
    int GetNumMasterServers() override { return 0; }
    int GetMasterServerAddress(int, char*, int) override { return 0; }
};

// ---------------------------------------------------------------------------------------
// The interfaces of Steamworks SDK 1.34 beside GameServer and Utils
// ---------------------------------------------------------------------------------------

// Valve's steam_api.dll of that time - the one in Half-Life's folder - hands the game server out
// only if SteamClient012 also hands out Apps005, HTTP002, Networking005 and GameServerStats001,
// and Half-Life's engine calls ISteamUser016 without checking for null. The objects below answer
// the way the real client does when a feature is unavailable; where the core has something real,
// they go to it.

// The user of the pipe is the game server itself.
class CSteamUser016 final : public ISteamUser016
{
public:
    HSteamUser GetHSteamUser() override { return SessionUser(g_session.load(std::memory_order_acquire)); }
    bool BLoggedOn() override { return TinySteam_GS_BLoggedOn() != 0; }
    CSteamID GetSteamID() override { return SteamIDFrom(TinySteam_GS_GetSteamID()); }

    // No client auth blob is made here.
    int InitiateGameConnection(void*, int, CSteamID, uint32, uint16, bool) override { return 0; }
    void TerminateGameConnection(uint32, uint16) override {}
    void TrackAppUsageEvent(CGameID, int, const char*) override {}
    bool GetUserDataFolder(char*, int) override { return false; }

    // This module has no voice codec.
    void StartVoiceRecording() override {}
    void StopVoiceRecording() override {}
    EVoiceResult GetAvailableVoice(uint32* pcbCompressed, uint32* pcbUncompressed, uint32) override
    {
        if (pcbCompressed)
            *pcbCompressed = 0;
        if (pcbUncompressed)
            *pcbUncompressed = 0;
        return k_EVoiceResultNotInitialized;
    }
    EVoiceResult GetVoice(bool, void*, uint32, uint32* nBytesWritten, bool, void*, uint32, uint32* nUncompressBytesWritten, uint32) override
    {
        if (nBytesWritten)
            *nBytesWritten = 0;
        if (nUncompressBytesWritten)
            *nUncompressBytesWritten = 0;
        return k_EVoiceResultNotInitialized;
    }
    EVoiceResult DecompressVoice(const void*, uint32, void*, uint32, uint32* nBytesWritten, uint32) override
    {
        if (nBytesWritten)
            *nBytesWritten = 0;
        return k_EVoiceResultNotInitialized;
    }
    uint32 GetVoiceOptimalSampleRate() override { return 0; }

    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket) override { return NoAuthSessionTicket(pcbTicket); }
    EBeginAuthSessionResult BeginAuthSession(const void* pAuthTicket, int cbAuthTicket, CSteamID steamID) override
    {
        return static_cast<EBeginAuthSessionResult>(TinySteam_GS_BeginAuthSession(pAuthTicket, cbAuthTicket, steamID.ConvertToUint64()));
    }
    void EndAuthSession(CSteamID steamID) override { TinySteam_GS_EndAuthSession(steamID.ConvertToUint64()); }
    void CancelAuthTicket(HAuthTicket) override {}
    EUserHasLicenseForAppResult UserHasLicenseForApp(CSteamID, AppId_t) override
    {
        return k_EUserHasLicenseResultNoAuth;
    }
    bool BIsBehindNAT() override { return false; }
    void AdvertiseGame(CSteamID, uint32, uint16) override {}
    SteamAPICall_t RequestEncryptedAppTicket(void*, int) override { return k_uAPICallInvalid; }
    bool GetEncryptedAppTicket(void*, int, uint32* pcbTicket) override
    {
        if (pcbTicket)
            *pcbTicket = 0;
        return false;
    }
};

// The game was not launched through Steam: it owns nothing.
class CSteamApps005 final : public ISteamApps005
{
public:
    bool BIsSubscribed() override { return false; }
    bool BIsLowViolence() override { return false; }
    bool BIsCybercafe() override { return false; }
    bool BIsVACBanned() override { return false; }
    const char* GetCurrentGameLanguage() override { return TinySteam_Utils_GetSteamUILanguage(); }
    const char* GetAvailableGameLanguages() override { return ""; }
    bool BIsSubscribedApp(AppId_t) override { return false; }
    bool BIsDlcInstalled(AppId_t) override { return false; }
    uint32 GetEarliestPurchaseUnixTime(AppId_t) override { return 0; }
    bool BIsSubscribedFromFreeWeekend() override { return false; }
    int GetDLCCount() override { return 0; }
    bool BGetDLCDataByIndex(int, AppId_t*, bool*, char*, int) override { return false; }
    void InstallDLC(AppId_t) override {}
    void UninstallDLC(AppId_t) override {}
    void RequestAppProofOfPurchaseKey(AppId_t) override {}
    bool GetCurrentBetaName(char* pchName, int cchNameBufferSize) override
    {
        if (pchName != nullptr && cchNameBufferSize > 0)
            pchName[0] = '\0';
        return false;
    }
    bool MarkContentCorrupt(bool) override { return false; }
    uint32 GetInstalledDepots(DepotId_t*, uint32) override { return 0; }
    uint32 GetAppInstallDir(AppId_t, char* pchFolder, uint32 cchFolderBufferSize) override
    {
        if (pchFolder != nullptr && cchFolderBufferSize > 0)
            pchFolder[0] = '\0';
        return 0;
    }
    SteamAPICall_t RegisterActivationCode(const char*) override { return k_uAPICallInvalid; }
};

// No HTTP request can be sent, so none is ever created: every handle is invalid.
class CSteamHTTP002 final : public ISteamHTTP002
{
public:
    HTTPRequestHandle CreateHTTPRequest(EHTTPMethod, const char*) override { return k_HTTPRequestInvalid; }
    bool SetHTTPRequestContextValue(HTTPRequestHandle, uint64) override { return false; }
    bool SetHTTPRequestNetworkActivityTimeout(HTTPRequestHandle, uint32) override { return false; }
    bool SetHTTPRequestHeaderValue(HTTPRequestHandle, const char*, const char*) override { return false; }
    bool SetHTTPRequestGetOrPostParameter(HTTPRequestHandle, const char*, const char*) override { return false; }
    bool SendHTTPRequest(HTTPRequestHandle, SteamAPICall_t* pCallHandle) override
    {
        if (pCallHandle)
            *pCallHandle = k_uAPICallInvalid;
        return false;
    }
    bool SendHTTPRequestAndStreamResponse(HTTPRequestHandle hRequest, SteamAPICall_t* pCallHandle) override
    {
        return SendHTTPRequest(hRequest, pCallHandle);
    }
    bool DeferHTTPRequest(HTTPRequestHandle) override { return false; }
    bool PrioritizeHTTPRequest(HTTPRequestHandle) override { return false; }
    bool GetHTTPResponseHeaderSize(HTTPRequestHandle, const char*, uint32* unResponseHeaderSize) override
    {
        if (unResponseHeaderSize)
            *unResponseHeaderSize = 0;
        return false;
    }
    bool GetHTTPResponseHeaderValue(HTTPRequestHandle, const char*, uint8*, uint32) override { return false; }
    bool GetHTTPResponseBodySize(HTTPRequestHandle, uint32* unBodySize) override
    {
        if (unBodySize)
            *unBodySize = 0;
        return false;
    }
    bool GetHTTPResponseBodyData(HTTPRequestHandle, uint8*, uint32) override { return false; }
    bool GetHTTPStreamingResponseBodyData(HTTPRequestHandle, uint32, uint8*, uint32) override { return false; }
    bool ReleaseHTTPRequest(HTTPRequestHandle) override { return false; }
    bool GetHTTPDownloadProgressPct(HTTPRequestHandle, float* pflPercentOut) override
    {
        if (pflPercentOut)
            *pflPercentOut = 0.0F;
        return false;
    }
    bool SetHTTPRequestRawPostBody(HTTPRequestHandle, const char*, uint8*, uint32) override { return false; }
};

// There is no peer to reach.
class CSteamNetworking005 final : public ISteamNetworking005
{
public:
    bool SendP2PPacket(CSteamID, const void*, uint32, EP2PSend, int) override { return false; }
    bool IsP2PPacketAvailable(uint32* pcubMsgSize, int) override
    {
        if (pcubMsgSize)
            *pcubMsgSize = 0;
        return false;
    }
    bool ReadP2PPacket(void*, uint32, uint32* pcubMsgSize, CSteamID*, int) override
    {
        if (pcubMsgSize)
            *pcubMsgSize = 0;
        return false;
    }
    bool AcceptP2PSessionWithUser(CSteamID) override { return false; }
    bool CloseP2PSessionWithUser(CSteamID) override { return false; }
    bool CloseP2PChannelWithUser(CSteamID, int) override { return false; }
    bool GetP2PSessionState(CSteamID, P2PSessionState_t* pConnectionState) override
    {
        if (pConnectionState)
            memset(pConnectionState, 0, sizeof *pConnectionState);
        return false;
    }
    bool AllowP2PPacketRelay(bool) override { return true; }
    SNetListenSocket_t CreateListenSocket(int, uint32, uint16, bool) override { return 0; }
    SNetSocket_t CreateP2PConnectionSocket(CSteamID, int, int, bool) override { return 0; }
    SNetSocket_t CreateConnectionSocket(uint32, uint16, int) override { return 0; }
    bool DestroySocket(SNetSocket_t, bool) override { return false; }
    bool DestroyListenSocket(SNetListenSocket_t, bool) override { return false; }
    bool SendDataOnSocket(SNetSocket_t, void*, uint32, bool) override { return false; }
    bool IsDataAvailableOnSocket(SNetSocket_t, uint32* pcubMsgSize) override
    {
        if (pcubMsgSize)
            *pcubMsgSize = 0;
        return false;
    }
    bool RetrieveDataFromSocket(SNetSocket_t, void*, uint32, uint32* pcubMsgSize) override
    {
        if (pcubMsgSize)
            *pcubMsgSize = 0;
        return false;
    }
    bool IsDataAvailable(SNetListenSocket_t, uint32* pcubMsgSize, SNetSocket_t* phSocket) override
    {
        if (pcubMsgSize)
            *pcubMsgSize = 0;
        if (phSocket)
            *phSocket = 0;
        return false;
    }
    bool RetrieveData(SNetListenSocket_t, void*, uint32, uint32* pcubMsgSize, SNetSocket_t* phSocket) override
    {
        if (pcubMsgSize)
            *pcubMsgSize = 0;
        if (phSocket)
            *phSocket = 0;
        return false;
    }
    bool GetSocketInfo(SNetSocket_t, CSteamID*, int* peSocketStatus, uint32* punIPRemote, uint16* punPortRemote) override
    {
        if (peSocketStatus)
            *peSocketStatus = 0;
        if (punIPRemote)
            *punIPRemote = 0;
        if (punPortRemote)
            *punPortRemote = 0;
        return false;
    }
    bool GetListenSocketInfo(SNetListenSocket_t, uint32* pnIP, uint16* pnPort) override
    {
        if (pnIP)
            *pnIP = 0;
        if (pnPort)
            *pnPort = 0;
        return false;
    }
    ESNetSocketConnectionType GetSocketConnectionType(SNetSocket_t) override { return k_ESNetSocketConnectionTypeNotConnected; }
    int GetMaxPacketSize(SNetSocket_t) override { return 0; }
};

// Achievements and statistics of the players are not kept.
class CSteamGameServerStats001 final : public ISteamGameServerStats001
{
public:
    SteamAPICall_t RequestUserStats(CSteamID) override { return k_uAPICallInvalid; }
    bool GetUserStat(CSteamID, const char*, int32* pData) override
    {
        if (pData)
            *pData = 0;
        return false;
    }
    bool GetUserStat(CSteamID, const char*, float* pData) override
    {
        if (pData)
            *pData = 0.0F;
        return false;
    }
    bool GetUserAchievement(CSteamID, const char*, bool* pbAchieved) override
    {
        if (pbAchieved)
            *pbAchieved = false;
        return false;
    }
    bool SetUserStat(CSteamID, const char*, int32) override { return false; }
    bool SetUserStat(CSteamID, const char*, float) override { return false; }
    bool UpdateUserAvgRateStat(CSteamID, const char*, float, double) override { return false; }
    bool SetUserAchievement(CSteamID, const char*) override { return false; }
    bool ClearUserAchievement(CSteamID, const char*) override { return false; }
    SteamAPICall_t StoreUserStats(CSteamID) override { return k_uAPICallInvalid; }
};

// Plain objects with nothing to construct; defined here because CSteamClient hands out their addresses.
constinit CSteamUtils g_utils;
constinit CSteamUtils010 g_utils010;
constinit CSteamGameServer g_gameServer;
constinit CSteamGameServer011 g_gameServer011;
constinit CSteamGameServer013 g_gameServer013;
constinit CSteamGameServer014 g_gameServer014;
constinit CSteamGameServer016 g_gameServer016;
constinit CSteamGameServer002 g_gameServer002;
constinit CSteamGameServer003 g_gameServer003;
constinit CSteamGameServer004 g_gameServer004;
constinit CSteamGameServerBefore011<ISteamGameServer005> g_gameServer005;    // 005 and 006
constinit CSteamGameServerBefore011<ISteamGameServer007> g_gameServer007;
constinit CSteamGameServerBefore011<ISteamGameServer008> g_gameServer008;
constinit CSteamGameServerBefore011<ISteamGameServer009> g_gameServer009;
constinit CSteamGameServerBefore011<ISteamGameServer010> g_gameServer010;
constinit CSteamUser016 g_user016;
constinit CSteamApps005 g_apps005;
constinit CSteamHTTP002 g_http002;
constinit CSteamNetworking005 g_networking005;
constinit CSteamGameServerStats001 g_gameServerStats001;
constinit CSteamMasterServerUpdater g_masterServerUpdater;

// The lookups themselves, shared by every client object; the accessors log what was asked for.
ISteamGameServer* GameServerFor(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
{
    if (!OwnsSession(hSteamUser, hSteamPipe))
        return nullptr;

    void* object = nullptr;
    switch (InterfaceNumber(pchVersion, "SteamGameServer"))
    {
    case 2: object = &g_gameServer002; break;
    case 3: object = &g_gameServer003; break;
    case 4: object = &g_gameServer004; break;
    case 5:    // 005 and 006 share one vtable
    case 6: object = &g_gameServer005; break;
    case 7: object = &g_gameServer007; break;
    case 8: object = &g_gameServer008; break;
    case 9: object = &g_gameServer009; break;
    case 10: object = &g_gameServer010; break;
    case 11:    // 011 and 012 differ in LogOn alone
    case 12: object = &g_gameServer011; break;
    case 13: object = &g_gameServer013; break;
    case 14: object = &g_gameServer014; break;
    case 15: object = &g_gameServer; break;
    case 16: object = &g_gameServer016; break;
    default: break;
    }
    return reinterpret_cast<ISteamGameServer*>(object);
}

ISteamUtils* UtilsFor(HSteamPipe hSteamPipe, const char* pchVersion)
{
    // Pipe 0 is never a pipe, and is what the session leaves behind when it is released.
    if (hSteamPipe == 0 || hSteamPipe != SessionPipe(g_session.load(std::memory_order_acquire)))
        return nullptr;

    const int number = InterfaceNumber(pchVersion, "SteamUtils");
    if (number < 1 || number > 11)
        return nullptr;
    return number <= 10 ? reinterpret_cast<ISteamUtils*>(&g_utils010) : &g_utils;
}

// An interface that exists in one version here: for the session's pipe and user, else nothing.
void* FixedInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion, const char* expected, void* object)
{
    return OwnsSession(hSteamUser, hSteamPipe) && IsVersion(pchVersion, expected) ? object : nullptr;
}

// The same by the name asked for, among the interfaces of SDK 1.34 and the master server updater.
void* FixedInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
{
    void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION, &g_masterServerUpdater);
    if (result == nullptr)
        result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMUSER016_INTERFACE_VERSION, &g_user016);
    if (result == nullptr)
        result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMGAMESERVERSTATS001_INTERFACE_VERSION, &g_gameServerStats001);
    if (result == nullptr)
        result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMAPPS005_INTERFACE_VERSION, &g_apps005);
    if (result == nullptr)
        result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMNETWORKING005_INTERFACE_VERSION, &g_networking005);
    if (result == nullptr)
        result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMHTTP002_INTERFACE_VERSION, &g_http002);
    return result;
}

// The pipe and the user of the session: what the methods of those names do in every client object.
bool ReleasePipe(HSteamPipe hSteamPipe)
{
    if (hSteamPipe == 0)
        return false;

    uint64_t current = g_session.load(std::memory_order_acquire);
    while (SessionPipe(current) == hSteamPipe)
    {
        if (g_session.compare_exchange_weak(current, 0, std::memory_order_acq_rel, std::memory_order_acquire))
        {
            // The pipe is the session. A shim that lets go of the pipe without releasing its user
            // still gets the session ended, or the next CreateLocalUser would find it taken.
            const HSteamUser user = SessionUser(current);
            if (user != 0)
                TinySteam_ReleaseUser(hSteamPipe, user);
            return true;
        }
    }
    return false;
}

HSteamUser CreateSessionUser(HSteamPipe* phSteamPipe, EAccountType eAccountType)
{
    if (phSteamPipe == nullptr)
        return 0;
    *phSteamPipe = 0;
    if (eAccountType != k_EAccountTypeGameServer && eAccountType != k_EAccountTypeAnonGameServer)
        return 0;

    int32_t pipe = 0;
    const int32_t user = TinySteam_CreateLocalUser(&pipe, static_cast<int32_t>(eAccountType));
    if (user == 0)
        return 0;

    g_session.store(PackSession(pipe, user), std::memory_order_release);
    *phSteamPipe = pipe;
    return user;
}

void ReleaseSessionUser(HSteamPipe hSteamPipe, HSteamUser hUser)
{
    if (hSteamPipe == 0 || hUser == 0)
        return;

    uint64_t expected = PackSession(hSteamPipe, hUser);
    if (!g_session.compare_exchange_strong(expected, PackSession(hSteamPipe, 0), std::memory_order_acq_rel, std::memory_order_acquire))
        return;

    TinySteam_ReleaseUser(hSteamPipe, hUser);
}

// What SteamClient008 to 023 declare alike, written once for each of their classes: the pipe and
// the user, and the accessors with the signature every version gives them. As with the game
// servers, a class that does not declare one of these never reaches it through its vtable.
// That is why none of them says override: each version declares its own subset.
// NOLINTBEGIN(modernize-use-override,cppcoreguidelines-explicit-virtual-functions)
template<class Interface>
class CSteamClientMethods : public Interface
{
public:
    // The versions declare these two differently: the form of the class stays in view beside the
    // one here, so that neither hides the other.
    using Interface::CreateLocalUser;
    using Interface::SetLocalIPBinding;

    HSteamPipe CreateSteamPipe() { return 0; }    // no IPC pipe to a Steam client exists here
    bool BReleaseSteamPipe(HSteamPipe hSteamPipe) { return ReleasePipe(hSteamPipe); }
    HSteamUser ConnectToGlobalUser(HSteamPipe) { return 0; }    // needs a running Steam client
    HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe, EAccountType eAccountType)
    {
        return CreateSessionUser(phSteamPipe, eAccountType);
    }
    void ReleaseUser(HSteamPipe hSteamPipe, HSteamUser hUser) { ReleaseSessionUser(hSteamPipe, hUser); }

    // The SDK declares every lookup as handing out its interface whatever version was asked for,
    // and the caller reads the pointer through the header it was built against - the version it
    // named. So each lookup hands out the object with that version's vtable, and nothing when the
    // version is not among those declared here.
    ISteamGameServer* GetISteamGameServer(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        ISteamGameServer* result = GameServerFor(hSteamUser, hSteamPipe, pchVersion);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }
    ISteamUser* GetISteamUser(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMUSER016_INTERFACE_VERSION, &g_user016);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamUser*>(result);
    }
    ISteamUtils* GetISteamUtils(HSteamPipe hSteamPipe, const char* pchVersion)
    {
        ISteamUtils* result = UtilsFor(hSteamPipe, pchVersion);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }
    ISteamMasterServerUpdater* GetISteamMasterServerUpdater(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION, &g_masterServerUpdater);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamMasterServerUpdater*>(result);
    }
    void* GetISteamGenericInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        // By the name asked for, as the real client's generic accessor answers: the SDK shim
        // fetches the game server itself, and SteamUtils, through this one.
        void* result = nullptr;
        if (IsGameServerVersion(pchVersion))
            result = GameServerFor(hSteamUser, hSteamPipe, pchVersion);
        else if (IsUtilsVersion(pchVersion))
            result = UtilsFor(hSteamPipe, pchVersion);
        else
            result = FixedInterface(hSteamUser, hSteamPipe, pchVersion);

        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }
    ISteamGameServerStats* GetISteamGameServerStats(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMGAMESERVERSTATS001_INTERFACE_VERSION, &g_gameServerStats001);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamGameServerStats*>(result);
    }
    ISteamApps* GetISteamApps(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMAPPS005_INTERFACE_VERSION, &g_apps005);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamApps*>(result);
    }
    ISteamNetworking* GetISteamNetworking(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMNETWORKING005_INTERFACE_VERSION, &g_networking005);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamNetworking*>(result);
    }
    ISteamHTTP* GetISteamHTTP(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterface(hSteamUser, hSteamPipe, pchVersion, STEAMHTTP002_INTERFACE_VERSION, &g_http002);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamHTTP*>(result);
    }

    void SetLocalIPBinding(uint32, uint16) {}
    ISteamFriends* GetISteamFriends(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamMatchmaking* GetISteamMatchmaking(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamMatchmakingServers* GetISteamMatchmakingServers(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamUserStats* GetISteamUserStats(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamRemoteStorage* GetISteamRemoteStorage(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamScreenshots* GetISteamScreenshots(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamGameSearch* GetISteamGameSearch(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamUnifiedMessages* GetISteamUnifiedMessages(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamController* GetISteamController(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamUGC* GetISteamUGC(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamAppList* GetISteamAppList(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamMusic* GetISteamMusic(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamMusicRemote* GetISteamMusicRemote(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamHTMLSurface* GetISteamHTMLSurface(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamInventory* GetISteamInventory(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamVideo* GetISteamVideo(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamParentalSettings* GetISteamParentalSettings(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamInput* GetISteamInput(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamParties* GetISteamParties(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    ISteamRemotePlay* GetISteamRemotePlay(HSteamUser, HSteamPipe, const char*) { return nullptr; }
    void RunFrame() {}
    uint32 GetIPCCallCount() { return 0; }
    void SetWarningMessageHook(SteamAPIWarningMessageHook_t) {}
    bool BShutdownIfAllPipesClosed() { return true; }
    void DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess(void (*)()) {}
    void DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess(void (*)()) {}
    void Set_SteamAPI_CCheckCallbackRegisteredInProcess(SteamAPI_CheckCallbackRegistered_t) {}
    void DestroyAllInterfaces() {}
};
// NOLINTEND(modernize-use-override,cppcoreguidelines-explicit-virtual-functions)

// SteamClient006, 21 slots: the user of a running Steam client, the VAC and billing interfaces
// of the time, and CreateLocalUser without an account type - which the real client gives the
// game server's, as it does in 007.
class CSteamClient006 final : public CSteamClientMethods<ISteamClient006>
{
public:
    HSteamUser CreateGlobalUser(HSteamPipe* phSteamPipe) override
    {
        // The user of the Steam client that runs beside the game; none runs here.
        return CreateSessionUser(phSteamPipe, k_EAccountTypeIndividual);
    }
    HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe) override { return CreateSessionUser(phSteamPipe, k_EAccountTypeGameServer); }
    void* GetIVAC(HSteamUser) override { return nullptr; }    // as the real client answers
    const char* GetUniverseName(EUniverse eUniverse) override
    {
        switch (eUniverse)
        {
        case k_EUniverseInvalid: return "Invalid";
        case k_EUniversePublic: return "Public";
        case k_EUniverseBeta: return "Beta";
        case k_EUniverseInternal: return "Internal";
        case k_EUniverseDev: return "Dev";
        default: return "Unknown";
        }
    }
    void* GetISteamBilling(HSteamUser, HSteamPipe, const char*) override { return nullptr; }
    ISteamContentServer* GetISteamContentServer(HSteamUser, HSteamPipe, const char*) override { return nullptr; }
};

// SteamClient007, 22 slots: the first with the generic accessor; CreateLocalUser still names no
// account type.
class CSteamClient007 final : public CSteamClientMethods<ISteamClient007>
{
public:
    HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe) override { return CreateSessionUser(phSteamPipe, k_EAccountTypeGameServer); }
    ISteamContentServer* GetISteamContentServer(HSteamUser, HSteamPipe, const char*) override { return nullptr; }
};

// SteamClient023, the layout of ISteamClient: the one where SetLocalIPBinding takes an address.
class CSteamClient final : public CSteamClientMethods<ISteamClient>
{
public:
    void SetLocalIPBinding(const SteamIPAddress_t&, uint16) override {}
};

// Plain objects with nothing to construct. 008 to 022 are the template alone, each instantiated
// for its own class: 009 has the game server stats where 008 has the apps, 011 the master server
// updater where 012 has the matchmaking servers, 018 to 021 the game search before RunFrame, 021
// neither the unified messages nor the app list, and 022 the music remote that 023 dropped.
constinit CSteamClient006 g_client006;
constinit CSteamClient007 g_client007;
constinit CSteamClientMethods<ISteamClient008> g_client008;
constinit CSteamClientMethods<ISteamClient009> g_client009;
constinit CSteamClientMethods<ISteamClient010> g_client010;
constinit CSteamClientMethods<ISteamClient011> g_client011;
constinit CSteamClientMethods<ISteamClient012> g_client012;
constinit CSteamClientMethods<ISteamClient013> g_client013;
constinit CSteamClientMethods<ISteamClient014> g_client014;
constinit CSteamClientMethods<ISteamClient015> g_client015;
constinit CSteamClientMethods<ISteamClient016> g_client016;
constinit CSteamClientMethods<ISteamClient017> g_client017;
constinit CSteamClientMethods<ISteamClient018> g_client018;
constinit CSteamClientMethods<ISteamClient019> g_client019;
constinit CSteamClientMethods<ISteamClient020> g_client020;
constinit CSteamClientMethods<ISteamClient021> g_client021;
constinit CSteamClientMethods<ISteamClient022> g_client022;
constinit CSteamClient g_client;    // 023

// The client object with the vtable of the version asked for.
void* ClientFor(const char* pchVersion)
{
    switch (InterfaceNumber(pchVersion, "SteamClient"))
    {
    case 6: return &g_client006;
    case 7: return &g_client007;
    case 8: return &g_client008;
    case 9: return &g_client009;
    case 10: return &g_client010;
    case 11: return &g_client011;
    case 12: return &g_client012;
    case 13: return &g_client013;
    case 14: return &g_client014;
    case 15: return &g_client015;
    case 16: return &g_client016;
    case 17: return &g_client017;
    case 18: return &g_client018;
    case 19: return &g_client019;
    case 20: return &g_client020;
    case 21: return &g_client021;
    case 22: return &g_client022;
    case 23: return &g_client;
    default: return nullptr;
    }
}

} // namespace

// ---------------------------------------------------------------------------------------
// The exports steam_api64.dll / libsteam_api.so resolve from steamclient
// ---------------------------------------------------------------------------------------

#ifdef _WIN32
#define TINYSTEAM_EXPORT extern "C" __declspec(dllexport)
#else
#define TINYSTEAM_EXPORT extern "C" __attribute__((visibility("default")))
#endif

TINYSTEAM_EXPORT void* CreateInterface(const char* pchVersion, int* pReturnCode)
{
    void* result = nullptr;
    if (TinySteam_AbiVersion() == TINYSTEAM_ABI_VERSION)
    {
        if (IsSteamClientVersion(pchVersion))
            result = ClientFor(pchVersion);
        else if (IsMasterServerUpdaterVersion(pchVersion))
            result = &g_masterServerUpdater;
    }

    LogInterfaceRequest(pchVersion, result != nullptr);

    if (pReturnCode != nullptr)
        *pReturnCode = result != nullptr ? 0 : -1;    // IFACE_OK / IFACE_FAILED
    return result;
}

TINYSTEAM_EXPORT int Steam_BGetCallback(HSteamPipe hSteamPipe, CallbackMsg_t* pCallbackMsg)
{
    if (pCallbackMsg == nullptr)
        return 0;

    TinySteamCallbackMsg message;
    if (TinySteam_BGetCallback(hSteamPipe, &message) == 0)
        return 0;

    pCallbackMsg->m_hSteamUser = message.user;
    pCallbackMsg->m_iCallback = message.id;
    pCallbackMsg->m_pubParam = static_cast<uint8*>(message.payload);
    pCallbackMsg->m_cubParam = message.size;
    return 1;
}

TINYSTEAM_EXPORT int Steam_FreeLastCallback(HSteamPipe hSteamPipe)
{
    TinySteam_FreeLastCallback(hSteamPipe);
    return 1;
}

// No call results are ever produced, so there is never anything to fetch.
TINYSTEAM_EXPORT int Steam_GetAPICallResult(HSteamPipe, SteamAPICall_t, void*, int, int, bool* pbFailed)
{
    if (pbFailed != nullptr)
        *pbFailed = true;
    return 0;
}

// Per-thread allocator housekeeping in Valve's client; nothing to do here.
TINYSTEAM_EXPORT void Steam_ReleaseThreadLocalMemory() {}

// The SDK shim reports through this what it asked an interface for and did not get.
TINYSTEAM_EXPORT void Steam_NotifyMissingInterface(HSteamPipe hSteamPipe, const char* pchVersionToService)
{
    char line[160];
    (void)std::snprintf(line, sizeof line, "shim reports \"%s\" missing on pipe %d",
        pchVersionToService != nullptr ? pchVersionToService : "(null)", hSteamPipe);
    TinySteam_Log(line);
}

// Whether CreateInterface above knows the name.
TINYSTEAM_EXPORT int Steam_IsKnownInterface(const char* pchVersion)
{
    return IsSteamClientVersion(pchVersion) || IsMasterServerUpdaterVersion(pchVersion) ? 1 : 0;
}

namespace
{
// The SDK shim FreeLibrary()s / dlclose()s steamclient when the game server shuts down and loads it
// again on the next start. The .NET runtime cannot be unloaded, so this module stays mapped for the
// life of the process instead; the next load simply returns the same module. Done from a load-time
// initializer rather than DllMain: the .NET SDK's link step, which puts the wrapper and the runtime
// into one library, brings the DllMain of its own on Windows. TINYSTEAM_NOPIN, set to any non-empty
// value, leaves the module unpinned for hosts that never unload a library.
struct ModulePin
{
    ModulePin() noexcept
    {
        if (PinningDisabled())
            return;

#ifdef _WIN32
        // The address alone identifies the module; no name lookup is involved.
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            reinterpret_cast<LPCWSTR>(this), &self);
#else
        // Re-opening our own file by path with RTLD_NODELETE pins it in the loader's namespace.
        Dl_info info = {};
        if (dladdr(reinterpret_cast<void*>(this), &info) != 0 && info.dli_fname != nullptr)
            dlopen(info.dli_fname, RTLD_NOW | RTLD_NODELETE);
#endif
    }

    static bool PinningDisabled()
    {
#ifdef _WIN32
        // The return value is the length of the value: non-zero for any non-empty one, whatever
        // fits into the buffer.
        char value[2];
        return GetEnvironmentVariableA("TINYSTEAM_NOPIN", value, sizeof value) != 0;
#else
        const char* value = std::getenv("TINYSTEAM_NOPIN");
        return value != nullptr && value[0] != '\0';
#endif
    }
};

const ModulePin g_modulePin;
}
