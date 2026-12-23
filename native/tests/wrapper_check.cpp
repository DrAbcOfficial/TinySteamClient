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

std::atomic<int> g_activeSession{0};
std::atomic<int> g_nextHandle{0};
std::atomic<int> g_createCalls{0};
std::atomic<int> g_releaseCalls{0};
std::atomic<int> g_freeCallbackCalls{0};
std::atomic<int> g_logCalls{0};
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

uint32_t TINYSTEAM_CONV TinySteam_AbiVersion(void) { return TINYSTEAM_ABI_VERSION; }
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

int32_t TINYSTEAM_CONV TinySteam_GS_InitGameServer(uint32_t, uint16_t, uint16_t, uint32_t, uint32_t, const char*) { return 1; }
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
void TINYSTEAM_CONV TinySteam_GS_SetMaxPlayerCount(int32_t) {}
void TINYSTEAM_CONV TinySteam_GS_SetBotPlayerCount(int32_t) {}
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
void TINYSTEAM_CONV TinySteam_GS_SetAdvertiseServerActive(int32_t) {}
int32_t TINYSTEAM_CONV TinySteam_GS_BeginAuthSession(const void*, int32_t, uint64_t) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_EndAuthSession(uint64_t) {}
int32_t TINYSTEAM_CONV TinySteam_GS_RequestUserGroupStatus(uint64_t, uint64_t) { return 0; }
void TINYSTEAM_CONV TinySteam_GS_GetPublicIP(TinySteamIPAddress* outAddress)
{
    if (outAddress != nullptr)
        std::memset(outAddress, 0, sizeof *outAddress);
}
int32_t TINYSTEAM_CONV TinySteam_GS_HandleIncomingPacket(const void*, int32_t, uint32_t, uint16_t) { return 0; }
int32_t TINYSTEAM_CONV TinySteam_GS_GetNextOutgoingPacket(void*, int32_t, uint32_t*, uint16_t*) { return 0; }
int32_t TINYSTEAM_CONV TinySteam_GS_SendUserConnectAndAuthenticate(uint32_t, const void*, uint32_t, uint64_t*) { return 0; }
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
