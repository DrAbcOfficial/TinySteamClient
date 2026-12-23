// session_state.h - atomic (pipe, user) ownership, interface version parsing, and logging helpers.

#ifndef TINYSTEAM_NATIVE_SESSION_STATE_H
#define TINYSTEAM_NATIVE_SESSION_STATE_H

#include "tinysteam.h"
#include "steamworks.h"

#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string_view>

namespace tinysteam::detail
{

static_assert(std::endian::native == std::endian::little, "TinySteamClient requires a little-endian host");

// The struct the core fills in for a callback lines up with the one the shim gets.
static_assert(offsetof(TinySteamCallbackMsg, user) == offsetof(CallbackMsg_t, m_hSteamUser)
    && offsetof(TinySteamCallbackMsg, id) == offsetof(CallbackMsg_t, m_iCallback)
    && offsetof(TinySteamCallbackMsg, payload) == offsetof(CallbackMsg_t, m_pubParam)
    && offsetof(TinySteamCallbackMsg, size) == offsetof(CallbackMsg_t, m_cubParam),
    "TinySteamCallbackMsg must mirror CallbackMsg_t");

// Defined in steamclient.cpp: the (pipe, user) pair of the one active session packed into one 64-bit atomic.
extern std::atomic<uint64_t> g_session;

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
inline CSteamID SteamIDFrom(uint64_t value)
{
    CSteamID steamID;
    steamID.SetFromUint64(value);
    return steamID;
}

// True for the (user, pipe) pair of the one game server session this module handed out.
inline bool OwnsSession(HSteamUser user, HSteamPipe pipe)
{
    return user != 0 && pipe != 0
        && g_session.load(std::memory_order_acquire) == PackSession(pipe, user);
}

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
inline void LogInterfaceRequest(const char* version, bool served)
{
    char line[160];
    (void)std::snprintf(line, sizeof line, "shim asks for \"%s\": %s", version != nullptr ? version : "(null)",
        served ? "served" : "not available");
    TinySteam_Log(line);
}

} // namespace tinysteam::detail

#endif
