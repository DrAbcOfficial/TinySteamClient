/*
 * TinySteamCore - the C ABI of the .NET core inside TinySteamClient.
 *
 * The core is Native AOT code that talks to Steam through SteamKit, linked into the same library as
 * its user (steamclient64.dll / steamclient.so). This header is its complete native surface: plain
 * functions with integer and pointer arguments, nothing that depends on a C++ compiler. The C++
 * wrapper in native/ builds the Steamworks interface objects on top of it, so every C++ calling
 * convention stays with the compiler.
 *
 * Every function may be called from any thread and never raises. A game server session is created by
 * TinySteam_CreateLocalUser and identified by the (pipe, user) pair it hands out. The TinySteam_GS_*
 * functions act on that session and answer neutrally while there is none.
 */

#ifndef TINYSTEAM_H
#define TINYSTEAM_H

/* Plain C as much as C++: the C++ spellings clang-tidy would put in place of the C ones below have
   no room here. */
/* NOLINTBEGIN(modernize-deprecated-headers,modernize-use-using) */
#include <stdint.h>

/* TINYSTEAM_STATIC: the core is linked into the library, so its functions are neither imported
   nor exported. The other spellings are for a core built as a library of its own.

   On 32-bit Windows the Native AOT compiler exports UnmanagedCallersOnly functions as __stdcall
   (_Name@bytes); declaring them the same way here makes the wrapper link against exactly those.
   _M_IX86 is MSVC's spelling, __i386__ and _X86_ the ones of the other toolchains. */
#if defined(_WIN32) && (defined(_M_IX86) || defined(__i386__) || defined(_X86_))
#define TINYSTEAM_CONV __stdcall
#else
#define TINYSTEAM_CONV
#endif

#ifdef TINYSTEAM_STATIC
#define TINYSTEAM_API
#elif defined(_WIN32)
#if defined(TINYSTEAM_CORE_EXPORTS)
#define TINYSTEAM_API __declspec(dllexport)
#else
#define TINYSTEAM_API __declspec(dllimport)
#endif
#else
#define TINYSTEAM_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Bump whenever a function is added, removed or changes signature. */
#define TINYSTEAM_ABI_VERSION 3

/* EAccountType values TinySteam_CreateLocalUser accepts. */
#define TINYSTEAM_ACCOUNT_GAME_SERVER 3
#define TINYSTEAM_ACCOUNT_ANON_GAME_SERVER 4

/* Version of this ABI; a wrapper built against another value must refuse to run. */
TINYSTEAM_API uint32_t TINYSTEAM_CONV TinySteam_AbiVersion(void);

/* Appends a line to the core's log (TINYSTEAM_LOG); a no-op when logging is off. */
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_Log(const char* message);

/* ------------------------------------------------------------------------------- ISteamClient */

/*
 * Starts the game server session and reports its pipe. Returns hSteamUser, or 0 when the account
 * type is not a game server or a session already exists. Nothing here talks to Steam yet.
 */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_CreateLocalUser(int32_t* outPipe, int32_t accountType);

/* Ends the session: logs off from Steam and forgets everything the engine told us. */
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_ReleaseUser(int32_t pipe, int32_t user);

/* 1 while a game server session exists for this (pipe, user) pair. */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_HasGameServer(int32_t pipe, int32_t user);

/* -------------------------------------------------------------------------------- callbacks */

typedef struct TinySteamCallbackMsg
{
    int32_t user;      /* hSteamUser the callback belongs to */
    int32_t id;        /* k_iCallback, e.g. 101 for SteamServersConnected_t */
    void* payload;     /* the callback struct, of `size` bytes */
    int32_t size;
} TinySteamCallbackMsg;

/*
 * 1 when a callback was fetched for this pipe. The payload stays valid until the matching
 * TinySteam_FreeLastCallback, which the SDK shim issues right after dispatching.
 */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_BGetCallback(int32_t pipe, TinySteamCallbackMsg* message);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_FreeLastCallback(int32_t pipe);

/* ------------------------------------------------------------------------ ISteamGameServer */

/*
 * Booleans are int32_t (0 / 1). Every IPv4 value - unIP, unIPClient, srcIP, *pNetAdr - is in host
 * byte order, like SteamIPAddress_t::m_unIPv4, which is how the engine passes addresses on.
 */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_InitGameServer(
    uint32_t unIP, uint16_t usGamePort, uint16_t usQueryPort, uint32_t unFlags, uint32_t nGameAppId,
    const char* pchVersionString); /* usQueryPort 0xFFFF means shared */

/*
 * The description of the server, as the server browser shows it. The core keeps as many bytes of
 * each as the real client does; a change is reported with the next heartbeat. An empty product,
 * game description or server name is ignored.
 */
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetProduct(const char* pszProduct);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetGameDescription(const char* pszGameDescription);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetModDir(const char* pszModDir);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetDedicatedServer(int32_t bDedicated);

/* A login token cannot be redeemed by this core; both calls end in an anonymous logon. */
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_LogOn(const char* pszToken);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_LogOnAnonymous(void);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_LogOff(void);

TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_BLoggedOn(void);
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_BSecure(void);
TINYSTEAM_API uint64_t TINYSTEAM_CONV TinySteam_GS_GetSteamID(void); /* 0 until logged on */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_WasRestartRequested(void);

TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetMaxPlayerCount(int32_t cPlayersMax);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetBotPlayerCount(int32_t cBotplayers);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetServerName(const char* pszServerName);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetMapName(const char* pszMapName);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetPasswordProtected(int32_t bPasswordProtected);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetSpectatorPort(uint16_t unSpectatorPort);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetSpectatorServerName(const char* pszSpectatorServerName);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_ClearAllKeyValues(void);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetKeyValue(const char* pKey, const char* pValue);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetGameTags(const char* pchGameTags);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetGameData(const char* pchGameData);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetRegion(const char* pszRegion);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetAdvertiseServerActive(int32_t bActive);

/* Returns EBeginAuthSessionResult; the verdict arrives as ValidateAuthTicketResponse_t (143). */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_BeginAuthSession(const void* pAuthTicket, int32_t cbAuthTicket, uint64_t steamID);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_EndAuthSession(uint64_t steamID);
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_RequestUserGroupStatus(uint64_t steamIDUser, uint64_t steamIDGroup);

/* Same layout as Steamworks SteamIPAddress_t: m_unIPv4 (host order) or m_rgubIPv6, then m_eType. */
typedef struct TinySteamIPAddress
{
    uint8_t ipv6[16];
    int32_t type;
} TinySteamIPAddress;

TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_GetPublicIP(TinySteamIPAddress* outAddress);

/*
 * Server browser traffic. srcIP / *pNetAdr are IPv4 in host byte order; srcPort / *pPort are
 * passed on exactly as the engine hands them over, so a reply goes back to the sender the same
 * way its request arrived.
 */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_HandleIncomingPacket(const void* pData, int32_t cbData, uint32_t srcIP, uint16_t srcPort);
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_GetNextOutgoingPacket(void* pOut, int32_t cbMaxOut, uint32_t* pNetAdr, uint16_t* pPort);

/*
 * The GoldSrc / Source engine connect blob. Returns 0, and leaves *pSteamIDUser at 0, when
 * rejected. pSteamIDUser may be NULL, as the engine's may be: a blob whose certificate is at
 * fault is then reported through GSClientDeny_t, which is what the real client does when it was
 * given no SteamID to fill in.
 */
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_SendUserConnectAndAuthenticate(
    uint32_t unIPClient, const void* pvAuthBlob, uint32_t cubAuthBlobSize, uint64_t* pSteamIDUser);
TINYSTEAM_API uint64_t TINYSTEAM_CONV TinySteam_GS_CreateUnauthenticatedUserConnection(void);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SendUserDisconnect(uint64_t steamID);
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_GS_BUpdateUserData(uint64_t steamID, const char* pchPlayerName, uint32_t uScore);

/* The heartbeat interval in seconds; a negative one is the default of 300. */
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_SetMasterServerHeartbeatInterval(int32_t seconds);
TINYSTEAM_API void TINYSTEAM_CONV TinySteam_GS_ForceMasterServerHeartbeat(void);

/* ---------------------------------------------------------------------------- ISteamUtils */

TINYSTEAM_API uint32_t TINYSTEAM_CONV TinySteam_Utils_GetSecondsSinceAppActive(void);
TINYSTEAM_API uint32_t TINYSTEAM_CONV TinySteam_Utils_GetSecondsSinceComputerActive(void);
TINYSTEAM_API int32_t TINYSTEAM_CONV TinySteam_Utils_GetConnectedUniverse(void); /* EUniverse */
TINYSTEAM_API uint32_t TINYSTEAM_CONV TinySteam_Utils_GetServerRealTime(void);
TINYSTEAM_API const char* TINYSTEAM_CONV TinySteam_Utils_GetIPCountry(void); /* valid for the life of the core */
TINYSTEAM_API uint8_t TINYSTEAM_CONV TinySteam_Utils_GetCurrentBatteryPower(void);
TINYSTEAM_API uint32_t TINYSTEAM_CONV TinySteam_Utils_GetAppID(void);
TINYSTEAM_API const char* TINYSTEAM_CONV TinySteam_Utils_GetSteamUILanguage(void); /* valid for the life of the core */

#ifdef __cplusplus
}
#endif

/* NOLINTEND(modernize-deprecated-headers,modernize-use-using) */

#endif
