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
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>

#include "steamworks.h"

#if defined(_WIN32)
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace
{

std::atomic<int32_t> g_pipe{0};
std::atomic<int32_t> g_user{0};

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
    return user != 0 && user == g_user.load(std::memory_order_acquire)
        && pipe == g_pipe.load(std::memory_order_acquire);
}

// The struct the core fills in for a callback lines up with the one the shim gets.
static_assert(offsetof(TinySteamCallbackMsg, user) == offsetof(CallbackMsg_t, m_hSteamUser)
    && offsetof(TinySteamCallbackMsg, id) == offsetof(CallbackMsg_t, m_iCallback)
    && offsetof(TinySteamCallbackMsg, payload) == offsetof(CallbackMsg_t, m_pubParam)
    && offsetof(TinySteamCallbackMsg, size) == offsetof(CallbackMsg_t, m_cubParam),
    "TinySteamCallbackMsg must mirror CallbackMsg_t");

// One object serves every version of an interface whose history is a row of appended methods: a
// caller built against an older header reaches the same methods through the leading slots of the
// vtable. Valve's own client works the same way; the ranges below are those sets, cut off at the
// version this header declares. SteamGameServer016 is the exception: its vtable is not an
// extension of the others', so it gets an object of its own (CSteamGameServer016). Anything newer
// or malformed is refused, and the request is logged.
bool IsInterfaceVersion(const char* version, const char* name, int oldest, int newest)
{
    if (version == nullptr)
        return false;

    const size_t length = strlen(name);
    if (strncmp(version, name, length) != 0)
        return false;

    const char* digits = version + length;
    if (digits[0] < '0' || digits[0] > '9' || digits[1] < '0' || digits[1] > '9'
        || digits[2] < '0' || digits[2] > '9' || digits[3] != '\0')
        return false;

    const int number = (digits[0] - '0') * 100 + (digits[1] - '0') * 10 + (digits[2] - '0');
    return number >= oldest && number <= newest;
}

bool IsSteamClientVersion(const char* version) { return IsInterfaceVersion(version, "SteamClient", 6, 23); }
bool IsGameServerVersion(const char* version) { return IsInterfaceVersion(version, "SteamGameServer", 2, 16); }
bool IsGameServer016Version(const char* version) { return IsInterfaceVersion(version, "SteamGameServer", 16, 16); }
bool IsUtilsVersion(const char* version) { return IsInterfaceVersion(version, "SteamUtils", 1, 11); }

// What the shim asked for, and whether it was served.
void LogInterfaceRequest(const char* version, bool served)
{
    char line[160];
    std::snprintf(line, sizeof line, "shim asks for \"%s\": %s", version != nullptr ? version : "(null)",
        served ? "served" : "not available");
    TinySteam_Log(line);
}

// The three objects live as long as the process, like the interfaces of Valve's client.
class CSteamUtils final : public ISteamUtils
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
    SteamAPICall_t CheckFileSignature(const char*)override { return k_ECheckFileSignatureNoSignaturesFoundForThisFile; }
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
        memcpy(pchOutFilteredText, pchInputMessage ? pchInputMessage : "", length);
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
    bool IsRunningUnderProton() override { return false; }
};

// The methods that SteamGameServer015 and SteamGameServer016 have in common, written once. Both
// interface classes declare them with the same signatures, so one set of overrides serves either:
// instantiated for one of the two, each override lands in that interface's slot for its method.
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
    void SetAdvertiseServerActive(bool bActive)override { TinySteam_GS_SetAdvertiseServerActive(bActive ? 1 : 0); }

    // Servers do not hand out session tickets through this module.
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket, const SteamNetworkingIdentity*) override
    {
        if (pcbTicket)
            *pcbTicket = 0;
        return k_HAuthTicketInvalid;
    }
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
    SteamIPAddress_t GetPublicIP() override
    {
        static_assert(sizeof(SteamIPAddress_t) == sizeof(TinySteamIPAddress), "TinySteamIPAddress must mirror SteamIPAddress_t");
        static_assert(offsetof(SteamIPAddress_t, m_eType) == offsetof(TinySteamIPAddress, type), "TinySteamIPAddress must mirror SteamIPAddress_t");

        SteamIPAddress_t address;
        TinySteam_GS_GetPublicIP(reinterpret_cast<TinySteamIPAddress*>(&address));
        return address;
    }
    bool HandleIncomingPacket(const void* pData, int cbData, uint32 srcIP, uint16 srcPort) override
    {
        return TinySteam_GS_HandleIncomingPacket(pData, cbData, srcIP, srcPort) != 0;
    }
    int GetNextOutgoingPacket(void* pOut, int cbMaxOut, uint32* pNetAdr, uint16* pPort) override
    {
        return TinySteam_GS_GetNextOutgoingPacket(pOut, cbMaxOut, pNetAdr, pPort);
    }

    // In 015 these follow the deprecated connect and disconnect, in 016 RestrictPlayersToSteamClan.
    CSteamID CreateUnauthenticatedUserConnection() override { return SteamIDFrom(TinySteam_GS_CreateUnauthenticatedUserConnection()); }
    bool BUpdateUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 uScore) override
    {
        return TinySteam_GS_BUpdateUserData(steamIDUser.ConvertToUint64(), pchPlayerName, uScore) != 0;
    }
};

// SteamGameServer002 to 015: the common methods, then the clan calls, the deprecated connect and
// disconnect, and the deprecated heartbeat controls that end the 015 vtable.
class CSteamGameServer final : public CSteamGameServerMethods<ISteamGameServer>
{
public:
    SteamAPICall_t AssociateWithClan(CSteamID)override { return k_uAPICallInvalid; }
    SteamAPICall_t ComputeNewPlayerCompatibility(CSteamID)override { return k_uAPICallInvalid; }
    bool SendUserConnectAndAuthenticate_DEPRECATED(uint32 unIPClient, const void* pvAuthBlob, uint32 cubAuthBlobSize, CSteamID* pSteamIDUser) override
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
    void SendUserDisconnect_DEPRECATED(CSteamID steamIDUser)override { TinySteam_GS_SendUserDisconnect(steamIDUser.ConvertToUint64()); }
    void SetMasterServerHeartbeatInterval_DEPRECATED(int iHeartbeatInterval)override { TinySteam_GS_SetMasterServerHeartbeatInterval(iHeartbeatInterval); }
    void ForceMasterServerHeartbeat_DEPRECATED() override { TinySteam_GS_ForceMasterServerHeartbeat(); }
};

// SteamGameServer016: 39 slots.
// The first 36 are SteamGameServer015's, in the same order. Then the vtable goes its own way: the
// deprecated AssociateWithClan, ComputeNewPlayerCompatibility, SendUserConnectAndAuthenticate,
// SendUserDisconnect and the two heartbeat methods are gone, RestrictPlayersToSteamClan is new,
// and CreateUnauthenticatedUserConnection and BUpdateUserData follow it. A caller built against
// 016 must not be handed the object above: past GetNextOutgoingPacket it would reach other
// methods than it asked for.
class CSteamGameServer016 final : public CSteamGameServerMethods<ISteamGameServer016>
{
public:
    // The real client queues a job for this and reports through a call result. None are produced
    // here, so the request is granted and goes no further.
    bool RestrictPlayersToSteamClan(CSteamID)override { return true; }
};

// Plain objects with nothing to construct; defined here because CSteamClient hands out their addresses.
CSteamUtils g_utils;
CSteamGameServer g_gameServer;
CSteamGameServer016 g_gameServer016;

class CSteamClient final : public ISteamClient
{
public:
    HSteamPipe CreateSteamPipe() override { return 0; }        // no IPC pipe to a Steam client exists here

    bool BReleaseSteamPipe(HSteamPipe hSteamPipe)override
    {
        if (hSteamPipe == 0 || hSteamPipe != g_pipe.load())
            return false;

        // The pipe is the session. A shim that lets go of the pipe without releasing its user
        // still gets the session ended, or the next CreateLocalUser would find it taken.
        const int32_t user = g_user.exchange(0);
        if (user != 0)
            TinySteam_ReleaseUser(hSteamPipe, user);

        g_pipe.store(0);
        return true;
    }

    HSteamUser ConnectToGlobalUser(HSteamPipe)override { return 0; }    // needs a running Steam client

    HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe, EAccountType eAccountType) override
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

        g_pipe.store(pipe);
        g_user.store(user);
        *phSteamPipe = pipe;
        return user;
    }

    void ReleaseUser(HSteamPipe hSteamPipe, HSteamUser hUser) override
    {
        if (!OwnsSession(hUser, hSteamPipe))
            return;
        TinySteam_ReleaseUser(hSteamPipe, hUser);
        g_user.store(0);
    }

    ISteamGameServer* GetISteamGameServer(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) override
    {
        ISteamGameServer* result = GameServerFor(hSteamUser, hSteamPipe, pchVersion);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }

    ISteamUtils* GetISteamUtils(HSteamPipe hSteamPipe, const char* pchVersion) override
    {
        ISteamUtils* result = UtilsFor(hSteamPipe, pchVersion);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }

    void* GetISteamGenericInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) override
    {
        // The SDK shim fetches the game server itself, and SteamUtils, through this one.
        void* result = nullptr;
        if (IsGameServerVersion(pchVersion))
            result = GameServerFor(hSteamUser, hSteamPipe, pchVersion);
        else if (IsUtilsVersion(pchVersion))
            result = UtilsFor(hSteamPipe, pchVersion);

        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }

    void SetLocalIPBinding(const SteamIPAddress_t&, uint16)override {}
    ISteamUser* GetISteamUser(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamFriends* GetISteamFriends(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamMatchmaking* GetISteamMatchmaking(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamMatchmakingServers* GetISteamMatchmakingServers(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamUserStats* GetISteamUserStats(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamGameServerStats* GetISteamGameServerStats(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamApps* GetISteamApps(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamNetworking* GetISteamNetworking(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamRemoteStorage* GetISteamRemoteStorage(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamScreenshots* GetISteamScreenshots(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    void RunFrame() override {}
    uint32 GetIPCCallCount() override { return 0; }
    void SetWarningMessageHook(SteamAPIWarningMessageHook_t)override {}
    bool BShutdownIfAllPipesClosed() override { return true; }
    ISteamHTTP* GetISteamHTTP(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamController* GetISteamController(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamUGC* GetISteamUGC(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamMusic* GetISteamMusic(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamHTMLSurface* GetISteamHTMLSurface(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    void DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess(void (*)())override {}
    void DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess(void (*)())override {}
    void Set_SteamAPI_CCheckCallbackRegisteredInProcess(SteamAPI_CheckCallbackRegistered_t)override {}
    ISteamInventory* GetISteamInventory(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamVideo* GetISteamVideo(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamParentalSettings* GetISteamParentalSettings(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamInput* GetISteamInput(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamParties* GetISteamParties(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    ISteamRemotePlay* GetISteamRemotePlay(HSteamUser, HSteamPipe, const char*)override { return nullptr; }
    void DestroyAllInterfaces() override {}

private:
    // The lookups themselves; the public methods log what was asked for.
    static ISteamGameServer* GameServerFor(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        if (!OwnsSession(hSteamUser, hSteamPipe) || !IsGameServerVersion(pchVersion))
        {
            return nullptr;
        }

        // SteamGameServer016 has the vtable of its own class. The SDK declares this lookup as
        // handing out ISteamGameServer whatever the version asked for, and the caller reads the
        // pointer through the header it was built against - the version it named.
        return IsGameServer016Version(pchVersion) ? reinterpret_cast<ISteamGameServer*>(&g_gameServer016) : &g_gameServer;
    }

    static ISteamUtils* UtilsFor(HSteamPipe hSteamPipe, const char* pchVersion)
    {
        // Pipe 0 is never a pipe, and is what the session leaves behind when it is released.
        return hSteamPipe != 0 && hSteamPipe == g_pipe.load() && IsUtilsVersion(pchVersion) ? &g_utils : nullptr;
    }
};

CSteamClient g_client;

} // namespace

// ---------------------------------------------------------------------------------------
// The exports steam_api64.dll / libsteam_api.so resolve from steamclient
// ---------------------------------------------------------------------------------------

#if defined(_WIN32)
#define TINYSTEAM_EXPORT extern "C" __declspec(dllexport)
#else
#define TINYSTEAM_EXPORT extern "C" __attribute__((visibility("default")))
#endif

TINYSTEAM_EXPORT void* CreateInterface(const char* pchVersion, int* pReturnCode)
{
    void* result = nullptr;
    if (TinySteam_AbiVersion() == TINYSTEAM_ABI_VERSION && IsSteamClientVersion(pchVersion))
        result = &g_client;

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
    ModulePin()
    {
        if (PinningDisabled())
            return;

#if defined(_WIN32)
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
#if defined(_WIN32)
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
