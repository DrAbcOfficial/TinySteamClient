// steam_gameserver.h - ISteamGameServer (002 to 016) and ISteamMasterServerUpdater001 implementations.

#ifndef TINYSTEAM_NATIVE_STEAM_GAMESERVER_H
#define TINYSTEAM_NATIVE_STEAM_GAMESERVER_H

#include "session_state.h"

#include <cstddef>
#include <cstdint>
#include <cstring>

namespace tinysteam::detail
{

// Servers do not hand out session tickets through this module.
inline HAuthTicket NoAuthSessionTicket(uint32* pcbTicket)
{
    if (pcbTicket)
        *pcbTicket = 0;
    return k_HAuthTicketInvalid;
}

// The public address Steam told the core.
inline SteamIPAddress_t PublicIP()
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

// SteamGameServer011 and 012.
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

// SteamGameServer014.
class CSteamGameServer014 final : public CSteamGameServerMethodsDeprecated<ISteamGameServer014>
{
public:
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket) override { return NoAuthSessionTicket(pcbTicket); }
};

// SteamGameServer015.
class CSteamGameServer final : public CSteamGameServerMethodsDeprecated<ISteamGameServer>
{
public:
    HAuthTicket GetAuthSessionTicket(void*, int, uint32* pcbTicket, const SteamNetworkingIdentity*) override
    {
        return NoAuthSessionTicket(pcbTicket);
    }
};

// SteamGameServer016: 39 slots.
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

inline bool SetServerType(AppId_t nGameAppId, uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort,
    uint16 unSpectatorPort, uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode)
{
    const uint32_t flags = bLANMode ? ((unServerFlags & ~0x02U) | 0x20U) : (unServerFlags & ~0x20U);
    if (TinySteam_GS_InitGameServer(unGameIP, unGamePort, usQueryPort, flags, nGameAppId, pchVersion) == 0)
        return false;

    TinySteam_GS_SetModDir(pchGameDir);
    TinySteam_GS_SetSpectatorPort(unSpectatorPort);
    return true;
}

inline bool SetServerStatus(int, int cPlayersMax, int cBotPlayers, const char* pchServerName, const char* pSpectatorServerName,
    const char* pchMapName)
{
    TinySteam_GS_SetMaxPlayerCount(cPlayersMax);
    TinySteam_GS_SetBotPlayerCount(cBotPlayers);
    TinySteam_GS_SetServerName(pchServerName);
    TinySteam_GS_SetSpectatorServerName(pSpectatorServerName);
    TinySteam_GS_SetMapName(pchMapName);
    return true;
}

// None of the game server templates and classes up to 004 says override, for the reason the
// comments give: what a version does not declare sits behind the last slot of its vtable.
// NOLINTBEGIN(modernize-use-override,cppcoreguidelines-explicit-virtual-functions)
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
    bool BSetServerType(uint32 unServerFlags, uint32 unGameIP, uint16 unGamePort, uint16 unSpectatorPort,
        uint16 usQueryPort, const char* pchGameDir, const char* pchVersion, bool bLANMode) override
    {
        return SetServerType(0, unServerFlags, unGameIP, unGamePort, unSpectatorPort, usQueryPort, pchGameDir, pchVersion, bLANMode);
    }
};

template<class Interface>
class CSteamGameServerBefore011 : public CSteamGameServerConnectAndType<Interface>
{
public:
    void LogOn() { TinySteam_GS_LogOnAnonymous(); }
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
    bool BGetUserAchievementStatus(CSteamID, const char*) { return false; }
    bool GSGetUserAchievementStatus(CSteamID, const char*) { return false; }

    void UpdateServerStatus(int cPlayers, int cPlayersMax, int cBotPlayers, const char* pchServerName,
        const char* pSpectatorServerName, const char* pchMapName)
    {
        SetServerStatus(cPlayers, cPlayersMax, cBotPlayers, pchServerName, pSpectatorServerName, pchMapName);
    }
};

template<class Interface>
class CSteamGameServerSteam2 : public CSteamGameServerBefore011<Interface>
{
public:
    void GSSetSpawnCount(uint32) {}

    bool GSGetSteam2GetEncryptionKeyToSendToNewClient(void* pvEncryptionKey, uint32* pcbEncryptionKey, uint32 cbMaxEncryptionKey)
    {
        static const char key[] = "Steam2WrapperEncryptionKey";
        if (pvEncryptionKey != nullptr)
            std::memset(pvEncryptionKey, 0, cbMaxEncryptionKey);
        if (pcbEncryptionKey != nullptr)
            *pcbEncryptionKey = sizeof key;
        if (pvEncryptionKey == nullptr || cbMaxEncryptionKey < sizeof key)
            return false;

        std::memcpy(pvEncryptionKey, key, sizeof key);
        return true;
    }

    bool GSRemoveUserConnect(uint32) { return false; }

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

class CSteamGameServer002 final : public CSteamGameServerSteam2<ISteamGameServer002>
{
public:
    bool GSSendSteam2UserConnect(uint32, const void*, uint32, uint32, uint16, const void*, uint32) { return false; }
    bool GSSendSteam3UserConnect(CSteamID, uint32, const void*, uint32) { return false; }
    bool GSSendUserStatusResponse(CSteamID, int, int) { return false; }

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

class CSteamGameServer004 final : public CSteamGameServerBefore011<ISteamGameServer004>
{
public:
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

// ISteamMasterServerUpdater001, 14 slots: what listed the servers before 011.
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
    void NotifyShutdown() override { TinySteam_GS_SetAdvertiseServerActive(0); }
    bool WasRestartRequested() override { return TinySteam_GS_WasRestartRequested() != 0; }
    void ForceHeartbeat() override { TinySteam_GS_ForceMasterServerHeartbeat(); }
    bool AddMasterServer(const char*) override { return false; }
    bool RemoveMasterServer(const char*) override { return false; }
    int GetNumMasterServers() override { return 0; }
    int GetMasterServerAddress(int, char*, int) override { return 0; }
};

} // namespace tinysteam::detail

#endif
