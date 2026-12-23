// steamclient.cpp - the steamclient64.dll / steamclient.so that the Steamworks SDK shim loads.
//
// Two halves meet here. The Steamworks interface objects are laid out by the compiler from the
// SDK's declarations (steamworks.h) and organized by interface family in session_state.h,
// steam_utils.h, steam_gameserver.h, steam_legacy_stubs.h and steam_client.h. This file holds the
// singleton registry, session transitions, C ABI exports and load-time module pinning.
// All behaviour lives in TinySteamCore (TinySteamClient.csproj, .NET Native AOT), reached through
// the C ABI in tinysteam.h.

#include "session_state.h"
#include "steam_client.h"
#include "steam_gameserver.h"
#include "steam_legacy_stubs.h"
#include "steam_utils.h"

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>

#ifdef _WIN32
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace tinysteam::detail
{

std::atomic<uint64_t> g_session{0};

namespace
{

// Plain objects with nothing to construct; constinit guarantees zero dynamic initialization.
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

void* FixedSingleton(const char* name)
{
    if (IsVersion(name, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION))
        return &g_masterServerUpdater;
    if (IsVersion(name, STEAMUSER016_INTERFACE_VERSION))
        return &g_user016;
    if (IsVersion(name, STEAMGAMESERVERSTATS001_INTERFACE_VERSION))
        return &g_gameServerStats001;
    if (IsVersion(name, STEAMAPPS005_INTERFACE_VERSION))
        return &g_apps005;
    if (IsVersion(name, STEAMNETWORKING005_INTERFACE_VERSION))
        return &g_networking005;
    if (IsVersion(name, STEAMHTTP002_INTERFACE_VERSION))
        return &g_http002;
    return nullptr;
}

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

void* FixedInterfaceFor(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion, const char* expected)
{
    return OwnsSession(hSteamUser, hSteamPipe) && IsVersion(pchVersion, expected) ? FixedSingleton(expected) : nullptr;
}

void* FixedInterfaceAny(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion)
{
    return OwnsSession(hSteamUser, hSteamPipe) ? FixedSingleton(pchVersion) : nullptr;
}

bool ReleasePipe(HSteamPipe hSteamPipe)
{
    if (hSteamPipe == 0)
        return false;

    uint64_t current = g_session.load(std::memory_order_acquire);
    while (SessionPipe(current) == hSteamPipe)
    {
        if (g_session.compare_exchange_weak(current, 0, std::memory_order_acq_rel, std::memory_order_acquire))
        {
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

} // namespace tinysteam::detail

namespace
{
// The SDK shim FreeLibrary()s / dlclose()s steamclient when the game server shuts down and loads it
// again on the next start. The .NET runtime cannot be unloaded, so this module stays mapped for the
// life of the process instead; the next load simply returns the same module. Pinning happens lazily
// on the first exported API call rather than inside DllMain / static constructors so Windows never
// calls GetModuleHandleExW under the OS loader lock, and POSIX uses RTLD_NOLOAD so a relative path
// is never re-resolved or loaded a second time.
std::atomic<bool> g_modulePinAttempted{false};

bool PinningDisabled() noexcept
{
#ifdef _WIN32
    char value[2];
    return GetEnvironmentVariableA("TINYSTEAM_NOPIN", value, sizeof value) != 0;
#else
    const char* value = std::getenv("TINYSTEAM_NOPIN");
    return value != nullptr && value[0] != '\0';
#endif
}

void PinModuleOnce() noexcept
{
    if (g_modulePinAttempted.load(std::memory_order_relaxed))
        return;
    if (g_modulePinAttempted.exchange(true, std::memory_order_acq_rel))
        return;
    if (PinningDisabled())
        return;

#ifdef _WIN32
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
        reinterpret_cast<LPCWSTR>(&g_modulePinAttempted), &self);
#else
    Dl_info info = {};
    if (dladdr(reinterpret_cast<void*>(&g_modulePinAttempted), &info) != 0 && info.dli_fname != nullptr)
        (void)dlopen(info.dli_fname, RTLD_NOW | RTLD_NOLOAD | RTLD_NODELETE);
#endif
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
    PinModuleOnce();

    void* result = nullptr;
    if (TinySteam_AbiVersion() == TINYSTEAM_ABI_VERSION)
    {
        if (tinysteam::detail::IsSteamClientVersion(pchVersion))
            result = tinysteam::detail::ClientFor(pchVersion);
        else if (tinysteam::detail::IsMasterServerUpdaterVersion(pchVersion))
            result = &tinysteam::detail::g_masterServerUpdater;
    }

    tinysteam::detail::LogInterfaceRequest(pchVersion, result != nullptr);

    if (pReturnCode != nullptr)
        *pReturnCode = result != nullptr ? 0 : -1;    // IFACE_OK / IFACE_FAILED
    return result;
}

TINYSTEAM_EXPORT int Steam_BGetCallback(HSteamPipe hSteamPipe, CallbackMsg_t* pCallbackMsg)
{
    PinModuleOnce();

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
    PinModuleOnce();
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
    PinModuleOnce();
    char line[160];
    (void)std::snprintf(line, sizeof line, "shim reports \"%s\" missing on pipe %d",
        pchVersionToService != nullptr ? pchVersionToService : "(null)", hSteamPipe);
    TinySteam_Log(line);
}

// Whether CreateInterface above knows the name.
TINYSTEAM_EXPORT int Steam_IsKnownInterface(const char* pchVersion)
{
    return tinysteam::detail::IsSteamClientVersion(pchVersion)
        || tinysteam::detail::IsMasterServerUpdaterVersion(pchVersion) ? 1 : 0;
}
