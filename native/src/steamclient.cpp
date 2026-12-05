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

class CSteamGameServer final : public ISteamGameServer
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
    void SetGameData(const char*)override {}
    void SetRegion(const char*)override {}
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
    SteamAPICall_t AssociateWithClan(CSteamID)override { return k_uAPICallInvalid; }
    SteamAPICall_t ComputeNewPlayerCompatibility(CSteamID)override { return k_uAPICallInvalid; }
    bool SendUserConnectAndAuthenticate_DEPRECATED(uint32 unIPClient, const void* pvAuthBlob, uint32 cubAuthBlobSize, CSteamID* pSteamIDUser) override
    {
        uint64_t steamID = 0;
        const bool accepted = TinySteam_GS_SendUserConnectAndAuthenticate(unIPClient, pvAuthBlob, cubAuthBlobSize, &steamID) != 0;
        if (pSteamIDUser)
            *pSteamIDUser = SteamIDFrom(steamID);
        return accepted;
    }
    CSteamID CreateUnauthenticatedUserConnection() override { return SteamIDFrom(TinySteam_GS_CreateUnauthenticatedUserConnection()); }
    void SendUserDisconnect_DEPRECATED(CSteamID steamIDUser)override { TinySteam_GS_SendUserDisconnect(steamIDUser.ConvertToUint64()); }
    bool BUpdateUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 uScore) override
    {
        return TinySteam_GS_BUpdateUserData(steamIDUser.ConvertToUint64(), pchPlayerName, uScore) != 0;
    }
    void SetMasterServerHeartbeatInterval_DEPRECATED(int)override {}
    void ForceMasterServerHeartbeat_DEPRECATED() override { TinySteam_GS_ForceMasterServerHeartbeat(); }
};

// Plain objects with nothing to construct; defined here because CSteamClient hands out their addresses.
CSteamUtils g_utils;
CSteamGameServer g_gameServer;

class CSteamClient final : public ISteamClient
{
public:
    HSteamPipe CreateSteamPipe() override { return 0; }        // no IPC pipe to a Steam client exists here
    bool BReleaseSteamPipe(HSteamPipe hSteamPipe)override { return hSteamPipe == g_pipe.load(); }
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
        return OwnsSession(hSteamUser, hSteamPipe) && pchVersion != nullptr
            && strcmp(pchVersion, STEAMGAMESERVER_INTERFACE_VERSION) == 0 ? &g_gameServer : nullptr;
    }

    ISteamUtils* GetISteamUtils(HSteamPipe hSteamPipe, const char* pchVersion) override
    {
        return hSteamPipe == g_pipe.load() && pchVersion != nullptr && strcmp(pchVersion, STEAMUTILS_INTERFACE_VERSION) == 0
            ? &g_utils : nullptr;
    }

    void* GetISteamGenericInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) override
    {
        // The SDK shim fetches the game server itself, and SteamUtils, through this one.
        if (pchVersion == nullptr)
            return nullptr;
        if (strcmp(pchVersion, STEAMGAMESERVER_INTERFACE_VERSION) == 0)
            return GetISteamGameServer(hSteamUser, hSteamPipe, pchVersion);
        if (strcmp(pchVersion, STEAMUTILS_INTERFACE_VERSION) == 0)
            return GetISteamUtils(hSteamPipe, pchVersion);
        return nullptr;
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
};

CSteamClient g_client;

// SteamClient018 to 023 only appended interface getters, so the 023 object answers all of them.
bool IsSupportedSteamClientVersion(const char* version)
{
    static const char* const supported[] = {
        "SteamClient017", "SteamClient018", "SteamClient019", "SteamClient020", "SteamClient021", "SteamClient022",
        STEAMCLIENT_INTERFACE_VERSION,
    };
    for (const char* candidate : supported)
    {
        if (strcmp(version, candidate) == 0)
            return true;
    }
    return false;
}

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
    if (pchVersion != nullptr && TinySteam_AbiVersion() == TINYSTEAM_ABI_VERSION && IsSupportedSteamClientVersion(pchVersion))
        result = &g_client;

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
// into one library, brings the DllMain of its own on Windows.
struct ModulePin
{
    ModulePin()
    {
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
};

const ModulePin g_modulePin;
}
