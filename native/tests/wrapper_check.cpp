// wrapper_check.cpp - offline unit tests for the C++ wrapper (native/src/steamclient.cpp) linked
// against in-process stubs of the TinySteam_* C ABI. Verifies interface lookup, CheckFileSignature,
// FilterText (including overlapping in-place buffers), exports, and atomic session lifecycle.

#include "tinysteam.h"
#include "steamworks.h"

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <exception>
#include <thread>
#include <vector>

extern "C" {
void* CreateInterface(const char* pchVersion, int* pReturnCode);
int Steam_BGetCallback(HSteamPipe hSteamPipe, CallbackMsg_t* pCallbackMsg);
int Steam_FreeLastCallback(HSteamPipe hSteamPipe);
int Steam_GetAPICallResult(HSteamPipe hSteamPipe, SteamAPICall_t hSteamAPICall, void* pCallback, int cubCallback, int iCallbackExpected, bool* pbFailed);
void Steam_ReleaseThreadLocalMemory();
void Steam_NotifyMissingInterface(HSteamPipe hSteamPipe, const char* pchVersionToService);
int Steam_IsKnownInterface(const char* pchVersion);
}

namespace
{

std::atomic<uint32_t> g_abiVersion{TINYSTEAM_ABI_VERSION};
std::atomic<int> g_activeSession{0};
std::atomic<int> g_nextHandle{0};
std::atomic<int> g_createCalls{0};
std::atomic<int> g_releaseCalls{0};
std::atomic<int> g_freeCallbackCalls{0};
std::atomic<int> g_logCalls{0};
std::atomic<uint32_t> g_lastInitFlags{0};
std::atomic<uint32_t> g_lastInitAppId{0};
std::atomic<int32_t> g_lastMaxPlayers{-1};
std::atomic<int32_t> g_lastBotCount{-1};
std::atomic<int32_t> g_lastAdvertise{-1};
std::atomic<int> g_lastSteamIdWanted{-1};
std::atomic<uint32_t> g_mockPublicIp{0};
std::atomic<int32_t> g_mockPublicIpType{k_ESteamIPTypeIPv4};
std::atomic<int32_t> g_mockConnectAccept{0};
uint8_t g_fakePayload[4] = {1, 2, 3, 4};

int g_failed = 0;

void check(bool condition, const char* what)
{
    if (!condition)
    {
        std::printf("FAIL: %s\n", what);
        g_failed++;
    }
}

} // namespace

// ---------------------------------------------------------------------------------------
// C ABI stubs for linking tinysteam_client without the .NET runtime
// ---------------------------------------------------------------------------------------

extern "C" {

uint32_t TINYSTEAM_CONV TinySteam_AbiVersion(void) { return g_abiVersion.load(std::memory_order_relaxed); }
void TINYSTEAM_CONV TinySteam_Log(const char*) { g_logCalls.fetch_add(1, std::memory_order_relaxed); }

int32_t TINYSTEAM_CONV TinySteam_CreateLocalUser(int32_t* outPipe, int32_t accountType)
{
    if (accountType != TINYSTEAM_ACCOUNT_GAME_SERVER && accountType != TINYSTEAM_ACCOUNT_ANON_GAME_SERVER)
        return 0;

    const int handle = g_nextHandle.fetch_add(1, std::memory_order_relaxed) + 1;
    int expected = 0;
    if (!g_activeSession.compare_exchange_strong(expected, handle, std::memory_order_acq_rel))
        return 0;

    g_createCalls.fetch_add(1, std::memory_order_relaxed);
    if (outPipe != nullptr)
        *outPipe = handle;
    return handle;
}

void TINYSTEAM_CONV TinySteam_ReleaseUser(int32_t pipe, int32_t user)
{
    if (pipe <= 0 || pipe != user)
        return;

    int expected = pipe;
    if (g_activeSession.compare_exchange_strong(expected, 0, std::memory_order_acq_rel))
        g_releaseCalls.fetch_add(1, std::memory_order_relaxed);
}

int32_t TINYSTEAM_CONV TinySteam_HasGameServer(int32_t pipe, int32_t user)
{
    return pipe > 0 && pipe == user && g_activeSession.load(std::memory_order_acquire) == pipe ? 1 : 0;
}

int32_t TINYSTEAM_CONV TinySteam_BGetCallback(int32_t pipe, TinySteamCallbackMsg* message)
{
    if (pipe != 1 || message == nullptr)
        return 0;
    message->user = 1;
    message->id = 101;
    message->payload = g_fakePayload;
    message->size = sizeof g_fakePayload;
    return 1;
}

void TINYSTEAM_CONV TinySteam_FreeLastCallback(int32_t)
{
    g_freeCallbackCalls.fetch_add(1, std::memory_order_relaxed);
}

int32_t TINYSTEAM_CONV TinySteam_GS_InitGameServer(uint32_t, uint16_t, uint16_t, uint32_t unFlags, uint32_t nGameAppId, const char*)
{
    g_lastInitFlags.store(unFlags, std::memory_order_relaxed);
    g_lastInitAppId.store(nGameAppId, std::memory_order_relaxed);
    return 1;
}
void TINYSTEAM_CONV TinySteam_GS_SetProduct(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetGameDescription(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetModDir(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetDedicatedServer(int32_t) {}
void TINYSTEAM_CONV TinySteam_GS_LogOn(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_LogOnAnonymous(void) {}
void TINYSTEAM_CONV TinySteam_GS_LogOff(void) {}
int32_t TINYSTEAM_CONV TinySteam_GS_BLoggedOn(void) { return 0; }
int32_t TINYSTEAM_CONV TinySteam_GS_BSecure(void) { return 0; }
uint64_t TINYSTEAM_CONV TinySteam_GS_GetSteamID(void) { return 0; }
int32_t TINYSTEAM_CONV TinySteam_GS_WasRestartRequested(void) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_SetMaxPlayerCount(int32_t cPlayersMax)
{
    g_lastMaxPlayers.store(cPlayersMax, std::memory_order_relaxed);
}
void TINYSTEAM_CONV TinySteam_GS_SetBotPlayerCount(int32_t cBotPlayers)
{
    g_lastBotCount.store(cBotPlayers, std::memory_order_relaxed);
}
void TINYSTEAM_CONV TinySteam_GS_SetServerName(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetMapName(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetPasswordProtected(int32_t) {}
void TINYSTEAM_CONV TinySteam_GS_SetSpectatorPort(uint16_t) {}
void TINYSTEAM_CONV TinySteam_GS_SetSpectatorServerName(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_ClearAllKeyValues(void) {}
void TINYSTEAM_CONV TinySteam_GS_SetKeyValue(const char*, const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetGameTags(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetGameData(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetRegion(const char*) {}
void TINYSTEAM_CONV TinySteam_GS_SetAdvertiseServerActive(int32_t bActive)
{
    g_lastAdvertise.store(bActive, std::memory_order_relaxed);
}
int32_t TINYSTEAM_CONV TinySteam_GS_BeginAuthSession(const void*, int32_t, uint64_t) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_EndAuthSession(uint64_t) {}
int32_t TINYSTEAM_CONV TinySteam_GS_RequestUserGroupStatus(uint64_t, uint64_t) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_GetPublicIP(TinySteamIPAddress* outAddress)
{
    if (outAddress != nullptr)
    {
        std::memset(outAddress, 0, sizeof *outAddress);
        const uint32_t ip = g_mockPublicIp.load(std::memory_order_relaxed);
        std::memcpy(outAddress->ipv6, &ip, sizeof ip);
        outAddress->type = g_mockPublicIpType.load(std::memory_order_relaxed);
    }
}
int32_t TINYSTEAM_CONV TinySteam_GS_HandleIncomingPacket(const void*, int32_t, uint32_t, uint16_t) { return 0; }
int32_t TINYSTEAM_CONV TinySteam_GS_GetNextOutgoingPacket(void*, int32_t, uint32_t*, uint16_t*) { return 0; }
int32_t TINYSTEAM_CONV TinySteam_GS_SendUserConnectAndAuthenticate(uint32_t, const void*, uint32_t, uint64_t* pSteamIDUser)
{
    g_lastSteamIdWanted.store(pSteamIDUser != nullptr ? 1 : 0, std::memory_order_relaxed);
    const int32_t accept = g_mockConnectAccept.load(std::memory_order_relaxed);
    if (pSteamIDUser != nullptr)
        *pSteamIDUser = accept != 0 ? 0x011000010000002AULL : 0ULL;
    return accept;
}
uint64_t TINYSTEAM_CONV TinySteam_GS_CreateUnauthenticatedUserConnection(void) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_SendUserDisconnect(uint64_t) {}
int32_t TINYSTEAM_CONV TinySteam_GS_BUpdateUserData(uint64_t, const char*, uint32_t) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_SetMasterServerHeartbeatInterval(int32_t) {}
void TINYSTEAM_CONV TinySteam_GS_ForceMasterServerHeartbeat(void) {}
uint32_t TINYSTEAM_CONV TinySteam_Utils_GetSecondsSinceAppActive(void) { return 1; }
uint32_t TINYSTEAM_CONV TinySteam_Utils_GetSecondsSinceComputerActive(void) { return 2; }
int32_t TINYSTEAM_CONV TinySteam_Utils_GetConnectedUniverse(void) { return k_EUniversePublic; }
uint32_t TINYSTEAM_CONV TinySteam_Utils_GetServerRealTime(void) { return 3; }
const char* TINYSTEAM_CONV TinySteam_Utils_GetIPCountry(void) { return "US"; }
uint8_t TINYSTEAM_CONV TinySteam_Utils_GetCurrentBatteryPower(void) { return 255; }
uint32_t TINYSTEAM_CONV TinySteam_Utils_GetAppID(void) { return 480; }
const char* TINYSTEAM_CONV TinySteam_Utils_GetSteamUILanguage(void) { return "english"; }

} // extern "C"

namespace
{

int runTests()
{
    int status = -1;
    auto* client = static_cast<ISteamClient*>(CreateInterface(STEAMCLIENT_INTERFACE_VERSION, &status));
    check(client != nullptr && status == 0, "CreateInterface serves SteamClient023");
    check(CreateInterface("SteamClient099", &status) == nullptr && status == -1, "CreateInterface rejects unknown version");
    check(CreateInterface(nullptr, &status) == nullptr && status == -1, "CreateInterface rejects nullptr");
    check(Steam_IsKnownInterface(STEAMCLIENT_INTERFACE_VERSION) == 1, "Steam_IsKnownInterface accepts SteamClient023");
    check(Steam_IsKnownInterface(STEAMMASTERSERVERUPDATER_INTERFACE_VERSION) == 1, "Steam_IsKnownInterface accepts updater");
    check(Steam_IsKnownInterface("SteamFriends017") == 0, "Steam_IsKnownInterface rejects unknown");

    const int logsBefore = g_logCalls.load(std::memory_order_relaxed);
    Steam_NotifyMissingInterface(1, "SteamFriends017");
    check(g_logCalls.load(std::memory_order_relaxed) == logsBefore + 1, "Steam_NotifyMissingInterface logs");

    bool failed = false;
    check(Steam_GetAPICallResult(1, 1, nullptr, 0, 0, &failed) == 0 && failed, "Steam_GetAPICallResult fails cleanly");
    Steam_ReleaseThreadLocalMemory();

    CallbackMsg_t msg = {};
    check(Steam_BGetCallback(1, &msg) == 1 && msg.m_iCallback == 101 && msg.m_cubParam == 4, "Steam_BGetCallback fills CallbackMsg_t");
    check(Steam_BGetCallback(1, nullptr) == 0, "Steam_BGetCallback handles nullptr");
    check(Steam_FreeLastCallback(1) == 1 && g_freeCallbackCalls.load(std::memory_order_relaxed) == 1, "Steam_FreeLastCallback forwards");

    // Session lifecycle & ISteamUtils checks
    HSteamPipe pipe = 0;
    const HSteamUser user = client->CreateLocalUser(&pipe, k_EAccountTypeGameServer);
    check(user == 1 && pipe == 1, "CreateLocalUser creates session");

    ISteamUtils* utils = client->GetISteamUtils(pipe, STEAMUTILS_INTERFACE_VERSION);
    check(utils != nullptr, "GetISteamUtils returns SteamUtils011");
    if (utils != nullptr)
    {
        check(utils->CheckFileSignature("test.dll") == k_uAPICallInvalid, "CheckFileSignature returns k_uAPICallInvalid");

        // FilterText normal copy, truncation, and overlapping/in-place buffers.
        char out[16] = {};
        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), "hello world", out, sizeof out);
        check(std::strcmp(out, "hello world") == 0, "FilterText copies string");

        char truncated[6] = {};
        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), "hello world", truncated, sizeof truncated);
        check(std::strcmp(truncated, "hello") == 0, "FilterText truncates with NUL");

        char overlap[16] = "hello world";
        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), overlap, overlap, sizeof overlap);
        check(std::strcmp(overlap, "hello world") == 0, "FilterText handles identical in-place buffer");

        char shifted[16] = "abcdef";
        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), shifted, shifted + 2, 10);
        check(std::strcmp(shifted + 2, "abcdef") == 0, "FilterText handles overlapping shifted buffer");

        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), nullptr, out, sizeof out);
        check(out[0] == '\0', "FilterText handles nullptr input");

        // Multi-byte UTF-8 truncation must land on a code-point boundary, never mid-character.
        const char utf8Input[] = "\xE4\xB8\xAD\xE6\x96\x87\xE6\xB5\x8B"; // 3 x 3-byte chars (9 bytes)
        char utf8Out[8] = {};                                            // holds at most 7 bytes -> 6 bytes (2 chars)
        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), utf8Input, utf8Out, sizeof utf8Out);
        check(std::strlen(utf8Out) == 6 && std::memcmp(utf8Out, utf8Input, 6) == 0,
            "FilterText truncates UTF-8 on code-point boundary");

        char utf8Tiny[2] = {}; // 1 byte cannot fit a 3-byte char -> empty valid UTF-8 string
        utils->FilterText(k_ETextFilteringContextChat, CSteamID(), utf8Input, utf8Tiny, sizeof utf8Tiny);
        check(utf8Tiny[0] == '\0', "FilterText yields empty string when no whole UTF-8 char fits");
    }

    // Releasing pipe directly must also release the user session.
    check(client->BReleaseSteamPipe(pipe), "BReleaseSteamPipe releases active session");
    check(g_activeSession.load(std::memory_order_acquire) == 0, "active session cleared by BReleaseSteamPipe");
    check(!client->BReleaseSteamPipe(pipe), "second BReleaseSteamPipe returns false");

    // Monotonic handles prevent ABA: a stale BReleaseSteamPipe(oldPipe) after a new session
    // starts must not disturb the new session.
    HSteamPipe pipeA = 0;
    const HSteamUser userA = client->CreateLocalUser(&pipeA, k_EAccountTypeGameServer);
    check(userA > user && pipeA == userA, "next session gets a distinct monotonic handle");
    client->ReleaseUser(pipeA, userA);
    HSteamPipe pipeB = 0;
    const HSteamUser userB = client->CreateLocalUser(&pipeB, k_EAccountTypeGameServer);
    check(userB > userA && pipeB == userB, "session B starts with a higher handle before pipe A is released");
    check(!client->BReleaseSteamPipe(pipeA), "stale BReleaseSteamPipe(pipeA) is ignored");
    check(client->GetISteamGameServer(userB, pipeB, STEAMGAMESERVER_INTERFACE_VERSION) != nullptr, "session B remains intact");
    check(client->BReleaseSteamPipe(pipeB), "BReleaseSteamPipe(pipeB) closes session B");

    // ABI mismatch causes CreateInterface to refuse all interfaces cleanly.
    g_abiVersion.store(TINYSTEAM_ABI_VERSION + 1U, std::memory_order_relaxed);
    check(CreateInterface(STEAMCLIENT_INTERFACE_VERSION, &status) == nullptr && status == -1,
        "CreateInterface rejects requests on ABI version mismatch");
    g_abiVersion.store(TINYSTEAM_ABI_VERSION, std::memory_order_relaxed);

    // Every SteamClient version 006..023 is served, plus SteamMasterServerUpdater001 directly.
    for (int version = 6; version <= 23; version++)
    {
        char name[32] = {};
        (void)std::snprintf(name, sizeof name, "SteamClient%03d", version);
        check(CreateInterface(name, &status) != nullptr && status == 0, "CreateInterface serves SteamClient006..023");
    }
    check(CreateInterface(STEAMMASTERSERVERUPDATER_INTERFACE_VERSION, &status) != nullptr && status == 0,
        "CreateInterface serves SteamMasterServerUpdater001");

    // SteamClient006: CreateGlobalUser refused, GetUniverseName works, single-arg CreateLocalUser succeeds.
    auto* client006 = static_cast<ISteamClient006*>(CreateInterface("SteamClient006", &status));
    if (client006 != nullptr)
    {
        HSteamPipe globalPipe = 99;
        check(client006->CreateGlobalUser(&globalPipe) == 0 && globalPipe == 0, "SteamClient006 refuses CreateGlobalUser");
        check(std::strcmp(client006->GetUniverseName(k_EUniversePublic), "Public") == 0, "SteamClient006 GetUniverseName Public");
        check(std::strcmp(client006->GetUniverseName(k_EUniverseBeta), "Beta") == 0, "SteamClient006 GetUniverseName Beta");
        check(std::strcmp(client006->GetUniverseName(k_EUniverseMax), "Unknown") == 0, "SteamClient006 GetUniverseName Unknown");
        check(client006->GetIVAC(1) == nullptr && client006->GetISteamBilling(1, 1, "SteamBilling002") == nullptr,
            "SteamClient006 unimplemented accessors return nullptr");

        HSteamPipe pipe006 = 0;
        const HSteamUser user006 = client006->CreateLocalUser(&pipe006);
        check(user006 > 0 && pipe006 == user006, "SteamClient006 single-arg CreateLocalUser creates session");

        // SteamUtils001..010 vtable with GetCSERIPPort before GetAppID.
        auto* utils010 = reinterpret_cast<ISteamUtils010*>(client006->GetISteamUtils(pipe006, "SteamUtils005"));
        check(utils010 != nullptr, "GetISteamUtils serves SteamUtils005");
        if (utils010 != nullptr)
        {
            uint32 cserIp = 123;
            uint16 cserPort = 456;
            check(!utils010->GetCSERIPPort(&cserIp, &cserPort) && cserIp == 0 && cserPort == 0,
                "SteamUtils005 GetCSERIPPort zeroes outputs and returns false");
            check(utils010->GetAppID() == 480U, "SteamUtils005 GetAppID lands in shifted slot");
        }

        // SteamGameServer002: Steam2 encryption key copy & buffer bounds, plus GSUpdateStatus2 max players.
        auto* gs002 = reinterpret_cast<ISteamGameServer002*>(client006->GetISteamGameServer(user006, pipe006, "SteamGameServer002"));
        check(gs002 != nullptr, "GetISteamGameServer serves SteamGameServer002");
        if (gs002 != nullptr)
        {
            char keyBuf[32] = {};
            uint32 keyLen = 0;
            check(!gs002->GSGetSteam2GetEncryptionKeyToSendToNewClient(keyBuf, &keyLen, 10) && keyLen == 27U,
                "SteamGameServer002 encryption key rejects undersized buffer and reports required size");
            check(gs002->GSGetSteam2GetEncryptionKeyToSendToNewClient(keyBuf, &keyLen, sizeof keyBuf)
                    && keyLen == 27U && std::strcmp(keyBuf, "Steam2WrapperEncryptionKey") == 0,
                "SteamGameServer002 encryption key fills expected 27 bytes");

            g_lastMaxPlayers.store(-1, std::memory_order_relaxed);
            g_lastBotCount.store(-1, std::memory_order_relaxed);
            check(gs002->GSUpdateStatus2(3, 24, 2, "srv", nullptr, "crossfire"), "GSUpdateStatus2 succeeds");
            check(g_lastMaxPlayers.load(std::memory_order_relaxed) == 24, "GSUpdateStatus2 forwards cPlayersMax");
            check(g_lastBotCount.load(std::memory_order_relaxed) == 2, "GSUpdateStatus2 forwards cBotPlayers");
        }

        // SteamGameServer010: BSetServerType LAN mode flag rewrite and UpdateServerStatus max players.
        auto* gs010 = reinterpret_cast<ISteamGameServer010*>(client006->GetISteamGameServer(user006, pipe006, "SteamGameServer010"));
        check(gs010 != nullptr, "GetISteamGameServer serves SteamGameServer010");
        if (gs010 != nullptr)
        {
            check(gs010->BSetServerType(0x03U, 0, 27015, 0, 0xFFFF, "valve", "1.0", true), "BSetServerType LAN mode");
            check(g_lastInitFlags.load(std::memory_order_relaxed) == 0x21U, "LAN mode clears secure (0x02) and sets private (0x20)");
            check(gs010->BSetServerType(0x23U, 0, 27015, 0, 0xFFFF, "valve", "1.0", false), "BSetServerType internet mode");
            check(g_lastInitFlags.load(std::memory_order_relaxed) == 0x03U, "Internet mode clears private (0x20)");
            g_lastMaxPlayers.store(-1, std::memory_order_relaxed);
            gs010->UpdateServerStatus(1, 16, 4, "srv", nullptr, "de_dust2");
            check(g_lastMaxPlayers.load(std::memory_order_relaxed) == 16, "UpdateServerStatus forwards cPlayersMax");
        }

        check(client006->BReleaseSteamPipe(pipe006), "SteamClient006 BReleaseSteamPipe closes session");
    }

    // SteamClient007 single-arg CreateLocalUser.
    auto* client007 = static_cast<ISteamClient007*>(CreateInterface("SteamClient007", &status));
    if (client007 != nullptr)
    {
        HSteamPipe pipe007 = 0;
        const HSteamUser user007 = client007->CreateLocalUser(&pipe007);
        check(user007 > 0 && pipe007 == user007, "SteamClient007 single-arg CreateLocalUser succeeds");
        check(client007->BReleaseSteamPipe(pipe007), "SteamClient007 BReleaseSteamPipe closes session");
    }

    // Session on SteamClient023: verify GetISteamGenericInterface, GameServer 011/013/016,
    // MasterServerUpdater001, and SDK 1.34 legacy companion stubs.
    HSteamPipe genPipe = 0;
    const HSteamUser genUser = client->CreateLocalUser(&genPipe, k_EAccountTypeGameServer);
    check(genUser > 0 && genPipe == genUser, "CreateLocalUser for interface checks");

    check(client->GetISteamGenericInterface(genUser, genPipe, "SteamFriends017") == nullptr,
        "GetISteamGenericInterface refuses SteamFriends");
    auto* updater = static_cast<ISteamMasterServerUpdater*>(
        client->GetISteamGenericInterface(genUser, genPipe, STEAMMASTERSERVERUPDATER_INTERFACE_VERSION));
    check(updater != nullptr, "GetISteamGenericInterface serves SteamMasterServerUpdater001");
    if (updater != nullptr)
    {
        g_lastMaxPlayers.store(-1, std::memory_order_relaxed);
        updater->SetBasicServerData(0, true, "eu", "valve", "Half-Life", 32, false, "valve");
        check(g_lastMaxPlayers.load(std::memory_order_relaxed) == 32, "SetBasicServerData sets max players");
        g_lastAdvertise.store(-1, std::memory_order_relaxed);
        updater->NotifyShutdown();
        check(g_lastAdvertise.load(std::memory_order_relaxed) == 0, "NotifyShutdown turns off advertising");
        check(!updater->AddMasterServer("127.0.0.1:27011") && updater->GetNumMasterServers() == 0,
            "MasterServerUpdater master address stubs answer false/0");
    }

    // SteamGameServer011 GetPublicIP (IPv4 vs IPv6) and SendUserConnectAndAuthenticate null vs non-null SteamID.
    auto* gs011 = reinterpret_cast<ISteamGameServer011*>(client->GetISteamGameServer(genUser, genPipe, "SteamGameServer011"));
    auto* gs016 = reinterpret_cast<ISteamGameServer016*>(client->GetISteamGameServer(genUser, genPipe, "SteamGameServer016"));
    check(gs011 != nullptr && gs016 != nullptr, "GetISteamGameServer serves 011 and 016");
    if (gs011 != nullptr && gs016 != nullptr)
    {
        g_mockPublicIp.store(0xC000020AU, std::memory_order_relaxed);
        g_mockPublicIpType.store(k_ESteamIPTypeIPv4, std::memory_order_relaxed);
        check(gs011->GetPublicIP() == 0xC000020AU, "SteamGameServer011 GetPublicIP returns IPv4");
        check(gs016->GetPublicIP().m_unIPv4 == 0xC000020AU, "SteamGameServer016 GetPublicIP returns SteamIPAddress_t");
        g_mockPublicIpType.store(k_ESteamIPTypeIPv6, std::memory_order_relaxed);
        check(gs011->GetPublicIP() == 0U, "SteamGameServer011 GetPublicIP returns 0 for IPv6");
        g_mockPublicIpType.store(k_ESteamIPTypeIPv4, std::memory_order_relaxed);

        g_mockConnectAccept.store(1, std::memory_order_relaxed);
        CSteamID outId;
        check(gs011->SendUserConnectAndAuthenticate(0x0A000001U, "blob", 4, &outId)
                && g_lastSteamIdWanted.load(std::memory_order_relaxed) == 1
                && outId.ConvertToUint64() == 0x011000010000002AULL,
            "SendUserConnectAndAuthenticate fills pSteamIDUser when non-null");
        check(gs011->SendUserConnectAndAuthenticate(0x0A000001U, "blob", 4, nullptr)
                && g_lastSteamIdWanted.load(std::memory_order_relaxed) == 0,
            "SendUserConnectAndAuthenticate passes nullptr when caller omits pSteamIDUser");
        g_mockConnectAccept.store(0, std::memory_order_relaxed);
        check(gs016->RestrictPlayersToSteamClan(CSteamID()), "SteamGameServer016 RestrictPlayersToSteamClan returns true");
    }

    // SDK 1.34 legacy companion stubs answer safely with neutral values.
    auto* user016 = reinterpret_cast<ISteamUser016*>(client->GetISteamUser(genUser, genPipe, STEAMUSER016_INTERFACE_VERSION));
    auto* apps005 = reinterpret_cast<ISteamApps005*>(client->GetISteamApps(genUser, genPipe, STEAMAPPS005_INTERFACE_VERSION));
    auto* http002 = reinterpret_cast<ISteamHTTP002*>(client->GetISteamHTTP(genUser, genPipe, STEAMHTTP002_INTERFACE_VERSION));
    auto* net005 = reinterpret_cast<ISteamNetworking005*>(client->GetISteamNetworking(genUser, genPipe, STEAMNETWORKING005_INTERFACE_VERSION));
    auto* stats001 = reinterpret_cast<ISteamGameServerStats001*>(client->GetISteamGameServerStats(genUser, genPipe, STEAMGAMESERVERSTATS001_INTERFACE_VERSION));
    check(user016 != nullptr && apps005 != nullptr && http002 != nullptr && net005 != nullptr && stats001 != nullptr,
        "all five SDK 1.34 companion interfaces are served");
    if (user016 != nullptr && apps005 != nullptr && http002 != nullptr && net005 != nullptr && stats001 != nullptr)
    {
        uint32 bytesWritten = 99;
        check(user016->GetHSteamUser() == genUser, "ISteamUser016 GetHSteamUser matches session user");
        check(user016->DecompressVoice(nullptr, 0, nullptr, 0, &bytesWritten, 0) == k_EVoiceResultNotInitialized && bytesWritten == 0U,
            "ISteamUser016 voice returns NotInitialized and zeroes output");
        char beta[8] = "abc";
        check(!apps005->GetCurrentBetaName(beta, sizeof beta) && beta[0] == '\0',
            "ISteamApps005 GetCurrentBetaName zeroes output and returns false");
        check(std::strcmp(apps005->GetCurrentGameLanguage(), "english") == 0,
            "ISteamApps005 GetCurrentGameLanguage forwards UI language");
        SteamAPICall_t httpCall = 42;
        check(http002->CreateHTTPRequest(k_EHTTPMethodGET, "https://example.invalid") == k_HTTPRequestInvalid
                && !http002->SendHTTPRequest(k_HTTPRequestInvalid, &httpCall) && httpCall == k_uAPICallInvalid,
            "ISteamHTTP002 rejects HTTP requests safely");
        P2PSessionState_t p2p = {};
        p2p.m_bConnectionActive = 1;
        check(!net005->GetP2PSessionState(CSteamID(), &p2p) && p2p.m_bConnectionActive == 0,
            "ISteamNetworking005 zeroes P2PSessionState_t and returns false");
        int32 statVal = 77;
        check(!stats001->GetUserStat(CSteamID(), "kills", &statVal) && statVal == 0,
            "ISteamGameServerStats001 zeroes output and returns false");
    }

    check(client->BReleaseSteamPipe(genPipe), "release interface check session");

    // Concurrent create/release stress test: creates and releases stay balanced with no torn state.
    g_createCalls.store(0, std::memory_order_relaxed);
    g_releaseCalls.store(0, std::memory_order_relaxed);
    std::vector<std::thread> threads;
    threads.reserve(4);
    for (int t = 0; t < 4; t++)
    {
        threads.emplace_back([client]
        {
            for (int i = 0; i < 500; i++)
            {
                HSteamPipe localPipe = 0;
                const HSteamUser localUser = client->CreateLocalUser(&localPipe, k_EAccountTypeAnonGameServer);
                if (localUser != 0)
                {
                    (void)client->GetISteamGameServer(localUser, localPipe, STEAMGAMESERVER_INTERFACE_VERSION);
                    client->ReleaseUser(localPipe, localUser);
                    (void)client->BReleaseSteamPipe(localPipe);
                }
            }
        });
    }
    for (std::thread& thread : threads)
        thread.join();

    check(g_activeSession.load(std::memory_order_acquire) == 0, "no leaked active session after concurrent stress");
    check(g_createCalls.load(std::memory_order_relaxed) == g_releaseCalls.load(std::memory_order_relaxed), "creates equal releases");
    check(g_createCalls.load(std::memory_order_relaxed) > 0, "at least one session created");

    if (g_failed == 0)
        std::puts("wrapper_check passed");
    return g_failed == 0 ? 0 : 1;
}

} // namespace

int main()
{
    try
    {
        return runTests();
    }
    catch (const std::exception& e)
    {
        std::printf("FAIL: unexpected exception: %s\n", e.what());
        return 1;
    }
}
