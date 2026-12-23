// steam_client.h - ISteamClient (006 to 023) implementations.

#ifndef TINYSTEAM_NATIVE_STEAM_CLIENT_H
#define TINYSTEAM_NATIVE_STEAM_CLIENT_H

#include "session_state.h"

namespace tinysteam::detail
{

// Interface registry and session operations implemented in steamclient.cpp.
ISteamGameServer* GameServerFor(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion);
ISteamUtils* UtilsFor(HSteamPipe hSteamPipe, const char* pchVersion);
void* FixedInterfaceFor(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion, const char* expected);
void* FixedInterfaceAny(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion);
bool ReleasePipe(HSteamPipe hSteamPipe);
HSteamUser CreateSessionUser(HSteamPipe* phSteamPipe, EAccountType eAccountType);
void ReleaseSessionUser(HSteamPipe hSteamPipe, HSteamUser hUser);

// What SteamClient008 to 023 declare alike, written once for each of their classes: the pipe and
// the user, and the accessors with the signature every version gives them. As with the game
// servers, a class that does not declare one of these never reaches it through its vtable.
// That is why none of them says override: each version declares its own subset.
// NOLINTBEGIN(modernize-use-override,cppcoreguidelines-explicit-virtual-functions)
template<class Interface>
class CSteamClientMethods : public Interface
{
public:
    using Interface::CreateLocalUser;
    using Interface::SetLocalIPBinding;

    HSteamPipe CreateSteamPipe() { return 0; }
    bool BReleaseSteamPipe(HSteamPipe hSteamPipe) { return ReleasePipe(hSteamPipe); }
    HSteamUser ConnectToGlobalUser(HSteamPipe) { return 0; }
    HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe, EAccountType eAccountType)
    {
        return CreateSessionUser(phSteamPipe, eAccountType);
    }
    void ReleaseUser(HSteamPipe hSteamPipe, HSteamUser hUser) { ReleaseSessionUser(hSteamPipe, hUser); }

    ISteamGameServer* GetISteamGameServer(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        ISteamGameServer* result = GameServerFor(hSteamUser, hSteamPipe, pchVersion);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }
    ISteamUser* GetISteamUser(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterfaceFor(hSteamUser, hSteamPipe, pchVersion, STEAMUSER016_INTERFACE_VERSION);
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
        void* result = FixedInterfaceFor(hSteamUser, hSteamPipe, pchVersion, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamMasterServerUpdater*>(result);
    }
    void* GetISteamGenericInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = nullptr;
        if (IsGameServerVersion(pchVersion))
            result = GameServerFor(hSteamUser, hSteamPipe, pchVersion);
        else if (IsUtilsVersion(pchVersion))
            result = UtilsFor(hSteamPipe, pchVersion);
        else
            result = FixedInterfaceAny(hSteamUser, hSteamPipe, pchVersion);

        LogInterfaceRequest(pchVersion, result != nullptr);
        return result;
    }
    ISteamGameServerStats* GetISteamGameServerStats(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterfaceFor(hSteamUser, hSteamPipe, pchVersion, STEAMGAMESERVERSTATS001_INTERFACE_VERSION);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamGameServerStats*>(result);
    }
    ISteamApps* GetISteamApps(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterfaceFor(hSteamUser, hSteamPipe, pchVersion, STEAMAPPS005_INTERFACE_VERSION);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamApps*>(result);
    }
    ISteamNetworking* GetISteamNetworking(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterfaceFor(hSteamUser, hSteamPipe, pchVersion, STEAMNETWORKING005_INTERFACE_VERSION);
        LogInterfaceRequest(pchVersion, result != nullptr);
        return static_cast<ISteamNetworking*>(result);
    }
    ISteamHTTP* GetISteamHTTP(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
    {
        void* result = FixedInterfaceFor(hSteamUser, hSteamPipe, pchVersion, STEAMHTTP002_INTERFACE_VERSION);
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

// SteamClient006, 21 slots.
class CSteamClient006 final : public CSteamClientMethods<ISteamClient006>
{
public:
    HSteamUser CreateGlobalUser(HSteamPipe* phSteamPipe) override
    {
        return CreateSessionUser(phSteamPipe, k_EAccountTypeIndividual);
    }
    HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe) override { return CreateSessionUser(phSteamPipe, k_EAccountTypeGameServer); }
    void* GetIVAC(HSteamUser) override { return nullptr; }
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

// SteamClient007, 22 slots.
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

} // namespace tinysteam::detail

#endif
