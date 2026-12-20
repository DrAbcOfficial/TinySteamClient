// steamworks.h - the Steamworks SDK declarations the wrapper implements, written out by hand.
//
// Valve's shim (steam_api64.dll / libsteam_api.so) calls the interface objects by their SDK layout:
// the order of the methods is the vtable, and the parameter and return types set the calling
// convention. So the declarations have to be the SDK's own - but only three interfaces and a few
// types are needed, and only to compile with: the game brings the shim, nothing is linked. Instead
// of a dependency on the SDK, the needed part of its headers (Steamworks SDK 1.65) stands here:
//
//   isteamutils.h                      ISteamUtils and its enums
//   isteamgameserver.h                 ISteamGameServer
//   isteamclient.h                     ISteamClient
//   steamclientpublic.h                CSteamID, the handles, EAccountType, ...
//   steamtypes.h, steamuniverse.h      SteamIPAddress_t, ESteamIPType, EUniverse
//
// Left out: the documentation, the callback structs (the core lays out callback payloads itself),
// the global accessor functions and the STEAM_CALLBACK machinery. Enums keep every enumerator, so
// that their values stay the SDK's. Methods the SDK hides behind STEAM_PRIVATE_API are public here;
// access never reaches the vtable.
//
// The declarations are Valve's: Copyright Valve Corporation, all rights reserved.

#ifndef TINYSTEAM_STEAMWORKS_H
#define TINYSTEAM_STEAMWORKS_H

// Fixed-width integers as the SDK spells them: its uint64 is long long where uint64_t is long (GCC).
using int32 = int;
using uint8 = unsigned char;
using uint16 = unsigned short;
using uint32 = unsigned int;
using uint64 = unsigned long long;

// Handles and identifiers.
typedef int32 HSteamPipe;
typedef int32 HSteamUser;
typedef uint32 AppId_t;
typedef uint32 HAuthTicket;
typedef uint64 SteamAPICall_t;

const HAuthTicket k_HAuthTicketInvalid = 0;
const SteamAPICall_t k_uAPICallInvalid = 0;

enum EUniverse
{
    k_EUniverseInvalid = 0,
    k_EUniversePublic = 1,
    k_EUniverseBeta = 2,
    k_EUniverseInternal = 3,
    k_EUniverseDev = 4,
    k_EUniverseMax
};

enum ESteamIPType
{
    k_ESteamIPTypeIPv4 = 0,
    k_ESteamIPTypeIPv6 = 1,
};

enum EAccountType
{
    k_EAccountTypeInvalid = 0,
    k_EAccountTypeIndividual = 1,
    k_EAccountTypeMultiseat = 2,
    k_EAccountTypeGameServer = 3,
    k_EAccountTypeAnonGameServer = 4,
    k_EAccountTypePending = 5,
    k_EAccountTypeContentServer = 6,
    k_EAccountTypeClan = 7,
    k_EAccountTypeChat = 8,
    k_EAccountTypeConsoleUser = 9,
    k_EAccountTypeAnonUser = 10,
    k_EAccountTypeMax
};

enum EBeginAuthSessionResult
{
    k_EBeginAuthSessionResultOK = 0,
    k_EBeginAuthSessionResultInvalidTicket = 1,
    k_EBeginAuthSessionResultDuplicateRequest = 2,
    k_EBeginAuthSessionResultInvalidVersion = 3,
    k_EBeginAuthSessionResultGameMismatch = 4,
    k_EBeginAuthSessionResultExpiredTicket = 5,
};

enum EUserHasLicenseForAppResult
{
    k_EUserHasLicenseResultHasLicense = 0,
    k_EUserHasLicenseResultDoesNotHaveLicense = 1,
    k_EUserHasLicenseResultNoAuth = 2,
};

enum ENotificationPosition
{
    k_EPositionInvalid = -1,
    k_EPositionTopLeft = 0,
    k_EPositionTopRight = 1,
    k_EPositionBottomLeft = 2,
    k_EPositionBottomRight = 3,
};

enum ESteamAPICallFailure
{
    k_ESteamAPICallFailureNone = -1,
    k_ESteamAPICallFailureSteamGone = 0,
    k_ESteamAPICallFailureNetworkFailure = 1,
    k_ESteamAPICallFailureInvalidHandle = 2,
    k_ESteamAPICallFailureMismatchedCallback = 3,
};

enum EGamepadTextInputMode
{
    k_EGamepadTextInputModeNormal = 0,
    k_EGamepadTextInputModePassword = 1,
};

enum EGamepadTextInputLineMode
{
    k_EGamepadTextInputLineModeSingleLine = 0,
    k_EGamepadTextInputLineModeMultipleLines = 1,
};

enum EFloatingGamepadTextInputMode
{
    k_EFloatingGamepadTextInputModeModeSingleLine = 0,
    k_EFloatingGamepadTextInputModeModeMultipleLines = 1,
    k_EFloatingGamepadTextInputModeModeEmail = 2,
    k_EFloatingGamepadTextInputModeModeNumeric = 3,
};

enum ETextFilteringContext
{
    k_ETextFilteringContextUnknown = 0,
    k_ETextFilteringContextGameContent = 1,
    k_ETextFilteringContextChat = 2,
    k_ETextFilteringContextName = 3,
};

enum ESteamHardwareType
{
    k_ESteamHardwareTypeNone = 0,
    k_ESteamHardwareTypeSteamDeck = 1,
    k_ESteamHardwareTypeSteamMachine = 2,
    k_ESteamHardwareTypeSteamFrame = 3,
};

enum ESteamHardwareDefaultConfig
{
    k_ESteamHardwareDefaultConfigNone = 0,
    k_ESteamHardwareDefaultConfigLow = 1,
    k_ESteamHardwareDefaultConfigMedium = 2,
    k_ESteamHardwareDefaultConfigHigh = 3,
    k_ESteamHardwareDefaultConfigMax = 4,
    k_ESteamHardwareDefaultConfigSteamDeck = 5,
    k_ESteamHardwareDefaultConfigSteamMachine = 6,
    k_ESteamHardwareDefaultConfigSteamFrame = 7,
};

enum ECheckFileSignature
{
    k_ECheckFileSignatureInvalidSignature = 0,
    k_ECheckFileSignatureValidSignature = 1,
    k_ECheckFileSignatureFileNotFound = 2,
    k_ECheckFileSignatureNoSignaturesFoundForThisApp = 3,
    k_ECheckFileSignatureNoSignaturesFoundForThisFile = 4,
};

enum ESteamIPv6ConnectivityProtocol
{
    k_ESteamIPv6ConnectivityProtocol_Invalid = 0,
    k_ESteamIPv6ConnectivityProtocol_HTTP = 1,
    k_ESteamIPv6ConnectivityProtocol_UDP = 2,
};

enum ESteamIPv6ConnectivityState
{
    k_ESteamIPv6ConnectivityState_Unknown = 0,
    k_ESteamIPv6ConnectivityState_Good = 1,
    k_ESteamIPv6ConnectivityState_Bad = 2,
};

// Function pointers the interfaces take: warnings from the API, and the shim's check for registered callbacks.
extern "C" typedef void (*SteamAPIWarningMessageHook_t)(int, const char*);
extern "C" typedef uint32 (*SteamAPI_CheckCallbackRegistered_t)(int iCallbackNum);

#pragma pack(push, 1)

// An IPv4 or IPv6 address. IPv4 is in host order, IPv6 in network order.
struct SteamIPAddress_t
{
    union
    {
        uint32 m_unIPv4;
        uint8 m_rgubIPv6[16];
    };
    ESteamIPType m_eType;
};

// A 64-bit Steam ID: account ID (32 bits), instance (20), account type (4), universe (8).
class CSteamID
{
public:
    CSteamID()
    {
        m_steamid.m_comp.m_unAccountID = 0;
        m_steamid.m_comp.m_EAccountType = k_EAccountTypeInvalid;
        m_steamid.m_comp.m_EUniverse = k_EUniverseInvalid;
        m_steamid.m_comp.m_unAccountInstance = 0;
    }

    void SetFromUint64(uint64 ulSteamID) { m_steamid.m_unAll64Bits = ulSteamID; }
    uint64 ConvertToUint64() const { return m_steamid.m_unAll64Bits; }

private:
    union SteamID_t
    {
        struct SteamIDComponent_t
        {
            uint32 m_unAccountID : 32;
            unsigned int m_unAccountInstance : 20;
            unsigned int m_EAccountType : 4;
            EUniverse m_EUniverse : 8;
        } m_comp;
        uint64 m_unAll64Bits;
    } m_steamid;
};

#pragma pack(pop)

// Callback structs are packed to 4 bytes on the platforms whose 32-bit build aligns uint64 to 4
// bytes, so that 64-bit matches it, and to 8 bytes elsewhere - as steamclientpublic.h decides it.
// Only the members matter to the wrapper.
#if defined(__linux__) || defined(__APPLE__) || defined(__FreeBSD__)
#pragma pack(push, 4)
#else
#pragma pack(push, 8)
#endif

// What Steam_BGetCallback hands to the shim: the callback struct itself, and which one it is.
struct CallbackMsg_t
{
    HSteamUser m_hSteamUser;
    int m_iCallback;
    uint8* m_pubParam;
    int m_cubParam;
};

#pragma pack(pop)

// Handed out by ISteamClient, or only named by a method of an interface. None of them is implemented here.
class ISteamUser;
class ISteamFriends;
class ISteamMatchmaking;
class ISteamMatchmakingServers;
class ISteamUserStats;
class ISteamGameServerStats;
class ISteamApps;
class ISteamNetworking;
class ISteamRemoteStorage;
class ISteamScreenshots;
class ISteamHTTP;
class ISteamController;
class ISteamUGC;
class ISteamMusic;
class ISteamHTMLSurface;
class ISteamInventory;
class ISteamVideo;
class ISteamParentalSettings;
class ISteamInput;
class ISteamParties;
class ISteamRemotePlay;
struct SteamNetworkingIdentity;

// User independent utility functions.
class ISteamUtils
{
public:
    virtual uint32 GetSecondsSinceAppActive() = 0;
    virtual uint32 GetSecondsSinceComputerActive() = 0;
    virtual EUniverse GetConnectedUniverse() = 0;
    virtual uint32 GetServerRealTime() = 0;
    virtual const char* GetIPCountry() = 0;
    virtual bool GetImageSize(int iImage, uint32* pnWidth, uint32* pnHeight) = 0;
    virtual bool GetImageRGBA(int iImage, uint8* pubDest, int nDestBufferSize) = 0;
    virtual uint8 GetCurrentBatteryPower() = 0;
    virtual uint32 GetAppID() = 0;
    virtual void SetOverlayNotificationPosition(ENotificationPosition eNotificationPosition) = 0;
    virtual bool IsAPICallCompleted(SteamAPICall_t hSteamAPICall, bool* pbFailed) = 0;
    virtual ESteamAPICallFailure GetAPICallFailureReason(SteamAPICall_t hSteamAPICall) = 0;
    virtual bool GetAPICallResult(SteamAPICall_t hSteamAPICall, void* pCallback, int cubCallback, int iCallbackExpected, bool* pbFailed) = 0;
    virtual void RunFrame() = 0;
    virtual uint32 GetIPCCallCount() = 0;
    virtual void SetWarningMessageHook(SteamAPIWarningMessageHook_t pFunction) = 0;
    virtual bool IsOverlayEnabled() = 0;
    virtual bool BOverlayNeedsPresent() = 0;
    virtual SteamAPICall_t CheckFileSignature(const char* szFileName) = 0;
    virtual bool ShowGamepadTextInput(EGamepadTextInputMode eInputMode, EGamepadTextInputLineMode eLineInputMode, const char* pchDescription, uint32 unCharMax, const char* pchExistingText) = 0;
    virtual uint32 GetEnteredGamepadTextLength() = 0;
    virtual bool GetEnteredGamepadTextInput(char* pchText, uint32 cchText) = 0;
    virtual const char* GetSteamUILanguage() = 0;
    virtual bool IsSteamRunningInVR() = 0;
    virtual void SetOverlayNotificationInset(int nHorizontalInset, int nVerticalInset) = 0;
    virtual bool IsSteamInBigPictureMode() = 0;
    virtual void StartVRDashboard() = 0;
    virtual bool IsVRHeadsetStreamingEnabled() = 0;
    virtual void SetVRHeadsetStreamingEnabled(bool bEnabled) = 0;
    virtual bool IsSteamChinaLauncher() = 0;
    virtual bool InitFilterText(uint32 unFilterOptions = 0) = 0;
    virtual int FilterText(ETextFilteringContext eContext, CSteamID sourceSteamID, const char* pchInputMessage, char* pchOutFilteredText, uint32 nByteSizeOutFilteredText) = 0;
    virtual ESteamIPv6ConnectivityState GetIPv6ConnectivityState(ESteamIPv6ConnectivityProtocol eProtocol) = 0;
    virtual bool ShowFloatingGamepadTextInput(EFloatingGamepadTextInputMode eKeyboardMode, int nTextFieldXPosition, int nTextFieldYPosition, int nTextFieldWidth, int nTextFieldHeight) = 0;
    virtual void SetGameLauncherMode(bool bLauncherMode) = 0;
    virtual bool DismissFloatingGamepadTextInput() = 0;
    virtual bool DismissGamepadTextInput() = 0;
    virtual ESteamHardwareType IsRunningOnSteamHardware() = 0;
    virtual ESteamHardwareDefaultConfig GetSteamHardwareDefaultConfig() = 0;
    virtual bool IsRunningUnderProton() = 0;
};

#define STEAMUTILS_INTERFACE_VERSION "SteamUtils011"

// Authenticating users by way of Steam, for a game server.
class ISteamGameServer
{
public:
    virtual bool InitGameServer(uint32 unIP, uint16 usGamePort, uint16 usQueryPort, uint32 unFlags, AppId_t nGameAppId, const char* pchVersionString) = 0;
    virtual void SetProduct(const char* pszProduct) = 0;
    virtual void SetGameDescription(const char* pszGameDescription) = 0;
    virtual void SetModDir(const char* pszModDir) = 0;
    virtual void SetDedicatedServer(bool bDedicated) = 0;
    virtual void LogOn(const char* pszToken) = 0;
    virtual void LogOnAnonymous() = 0;
    virtual void LogOff() = 0;
    virtual bool BLoggedOn() = 0;
    virtual bool BSecure() = 0;
    virtual CSteamID GetSteamID() = 0;
    virtual bool WasRestartRequested() = 0;
    virtual void SetMaxPlayerCount(int cPlayersMax) = 0;
    virtual void SetBotPlayerCount(int cBotplayers) = 0;
    virtual void SetServerName(const char* pszServerName) = 0;
    virtual void SetMapName(const char* pszMapName) = 0;
    virtual void SetPasswordProtected(bool bPasswordProtected) = 0;
    virtual void SetSpectatorPort(uint16 unSpectatorPort) = 0;
    virtual void SetSpectatorServerName(const char* pszSpectatorServerName) = 0;
    virtual void ClearAllKeyValues() = 0;
    virtual void SetKeyValue(const char* pKey, const char* pValue) = 0;
    virtual void SetGameTags(const char* pchGameTags) = 0;
    virtual void SetGameData(const char* pchGameData) = 0;
    virtual void SetRegion(const char* pszRegion) = 0;
    virtual void SetAdvertiseServerActive(bool bActive) = 0;
    virtual HAuthTicket GetAuthSessionTicket(void* pTicket, int cbMaxTicket, uint32* pcbTicket, const SteamNetworkingIdentity* pSnid) = 0;
    virtual EBeginAuthSessionResult BeginAuthSession(const void* pAuthTicket, int cbAuthTicket, CSteamID steamID) = 0;
    virtual void EndAuthSession(CSteamID steamID) = 0;
    virtual void CancelAuthTicket(HAuthTicket hAuthTicket) = 0;
    virtual EUserHasLicenseForAppResult UserHasLicenseForApp(CSteamID steamID, AppId_t appID) = 0;
    virtual bool RequestUserGroupStatus(CSteamID steamIDUser, CSteamID steamIDGroup) = 0;
    virtual void GetGameplayStats() = 0;
    virtual SteamAPICall_t GetServerReputation() = 0;
    virtual SteamIPAddress_t GetPublicIP() = 0;
    virtual bool HandleIncomingPacket(const void* pData, int cbData, uint32 srcIP, uint16 srcPort) = 0;
    virtual int GetNextOutgoingPacket(void* pOut, int cbMaxOut, uint32* pNetAdr, uint16* pPort) = 0;
    virtual SteamAPICall_t AssociateWithClan(CSteamID steamIDClan) = 0;
    virtual SteamAPICall_t ComputeNewPlayerCompatibility(CSteamID steamIDNewPlayer) = 0;
    virtual bool SendUserConnectAndAuthenticate_DEPRECATED(uint32 unIPClient, const void* pvAuthBlob, uint32 cubAuthBlobSize, CSteamID* pSteamIDUser) = 0;
    virtual CSteamID CreateUnauthenticatedUserConnection() = 0;
    virtual void SendUserDisconnect_DEPRECATED(CSteamID steamIDUser) = 0;
    virtual bool BUpdateUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 uScore) = 0;
    virtual void SetMasterServerHeartbeatInterval_DEPRECATED(int iHeartbeatInterval) = 0;
    virtual void ForceMasterServerHeartbeat_DEPRECATED() = 0;
};

#define STEAMGAMESERVER_INTERFACE_VERSION "SteamGameServer015"

// SteamGameServer016 is not the next row of appended methods: the six deprecated ones at the end
// of SteamGameServer015 are gone and RestrictPlayersToSteamClan is new, so it is a class with a
// vtable of its own. No public Steamworks SDK declares the interface yet; the methods it shares
// with SteamGameServer015 are declared as they are there.
class ISteamGameServer016
{
public:
    virtual bool InitGameServer(uint32 unIP, uint16 usGamePort, uint16 usQueryPort, uint32 unFlags, AppId_t nGameAppId, const char* pchVersionString) = 0;
    virtual void SetProduct(const char* pszProduct) = 0;
    virtual void SetGameDescription(const char* pszGameDescription) = 0;
    virtual void SetModDir(const char* pszModDir) = 0;
    virtual void SetDedicatedServer(bool bDedicated) = 0;
    virtual void LogOn(const char* pszToken) = 0;
    virtual void LogOnAnonymous() = 0;
    virtual void LogOff() = 0;
    virtual bool BLoggedOn() = 0;
    virtual bool BSecure() = 0;
    virtual CSteamID GetSteamID() = 0;
    virtual bool WasRestartRequested() = 0;
    virtual void SetMaxPlayerCount(int cPlayersMax) = 0;
    virtual void SetBotPlayerCount(int cBotplayers) = 0;
    virtual void SetServerName(const char* pszServerName) = 0;
    virtual void SetMapName(const char* pszMapName) = 0;
    virtual void SetPasswordProtected(bool bPasswordProtected) = 0;
    virtual void SetSpectatorPort(uint16 unSpectatorPort) = 0;
    virtual void SetSpectatorServerName(const char* pszSpectatorServerName) = 0;
    virtual void ClearAllKeyValues() = 0;
    virtual void SetKeyValue(const char* pKey, const char* pValue) = 0;
    virtual void SetGameTags(const char* pchGameTags) = 0;
    virtual void SetGameData(const char* pchGameData) = 0;
    virtual void SetRegion(const char* pszRegion) = 0;
    virtual void SetAdvertiseServerActive(bool bActive) = 0;
    virtual HAuthTicket GetAuthSessionTicket(void* pTicket, int cbMaxTicket, uint32* pcbTicket, const SteamNetworkingIdentity* pSnid) = 0;
    virtual EBeginAuthSessionResult BeginAuthSession(const void* pAuthTicket, int cbAuthTicket, CSteamID steamID) = 0;
    virtual void EndAuthSession(CSteamID steamID) = 0;
    virtual void CancelAuthTicket(HAuthTicket hAuthTicket) = 0;
    virtual EUserHasLicenseForAppResult UserHasLicenseForApp(CSteamID steamID, AppId_t appID) = 0;
    virtual bool RequestUserGroupStatus(CSteamID steamIDUser, CSteamID steamIDGroup) = 0;
    virtual void GetGameplayStats() = 0;
    virtual SteamAPICall_t GetServerReputation() = 0;
    virtual SteamIPAddress_t GetPublicIP() = 0;
    virtual bool HandleIncomingPacket(const void* pData, int cbData, uint32 srcIP, uint16 srcPort) = 0;
    virtual int GetNextOutgoingPacket(void* pOut, int cbMaxOut, uint32* pNetAdr, uint16* pPort) = 0;
    virtual bool RestrictPlayersToSteamClan(CSteamID steamIDClan) = 0;
    virtual CSteamID CreateUnauthenticatedUserConnection() = 0;
    virtual bool BUpdateUserData(CSteamID steamIDUser, const char* pchPlayerName, uint32 uScore) = 0;
};

#define STEAMGAMESERVER016_INTERFACE_VERSION "SteamGameServer016"

// The interface the shim opens first; it hands out the other two.
class ISteamClient
{
public:
    virtual HSteamPipe CreateSteamPipe() = 0;
    virtual bool BReleaseSteamPipe(HSteamPipe hSteamPipe) = 0;
    virtual HSteamUser ConnectToGlobalUser(HSteamPipe hSteamPipe) = 0;
    virtual HSteamUser CreateLocalUser(HSteamPipe* phSteamPipe, EAccountType eAccountType) = 0;
    virtual void ReleaseUser(HSteamPipe hSteamPipe, HSteamUser hUser) = 0;
    virtual ISteamUser* GetISteamUser(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamGameServer* GetISteamGameServer(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual void SetLocalIPBinding(const SteamIPAddress_t& unIP, uint16 usPort) = 0;
    virtual ISteamFriends* GetISteamFriends(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamUtils* GetISteamUtils(HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamMatchmaking* GetISteamMatchmaking(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamMatchmakingServers* GetISteamMatchmakingServers(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual void* GetISteamGenericInterface(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamUserStats* GetISteamUserStats(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamGameServerStats* GetISteamGameServerStats(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamApps* GetISteamApps(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamNetworking* GetISteamNetworking(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamRemoteStorage* GetISteamRemoteStorage(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamScreenshots* GetISteamScreenshots(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual void RunFrame() = 0;
    virtual uint32 GetIPCCallCount() = 0;
    virtual void SetWarningMessageHook(SteamAPIWarningMessageHook_t pFunction) = 0;
    virtual bool BShutdownIfAllPipesClosed() = 0;
    virtual ISteamHTTP* GetISteamHTTP(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamController* GetISteamController(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamUGC* GetISteamUGC(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamMusic* GetISteamMusic(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamHTMLSurface* GetISteamHTMLSurface(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual void DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess(void (*)()) = 0;
    virtual void DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess(void (*)()) = 0;
    virtual void Set_SteamAPI_CCheckCallbackRegisteredInProcess(SteamAPI_CheckCallbackRegistered_t func) = 0;
    virtual ISteamInventory* GetISteamInventory(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamVideo* GetISteamVideo(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamParentalSettings* GetISteamParentalSettings(HSteamUser hSteamuser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamInput* GetISteamInput(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamParties* GetISteamParties(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual ISteamRemotePlay* GetISteamRemotePlay(HSteamUser hSteamUser, HSteamPipe hSteamPipe, const char* pchVersion) = 0;
    virtual void DestroyAllInterfaces() = 0;
};

#define STEAMCLIENT_INTERFACE_VERSION "SteamClient023"

#endif // TINYSTEAM_STEAMWORKS_H
