// steam_utils.h - ISteamUtils (SteamUtils001 to 011) implementations.

#ifndef TINYSTEAM_NATIVE_STEAM_UTILS_H
#define TINYSTEAM_NATIVE_STEAM_UTILS_H

#include "tinysteam.h"
#include "steamworks.h"

#include <cstddef>
#include <cstring>

namespace tinysteam::detail
{

// The methods ISteamUtils and ISteamUtils010 share, written once: both declare them with the same
// signatures, so one set of overrides lands in each interface's slot for its method.
template<class Interface>
class CSteamUtilsMethods : public Interface
{
public:
    uint32 GetSecondsSinceAppActive() override { return TinySteam_Utils_GetSecondsSinceAppActive(); }
    uint32 GetSecondsSinceComputerActive() override { return TinySteam_Utils_GetSecondsSinceComputerActive(); }
    EUniverse GetConnectedUniverse() override { return static_cast<EUniverse>(TinySteam_Utils_GetConnectedUniverse()); }
    uint32 GetServerRealTime() override { return TinySteam_Utils_GetServerRealTime(); }
    const char* GetIPCountry() override { return TinySteam_Utils_GetIPCountry(); }

    bool GetImageSize(int, uint32*, uint32*)override { return false; }
    bool GetImageRGBA(int, uint8*, int)override { return false; }
    uint8 GetCurrentBatteryPower() override { return TinySteam_Utils_GetCurrentBatteryPower(); }
    uint32 GetAppID() override { return TinySteam_Utils_GetAppID(); }
    void SetOverlayNotificationPosition(ENotificationPosition)override {}

    // No call results are ever produced: every handle is an unknown, failed call.
    bool IsAPICallCompleted(SteamAPICall_t, bool* pbFailed) override
    {
        if (pbFailed)
            *pbFailed = true;
        return false;
    }
    ESteamAPICallFailure GetAPICallFailureReason(SteamAPICall_t) override
    {
        return k_ESteamAPICallFailureInvalidHandle;
    }
    bool GetAPICallResult(SteamAPICall_t, void*, int, int, bool* pbFailed) override
    {
        if (pbFailed)
            *pbFailed = true;
        return false;
    }
    void RunFrame() override {}
    uint32 GetIPCCallCount() override { return 0; }
    void SetWarningMessageHook(SteamAPIWarningMessageHook_t)override {}

    // Everything from here on belongs to a Steam client that runs beside the game.
    bool IsOverlayEnabled() override { return false; }
    bool BOverlayNeedsPresent() override { return false; }
    SteamAPICall_t CheckFileSignature(const char*)override { return k_uAPICallInvalid; }
    bool ShowGamepadTextInput(EGamepadTextInputMode, EGamepadTextInputLineMode, const char*, uint32, const char*)override { return false; }
    uint32 GetEnteredGamepadTextLength() override { return 0; }
    bool GetEnteredGamepadTextInput(char*, uint32)override { return false; }
    const char* GetSteamUILanguage() override { return TinySteam_Utils_GetSteamUILanguage(); }
    bool IsSteamRunningInVR() override { return false; }
    void SetOverlayNotificationInset(int, int)override {}
    bool IsSteamInBigPictureMode() override { return false; }
    void StartVRDashboard() override {}
    bool IsVRHeadsetStreamingEnabled() override { return false; }
    void SetVRHeadsetStreamingEnabled(bool)override {}
    bool IsSteamChinaLauncher() override { return false; }
    bool InitFilterText(uint32)override { return true; }
    int FilterText(ETextFilteringContext, CSteamID, const char* pchInputMessage, char* pchOutFilteredText, uint32 nByteSizeOutFilteredText) override
    {
        // Nothing filters here: pass the text through untouched, NUL-terminated.
        if (pchOutFilteredText == nullptr || nByteSizeOutFilteredText == 0)
            return 0;

        size_t length = pchInputMessage ? std::strlen(pchInputMessage) : 0;
        if (length >= nByteSizeOutFilteredText)
        {
            // Cut on a UTF-8 code-point boundary so a multi-byte character is never split.
            length = nByteSizeOutFilteredText - 1;
            while (length > 0 && (static_cast<unsigned char>(pchInputMessage[length]) & 0xC0U) == 0x80U)
                --length;
        }
        if (length > 0)
            std::memmove(pchOutFilteredText, pchInputMessage, length);
        pchOutFilteredText[length] = '\0';
        return 0;
    }
    ESteamIPv6ConnectivityState GetIPv6ConnectivityState(ESteamIPv6ConnectivityProtocol) override
    {
        return k_ESteamIPv6ConnectivityState_Unknown;
    }
    bool ShowFloatingGamepadTextInput(EFloatingGamepadTextInputMode, int, int, int, int)override { return false; }
    void SetGameLauncherMode(bool)override {}
    bool DismissFloatingGamepadTextInput() override { return false; }
    bool DismissGamepadTextInput() override { return false; }
    ESteamHardwareType IsRunningOnSteamHardware() override { return k_ESteamHardwareTypeNone; }
    ESteamHardwareDefaultConfig GetSteamHardwareDefaultConfig() override { return static_cast<ESteamHardwareDefaultConfig>(0); }
};

// SteamUtils011: the methods above, and IsRunningUnderProton at the end.
class CSteamUtils final : public CSteamUtilsMethods<ISteamUtils>
{
public:
    bool IsRunningUnderProton() override { return false; }
};

// SteamUtils001 to 010: the same methods one slot on, around GetCSERIPPort and the slot 011
// dropped. What a dedicated server asks of the interface - GetAppID above all - is thereby where
// the header it was built against has it.
class CSteamUtils010 final : public CSteamUtilsMethods<ISteamUtils010>
{
public:
    // No CSER server to name.
    bool GetCSERIPPort(uint32* unIP, uint16* usPort) override
    {
        if (unIP)
            *unIP = 0;
        if (usPort)
            *usPort = 0;
        return false;
    }
    bool RemovedIn011() override { return false; }
};

} // namespace tinysteam::detail

#endif
