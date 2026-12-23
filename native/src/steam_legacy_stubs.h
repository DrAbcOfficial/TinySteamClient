// steam_legacy_stubs.h - SDK 1.34 companion interfaces required by Valve's 32-bit steam_api.dll.

#ifndef TINYSTEAM_NATIVE_STEAM_LEGACY_STUBS_H
#define TINYSTEAM_NATIVE_STEAM_LEGACY_STUBS_H

#include "steam_gameserver.h"

#include <atomic>
#include <cstring>

namespace tinysteam::detail
{

// The user of the pipe is the game server itself.
class CSteamUser016 final : public ISteamUser016
{
public:
    HSteamUser GetHSteamUser() override { return SessionUser(g_session.load(std::memory_order_acquire)); }
    bool BLoggedOn() override { return TinySteam_GS_BLoggedOn() != 0; }
    CSteamID GetSteamID() override { return SteamIDFrom(TinySteam_GS_GetSteamID()); }

    int InitiateGameConnection(void*, int, CSteamID, uint32, uint16, bool) override { return 0; }
    void TerminateGameConnection(uint32, uint16) override {}
    void TrackAppUsageEvent(CGameID, int, const char*) override {}
    bool GetUserDataFolder(char*, int) override { return false; }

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
            std::memset(pConnectionState, 0, sizeof *pConnectionState);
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

} // namespace tinysteam::detail

#endif
