// layouts.h - the vtable of every interface class steamworks.h declares, slot by slot: the name of
// the method of each slot, in the order the real client serves it.
//
// Where a public Steamworks SDK names the version, its header has the same order; where it is
// shorter than the vtable, the header is a leading part of it, and no public SDK names
// SteamGameServer006, SteamGameServer016 or SteamClient022.
//
// A list names each method as the class of steamworks.h declares it: GSSetUserData there for 002
// and 003 and BUpdateUserData from 004 on, SetAdvertiseServerActive for the slot 011 to 013 declare
// as EnableHeartbeats, GetISteamInput for the slot the older layouts reach through the controller's
// accessor. The five interfaces of SDK 1.34 are not listed: they are the 1.34 headers' own.
//
// SteamGameServer006 shares the class and the list of 005.

// ISteamUtils: 40 slots.
#define TINYSTEAM_ISTEAMUTILS_METHODS(X) X(GetSecondsSinceAppActive) X(GetSecondsSinceComputerActive) \
    X(GetConnectedUniverse) X(GetServerRealTime) X(GetIPCountry) X(GetImageSize) X(GetImageRGBA) \
    X(GetCurrentBatteryPower) X(GetAppID) X(SetOverlayNotificationPosition) X(IsAPICallCompleted) \
    X(GetAPICallFailureReason) X(GetAPICallResult) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(IsOverlayEnabled) X(BOverlayNeedsPresent) X(CheckFileSignature) X(ShowGamepadTextInput) \
    X(GetEnteredGamepadTextLength) X(GetEnteredGamepadTextInput) X(GetSteamUILanguage) X(IsSteamRunningInVR) \
    X(SetOverlayNotificationInset) X(IsSteamInBigPictureMode) X(StartVRDashboard) X(IsVRHeadsetStreamingEnabled) \
    X(SetVRHeadsetStreamingEnabled) X(IsSteamChinaLauncher) X(InitFilterText) X(FilterText) \
    X(GetIPv6ConnectivityState) X(ShowFloatingGamepadTextInput) X(SetGameLauncherMode) \
    X(DismissFloatingGamepadTextInput) X(DismissGamepadTextInput) X(IsRunningOnSteamHardware) \
    X(GetSteamHardwareDefaultConfig) X(IsRunningUnderProton)

// ISteamUtils010: 41 slots.
#define TINYSTEAM_ISTEAMUTILS010_METHODS(X) X(GetSecondsSinceAppActive) X(GetSecondsSinceComputerActive) \
    X(GetConnectedUniverse) X(GetServerRealTime) X(GetIPCountry) X(GetImageSize) X(GetImageRGBA) X(GetCSERIPPort) \
    X(GetCurrentBatteryPower) X(GetAppID) X(SetOverlayNotificationPosition) X(IsAPICallCompleted) \
    X(GetAPICallFailureReason) X(GetAPICallResult) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(IsOverlayEnabled) X(BOverlayNeedsPresent) X(CheckFileSignature) X(ShowGamepadTextInput) \
    X(GetEnteredGamepadTextLength) X(GetEnteredGamepadTextInput) X(GetSteamUILanguage) X(IsSteamRunningInVR) \
    X(SetOverlayNotificationInset) X(IsSteamInBigPictureMode) X(StartVRDashboard) X(IsVRHeadsetStreamingEnabled) \
    X(SetVRHeadsetStreamingEnabled) X(IsSteamChinaLauncher) X(InitFilterText) X(FilterText) \
    X(GetIPv6ConnectivityState) X(ShowFloatingGamepadTextInput) X(RemovedIn011) X(SetGameLauncherMode) \
    X(DismissFloatingGamepadTextInput) X(DismissGamepadTextInput) X(IsRunningOnSteamHardware) \
    X(GetSteamHardwareDefaultConfig)

// ISteamGameServer002: 21 slots.
#define TINYSTEAM_ISTEAMGAMESERVER002_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(GSSetSpawnCount) \
    X(GSGetSteam2GetEncryptionKeyToSendToNewClient) X(GSSendSteam2UserConnect) X(GSSendSteam3UserConnect) \
    X(GSRemoveUserConnect) X(GSSendUserDisconnect) X(GSSendUserStatusResponse) X(Obsolete_GSSetStatus) \
    X(GSUpdateStatus) X(BSecure) X(GetSteamID) X(GSSetServerType) X(GSSetServerType2) X(GSUpdateStatus2) \
    X(GSCreateUnauthenticatedUser) X(GSSetUserData) X(GSUpdateSpectatorPort) X(GSSetGameType)

// ISteamGameServer003: 17 slots.
#define TINYSTEAM_ISTEAMGAMESERVER003_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(GSGetSteam2GetEncryptionKeyToSendToNewClient) X(GSSendUserConnect) X(GSRemoveUserConnect) \
    X(GSSendUserDisconnect) X(GSSetSpawnCount) X(GSSetServerType) X(GSUpdateStatus) X(GSCreateUnauthenticatedUser) \
    X(GSSetUserData) X(GSUpdateSpectatorPort) X(GSSetGameType) X(GSGetUserAchievementStatus)

// ISteamGameServer004: 14 slots.
#define TINYSTEAM_ISTEAMGAMESERVER004_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(SendUserConnectAndAuthenticate) X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) \
    X(BSetServerType) X(UpdateServerStatus) X(UpdateSpectatorPort) X(SetGameType) X(BGetUserAchievementStatus)

// ISteamGameServer005: 15 slots.
#define TINYSTEAM_ISTEAMGAMESERVER005_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(SendUserConnectAndAuthenticate) X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) \
    X(BSetServerType) X(UpdateServerStatus) X(UpdateSpectatorPort) X(SetGameType) X(BGetUserAchievementStatus) \
    X(GetGameplayStats)

// ISteamGameServer007: 16 slots.
#define TINYSTEAM_ISTEAMGAMESERVER007_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(SendUserConnectAndAuthenticate) X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) \
    X(BSetServerType) X(UpdateServerStatus) X(UpdateSpectatorPort) X(SetGameType) X(BGetUserAchievementStatus) \
    X(GetGameplayStats) X(RequestUserGroupStatus)

// ISteamGameServer008: 17 slots.
#define TINYSTEAM_ISTEAMGAMESERVER008_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(SendUserConnectAndAuthenticate) X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) \
    X(BSetServerType) X(UpdateServerStatus) X(UpdateSpectatorPort) X(SetGameType) X(BGetUserAchievementStatus) \
    X(GetGameplayStats) X(RequestUserGroupStatus) X(GetPublicIP)

// ISteamGameServer009: 19 slots.
#define TINYSTEAM_ISTEAMGAMESERVER009_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(SendUserConnectAndAuthenticate) X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) \
    X(BSetServerType) X(UpdateServerStatus) X(UpdateSpectatorPort) X(SetGameType) X(BGetUserAchievementStatus) \
    X(GetGameplayStats) X(RequestUserGroupStatus) X(GetPublicIP) X(SetGameData) X(UserHasLicenseForApp)

// ISteamGameServer010: 23 slots.
#define TINYSTEAM_ISTEAMGAMESERVER010_METHODS(X) X(LogOn) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(SendUserConnectAndAuthenticate) X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) \
    X(BSetServerType) X(UpdateServerStatus) X(UpdateSpectatorPort) X(SetGameTags) X(GetGameplayStats) \
    X(GetServerReputation) X(RequestUserGroupStatus) X(GetPublicIP) X(SetGameData) X(UserHasLicenseForApp) \
    X(GetAuthSessionTicket) X(BeginAuthSession) X(EndAuthSession) X(CancelAuthTicket)

// ISteamGameServer011: 44 slots.
#define TINYSTEAM_ISTEAMGAMESERVER011_METHODS(X) X(InitGameServer) X(SetProduct) X(SetGameDescription) X(SetModDir) \
    X(SetDedicatedServer) X(LogOn) X(LogOnAnonymous) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(WasRestartRequested) X(SetMaxPlayerCount) X(SetBotPlayerCount) X(SetServerName) X(SetMapName) \
    X(SetPasswordProtected) X(SetSpectatorPort) X(SetSpectatorServerName) X(ClearAllKeyValues) X(SetKeyValue) \
    X(SetGameTags) X(SetGameData) X(SetRegion) X(SendUserConnectAndAuthenticate) \
    X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) X(GetAuthSessionTicket) \
    X(BeginAuthSession) X(EndAuthSession) X(CancelAuthTicket) X(UserHasLicenseForApp) X(RequestUserGroupStatus) \
    X(GetGameplayStats) X(GetServerReputation) X(GetPublicIP) X(HandleIncomingPacket) X(GetNextOutgoingPacket) \
    X(EnableHeartbeats) X(SetHeartbeatInterval) X(ForceHeartbeat) X(AssociateWithClan) \
    X(ComputeNewPlayerCompatibility)

// ISteamGameServer013: 44 slots.
#define TINYSTEAM_ISTEAMGAMESERVER013_METHODS(X) X(InitGameServer) X(SetProduct) X(SetGameDescription) X(SetModDir) \
    X(SetDedicatedServer) X(LogOn) X(LogOnAnonymous) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(WasRestartRequested) X(SetMaxPlayerCount) X(SetBotPlayerCount) X(SetServerName) X(SetMapName) \
    X(SetPasswordProtected) X(SetSpectatorPort) X(SetSpectatorServerName) X(ClearAllKeyValues) X(SetKeyValue) \
    X(SetGameTags) X(SetGameData) X(SetRegion) X(SendUserConnectAndAuthenticate) \
    X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect) X(BUpdateUserData) X(GetAuthSessionTicket) \
    X(BeginAuthSession) X(EndAuthSession) X(CancelAuthTicket) X(UserHasLicenseForApp) X(RequestUserGroupStatus) \
    X(GetGameplayStats) X(GetServerReputation) X(GetPublicIP) X(HandleIncomingPacket) X(GetNextOutgoingPacket) \
    X(EnableHeartbeats) X(SetHeartbeatInterval) X(ForceHeartbeat) X(AssociateWithClan) \
    X(ComputeNewPlayerCompatibility)

// ISteamGameServer014: 44 slots.
#define TINYSTEAM_ISTEAMGAMESERVER014_METHODS(X) X(InitGameServer) X(SetProduct) X(SetGameDescription) X(SetModDir) \
    X(SetDedicatedServer) X(LogOn) X(LogOnAnonymous) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(WasRestartRequested) X(SetMaxPlayerCount) X(SetBotPlayerCount) X(SetServerName) X(SetMapName) \
    X(SetPasswordProtected) X(SetSpectatorPort) X(SetSpectatorServerName) X(ClearAllKeyValues) X(SetKeyValue) \
    X(SetGameTags) X(SetGameData) X(SetRegion) X(SetAdvertiseServerActive) X(GetAuthSessionTicket) X(BeginAuthSession) \
    X(EndAuthSession) X(CancelAuthTicket) X(UserHasLicenseForApp) X(RequestUserGroupStatus) X(GetGameplayStats) \
    X(GetServerReputation) X(GetPublicIP) X(HandleIncomingPacket) X(GetNextOutgoingPacket) X(AssociateWithClan) \
    X(ComputeNewPlayerCompatibility) X(SendUserConnectAndAuthenticate_DEPRECATED) \
    X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect_DEPRECATED) X(BUpdateUserData) \
    X(SetMasterServerHeartbeatInterval_DEPRECATED) X(ForceMasterServerHeartbeat_DEPRECATED)

// ISteamGameServer: 44 slots.
#define TINYSTEAM_ISTEAMGAMESERVER_METHODS(X) X(InitGameServer) X(SetProduct) X(SetGameDescription) X(SetModDir) \
    X(SetDedicatedServer) X(LogOn) X(LogOnAnonymous) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(WasRestartRequested) X(SetMaxPlayerCount) X(SetBotPlayerCount) X(SetServerName) X(SetMapName) \
    X(SetPasswordProtected) X(SetSpectatorPort) X(SetSpectatorServerName) X(ClearAllKeyValues) X(SetKeyValue) \
    X(SetGameTags) X(SetGameData) X(SetRegion) X(SetAdvertiseServerActive) X(GetAuthSessionTicket) X(BeginAuthSession) \
    X(EndAuthSession) X(CancelAuthTicket) X(UserHasLicenseForApp) X(RequestUserGroupStatus) X(GetGameplayStats) \
    X(GetServerReputation) X(GetPublicIP) X(HandleIncomingPacket) X(GetNextOutgoingPacket) X(AssociateWithClan) \
    X(ComputeNewPlayerCompatibility) X(SendUserConnectAndAuthenticate_DEPRECATED) \
    X(CreateUnauthenticatedUserConnection) X(SendUserDisconnect_DEPRECATED) X(BUpdateUserData) \
    X(SetMasterServerHeartbeatInterval_DEPRECATED) X(ForceMasterServerHeartbeat_DEPRECATED)

// ISteamGameServer016: 39 slots.
#define TINYSTEAM_ISTEAMGAMESERVER016_METHODS(X) X(InitGameServer) X(SetProduct) X(SetGameDescription) X(SetModDir) \
    X(SetDedicatedServer) X(LogOn) X(LogOnAnonymous) X(LogOff) X(BLoggedOn) X(BSecure) X(GetSteamID) \
    X(WasRestartRequested) X(SetMaxPlayerCount) X(SetBotPlayerCount) X(SetServerName) X(SetMapName) \
    X(SetPasswordProtected) X(SetSpectatorPort) X(SetSpectatorServerName) X(ClearAllKeyValues) X(SetKeyValue) \
    X(SetGameTags) X(SetGameData) X(SetRegion) X(SetAdvertiseServerActive) X(GetAuthSessionTicket) X(BeginAuthSession) \
    X(EndAuthSession) X(CancelAuthTicket) X(UserHasLicenseForApp) X(RequestUserGroupStatus) X(GetGameplayStats) \
    X(GetServerReputation) X(GetPublicIP) X(HandleIncomingPacket) X(GetNextOutgoingPacket) \
    X(RestrictPlayersToSteamClan) X(CreateUnauthenticatedUserConnection) X(BUpdateUserData)

// ISteamMasterServerUpdater: 14 slots.
#define TINYSTEAM_ISTEAMMASTERSERVERUPDATER_METHODS(X) X(SetActive) X(SetHeartbeatInterval) X(HandleIncomingPacket) \
    X(GetNextOutgoingPacket) X(SetBasicServerData) X(ClearAllKeyValues) X(SetKeyValue) X(NotifyShutdown) \
    X(WasRestartRequested) X(ForceHeartbeat) X(AddMasterServer) X(RemoveMasterServer) X(GetNumMasterServers) \
    X(GetMasterServerAddress)

// ISteamClient006: 21 slots.
#define TINYSTEAM_ISTEAMCLIENT006_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(CreateGlobalUser) \
    X(ConnectToGlobalUser) X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetIVAC) X(GetISteamGameServer) \
    X(SetLocalIPBinding) X(GetUniverseName) X(GetISteamFriends) X(GetISteamUtils) X(GetISteamBilling) \
    X(GetISteamMatchmaking) X(GetISteamApps) X(GetISteamContentServer) X(GetISteamMasterServerUpdater) \
    X(GetISteamMatchmakingServers) X(RunFrame) X(GetIPCCallCount)

// ISteamClient007: 22 slots.
#define TINYSTEAM_ISTEAMCLIENT007_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamContentServer) X(GetISteamMasterServerUpdater) \
    X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) X(RunFrame) X(GetIPCCallCount) X(GetISteamUserStats) \
    X(GetISteamApps) X(GetISteamNetworking) X(SetWarningMessageHook) X(GetISteamRemoteStorage)

// ISteamClient008: 21 slots.
#define TINYSTEAM_ISTEAMCLIENT008_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMasterServerUpdater) X(GetISteamMatchmakingServers) \
    X(GetISteamGenericInterface) X(GetISteamUserStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook)

// ISteamClient009: 22 slots.
#define TINYSTEAM_ISTEAMCLIENT009_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMasterServerUpdater) X(GetISteamMatchmakingServers) \
    X(GetISteamGenericInterface) X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) \
    X(GetISteamNetworking) X(GetISteamRemoteStorage) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook)

// ISteamClient010: 24 slots.
#define TINYSTEAM_ISTEAMCLIENT010_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMasterServerUpdater) X(GetISteamMatchmakingServers) \
    X(GetISteamGenericInterface) X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) \
    X(GetISteamNetworking) X(GetISteamRemoteStorage) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP)

// ISteamClient011: 25 slots.
#define TINYSTEAM_ISTEAMCLIENT011_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMasterServerUpdater) X(GetISteamMatchmakingServers) \
    X(GetISteamGenericInterface) X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) \
    X(GetISteamNetworking) X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) \
    X(SetWarningMessageHook) X(BShutdownIfAllPipesClosed) X(GetISteamHTTP)

// ISteamClient012: 27 slots.
#define TINYSTEAM_ISTEAMCLIENT012_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) X(GetISteamController) X(GetISteamUGC)

// ISteamClient013: 30 slots.
#define TINYSTEAM_ISTEAMCLIENT013_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) X(GetISteamController) X(GetISteamUGC) \
    X(GetISteamInventory) X(GetISteamVideo) X(GetISteamAppList)

// ISteamClient014: 29 slots.
#define TINYSTEAM_ISTEAMCLIENT014_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) X(GetISteamController) X(GetISteamUGC) \
    X(GetISteamAppList) X(GetISteamMusic)

// ISteamClient015: 30 slots.
#define TINYSTEAM_ISTEAMCLIENT015_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) X(GetISteamController) X(GetISteamUGC) \
    X(GetISteamAppList) X(GetISteamMusic) X(GetISteamMusicRemote)

// ISteamClient016: 34 slots.
#define TINYSTEAM_ISTEAMCLIENT016_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) X(GetISteamController) X(GetISteamUGC) \
    X(GetISteamAppList) X(GetISteamMusic) X(GetISteamMusicRemote) X(GetISteamHTMLSurface) \
    X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) \
    X(Set_SteamAPI_CCheckCallbackRegisteredInProcess)

// ISteamClient017: 37 slots.
#define TINYSTEAM_ISTEAMCLIENT017_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) X(GetISteamController) X(GetISteamUGC) \
    X(GetISteamAppList) X(GetISteamMusic) X(GetISteamMusicRemote) X(GetISteamHTMLSurface) \
    X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) \
    X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) X(GetISteamInventory) X(GetISteamVideo) \
    X(GetISteamParentalSettings)

// ISteamClient018: 40 slots.
#define TINYSTEAM_ISTEAMCLIENT018_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(GetISteamGameSearch) X(RunFrame) X(GetIPCCallCount) \
    X(SetWarningMessageHook) X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) \
    X(GetISteamController) X(GetISteamUGC) X(GetISteamAppList) X(GetISteamMusic) X(GetISteamMusicRemote) \
    X(GetISteamHTMLSurface) X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) \
    X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) \
    X(GetISteamInventory) X(GetISteamVideo) X(GetISteamParentalSettings) X(GetISteamInput) X(GetISteamParties)

// ISteamClient019: 41 slots.
#define TINYSTEAM_ISTEAMCLIENT019_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(GetISteamGameSearch) X(RunFrame) X(GetIPCCallCount) \
    X(SetWarningMessageHook) X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) \
    X(GetISteamController) X(GetISteamUGC) X(GetISteamAppList) X(GetISteamMusic) X(GetISteamMusicRemote) \
    X(GetISteamHTMLSurface) X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) \
    X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) \
    X(GetISteamInventory) X(GetISteamVideo) X(GetISteamParentalSettings) X(GetISteamInput) X(GetISteamParties) \
    X(GetISteamRemotePlay)

// ISteamClient020: 42 slots.
#define TINYSTEAM_ISTEAMCLIENT020_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(GetISteamGameSearch) X(RunFrame) X(GetIPCCallCount) \
    X(SetWarningMessageHook) X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamUnifiedMessages) \
    X(GetISteamController) X(GetISteamUGC) X(GetISteamAppList) X(GetISteamMusic) X(GetISteamMusicRemote) \
    X(GetISteamHTMLSurface) X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) \
    X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) \
    X(GetISteamInventory) X(GetISteamVideo) X(GetISteamParentalSettings) X(GetISteamInput) X(GetISteamParties) \
    X(GetISteamRemotePlay) X(DestroyAllInterfaces)

// ISteamClient021: 40 slots.
#define TINYSTEAM_ISTEAMCLIENT021_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(GetISteamGameSearch) X(RunFrame) X(GetIPCCallCount) \
    X(SetWarningMessageHook) X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamController) X(GetISteamUGC) \
    X(GetISteamMusic) X(GetISteamMusicRemote) X(GetISteamHTMLSurface) \
    X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) \
    X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) X(GetISteamInventory) X(GetISteamVideo) \
    X(GetISteamParentalSettings) X(GetISteamInput) X(GetISteamParties) X(GetISteamRemotePlay) X(DestroyAllInterfaces)

// ISteamClient022: 39 slots.
#define TINYSTEAM_ISTEAMCLIENT022_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamController) X(GetISteamUGC) X(GetISteamMusic) \
    X(GetISteamMusicRemote) X(GetISteamHTMLSurface) X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) \
    X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) \
    X(GetISteamInventory) X(GetISteamVideo) X(GetISteamParentalSettings) X(GetISteamInput) X(GetISteamParties) \
    X(GetISteamRemotePlay) X(DestroyAllInterfaces)

// ISteamClient: 38 slots.
#define TINYSTEAM_ISTEAMCLIENT_METHODS(X) X(CreateSteamPipe) X(BReleaseSteamPipe) X(ConnectToGlobalUser) \
    X(CreateLocalUser) X(ReleaseUser) X(GetISteamUser) X(GetISteamGameServer) X(SetLocalIPBinding) X(GetISteamFriends) \
    X(GetISteamUtils) X(GetISteamMatchmaking) X(GetISteamMatchmakingServers) X(GetISteamGenericInterface) \
    X(GetISteamUserStats) X(GetISteamGameServerStats) X(GetISteamApps) X(GetISteamNetworking) \
    X(GetISteamRemoteStorage) X(GetISteamScreenshots) X(RunFrame) X(GetIPCCallCount) X(SetWarningMessageHook) \
    X(BShutdownIfAllPipesClosed) X(GetISteamHTTP) X(GetISteamController) X(GetISteamUGC) X(GetISteamMusic) \
    X(GetISteamHTMLSurface) X(DEPRECATED_Set_SteamAPI_CPostAPIResultInProcess) \
    X(DEPRECATED_Remove_SteamAPI_CPostAPIResultInProcess) X(Set_SteamAPI_CCheckCallbackRegisteredInProcess) \
    X(GetISteamInventory) X(GetISteamVideo) X(GetISteamParentalSettings) X(GetISteamInput) X(GetISteamParties) \
    X(GetISteamRemotePlay) X(DestroyAllInterfaces)

// Every class with its list: what tests/layout_check.cpp goes through.
#define TINYSTEAM_LAYOUTS(X) \
    X(ISteamUtils, TINYSTEAM_ISTEAMUTILS_METHODS) \
    X(ISteamUtils010, TINYSTEAM_ISTEAMUTILS010_METHODS) \
    X(ISteamGameServer002, TINYSTEAM_ISTEAMGAMESERVER002_METHODS) \
    X(ISteamGameServer003, TINYSTEAM_ISTEAMGAMESERVER003_METHODS) \
    X(ISteamGameServer004, TINYSTEAM_ISTEAMGAMESERVER004_METHODS) \
    X(ISteamGameServer005, TINYSTEAM_ISTEAMGAMESERVER005_METHODS) \
    X(ISteamGameServer007, TINYSTEAM_ISTEAMGAMESERVER007_METHODS) \
    X(ISteamGameServer008, TINYSTEAM_ISTEAMGAMESERVER008_METHODS) \
    X(ISteamGameServer009, TINYSTEAM_ISTEAMGAMESERVER009_METHODS) \
    X(ISteamGameServer010, TINYSTEAM_ISTEAMGAMESERVER010_METHODS) \
    X(ISteamGameServer011, TINYSTEAM_ISTEAMGAMESERVER011_METHODS) \
    X(ISteamGameServer013, TINYSTEAM_ISTEAMGAMESERVER013_METHODS) \
    X(ISteamGameServer014, TINYSTEAM_ISTEAMGAMESERVER014_METHODS) \
    X(ISteamGameServer, TINYSTEAM_ISTEAMGAMESERVER_METHODS) \
    X(ISteamGameServer016, TINYSTEAM_ISTEAMGAMESERVER016_METHODS) \
    X(ISteamMasterServerUpdater, TINYSTEAM_ISTEAMMASTERSERVERUPDATER_METHODS) \
    X(ISteamClient006, TINYSTEAM_ISTEAMCLIENT006_METHODS) \
    X(ISteamClient007, TINYSTEAM_ISTEAMCLIENT007_METHODS) \
    X(ISteamClient008, TINYSTEAM_ISTEAMCLIENT008_METHODS) \
    X(ISteamClient009, TINYSTEAM_ISTEAMCLIENT009_METHODS) \
    X(ISteamClient010, TINYSTEAM_ISTEAMCLIENT010_METHODS) \
    X(ISteamClient011, TINYSTEAM_ISTEAMCLIENT011_METHODS) \
    X(ISteamClient012, TINYSTEAM_ISTEAMCLIENT012_METHODS) \
    X(ISteamClient013, TINYSTEAM_ISTEAMCLIENT013_METHODS) \
    X(ISteamClient014, TINYSTEAM_ISTEAMCLIENT014_METHODS) \
    X(ISteamClient015, TINYSTEAM_ISTEAMCLIENT015_METHODS) \
    X(ISteamClient016, TINYSTEAM_ISTEAMCLIENT016_METHODS) \
    X(ISteamClient017, TINYSTEAM_ISTEAMCLIENT017_METHODS) \
    X(ISteamClient018, TINYSTEAM_ISTEAMCLIENT018_METHODS) \
    X(ISteamClient019, TINYSTEAM_ISTEAMCLIENT019_METHODS) \
    X(ISteamClient020, TINYSTEAM_ISTEAMCLIENT020_METHODS) \
    X(ISteamClient021, TINYSTEAM_ISTEAMCLIENT021_METHODS) \
    X(ISteamClient022, TINYSTEAM_ISTEAMCLIENT022_METHODS) \
    X(ISteamClient, TINYSTEAM_ISTEAMCLIENT_METHODS)

// The client versions with the names they are asked by, in the order of their numbers.
#define TINYSTEAM_CLIENT_VERSIONS(X) \
    X(ISteamClient006, STEAMCLIENT006_INTERFACE_VERSION) \
    X(ISteamClient007, STEAMCLIENT007_INTERFACE_VERSION) \
    X(ISteamClient008, STEAMCLIENT008_INTERFACE_VERSION) \
    X(ISteamClient009, STEAMCLIENT009_INTERFACE_VERSION) \
    X(ISteamClient010, STEAMCLIENT010_INTERFACE_VERSION) \
    X(ISteamClient011, STEAMCLIENT011_INTERFACE_VERSION) \
    X(ISteamClient012, STEAMCLIENT012_INTERFACE_VERSION) \
    X(ISteamClient013, STEAMCLIENT013_INTERFACE_VERSION) \
    X(ISteamClient014, STEAMCLIENT014_INTERFACE_VERSION) \
    X(ISteamClient015, STEAMCLIENT015_INTERFACE_VERSION) \
    X(ISteamClient016, STEAMCLIENT016_INTERFACE_VERSION) \
    X(ISteamClient017, STEAMCLIENT017_INTERFACE_VERSION) \
    X(ISteamClient018, STEAMCLIENT018_INTERFACE_VERSION) \
    X(ISteamClient019, STEAMCLIENT019_INTERFACE_VERSION) \
    X(ISteamClient020, STEAMCLIENT020_INTERFACE_VERSION) \
    X(ISteamClient021, STEAMCLIENT021_INTERFACE_VERSION) \
    X(ISteamClient022, STEAMCLIENT022_INTERFACE_VERSION) \
    X(ISteamClient, STEAMCLIENT_INTERFACE_VERSION)

// The game server versions with theirs, in the order of their numbers.
#define TINYSTEAM_GAMESERVER_VERSIONS(X) \
    X(ISteamGameServer002, STEAMGAMESERVER002_INTERFACE_VERSION) \
    X(ISteamGameServer003, STEAMGAMESERVER003_INTERFACE_VERSION) \
    X(ISteamGameServer004, STEAMGAMESERVER004_INTERFACE_VERSION) \
    X(ISteamGameServer005, STEAMGAMESERVER005_INTERFACE_VERSION) \
    X(ISteamGameServer005, STEAMGAMESERVER006_INTERFACE_VERSION) \
    X(ISteamGameServer007, STEAMGAMESERVER007_INTERFACE_VERSION) \
    X(ISteamGameServer008, STEAMGAMESERVER008_INTERFACE_VERSION) \
    X(ISteamGameServer009, STEAMGAMESERVER009_INTERFACE_VERSION) \
    X(ISteamGameServer010, STEAMGAMESERVER010_INTERFACE_VERSION) \
    X(ISteamGameServer011, STEAMGAMESERVER011_INTERFACE_VERSION) \
    X(ISteamGameServer011, STEAMGAMESERVER012_INTERFACE_VERSION) \
    X(ISteamGameServer013, STEAMGAMESERVER013_INTERFACE_VERSION) \
    X(ISteamGameServer014, STEAMGAMESERVER014_INTERFACE_VERSION) \
    X(ISteamGameServer, STEAMGAMESERVER_INTERFACE_VERSION) \
    X(ISteamGameServer016, STEAMGAMESERVER016_INTERFACE_VERSION)
