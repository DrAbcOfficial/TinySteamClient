// steamworks_check.cpp - holds include/steamworks.h against the real Steamworks SDK headers.
//
// Built as tinysteam_steamworks_check when CMake is given TINYSTEAM_SDK_DIR (see CMakeLists.txt).
// The SDK's headers are included as they are and the hand-written ones in a namespace of their own,
// then every interface method is compared: its signature at compile time and its vtable slot at run
// time. The layout of the value types, every enumerator and the interface version names are
// compared as well. The program lists what differs and fails if anything does; printing one line
// means the two agree.
//
// The method lists and the reader of vtable slots are shared with layout_check.cpp, which needs no
// SDK: the lists are the vtables of the real client, and here the SDK is held against them.

#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <type_traits>

#include "layouts.h"
#include "vtable_slot.h"

// STEAM_API_NODLL leaves out dllimport and opens the methods the SDK keeps protected, so that
// pointers to them can be taken.
#define STEAM_API_NODLL

#include "steam/steamtypes.h"
#include "steam/steamclientpublic.h"
#include "steam/isteamutils.h"
#include "steam/isteamgameserver.h"
#include "steam/isteamclient.h"

// The SDK's interface version names, before its macros give way to the hand-written ones.
const char* const sdkUtilsVersion = STEAMUTILS_INTERFACE_VERSION;
const char* const sdkGameServerVersion = STEAMGAMESERVER_INTERFACE_VERSION;
const char* const sdkClientVersion = STEAMCLIENT_INTERFACE_VERSION;

#undef STEAMUTILS_INTERFACE_VERSION
#undef STEAMGAMESERVER_INTERFACE_VERSION
#undef STEAMCLIENT_INTERFACE_VERSION

namespace hand
{
#include "steamworks.h"
}

namespace
{

// What decides how a value crosses a call. An arithmetic type is itself, an enum is its underlying
// type marked as an enum, every pointer is a pointer, a class passed by value is its size,
// alignment and whether it can be copied, and a reference is the shape of what it refers to. That
// is what two declarations of a method have to agree on, whatever names their types carry in
// either header.
template<auto...> struct Values {};
template<class...> struct List {};
template<class> struct Enum {};
template<class> struct Reference {};

template<class T, class = void>
struct Shape
{
    using type = T;
};
template<class T>
struct Shape<T, std::enable_if_t<std::is_enum_v<T>>>
{
    using type = Enum<std::underlying_type_t<T>>;
};
template<class T>
struct Shape<T, std::enable_if_t<std::is_pointer_v<T>>>
{
    using type = void*;
};
template<class T>
struct Shape<T, std::enable_if_t<std::is_class_v<T>>>
{
    using type = Values<sizeof(T), alignof(T), std::is_trivially_copyable_v<T>, std::is_trivially_default_constructible_v<T>>;
};
template<class T>
struct Shape<T&>
{
    using type = Reference<typename Shape<std::remove_cv_t<T>>::type>;
};

// Never called: applying it to a pointer to a member function gives the shapes of its return type
// and of its parameter types.
template<class R, class C, class... A>
auto shape(R (C::*method)(A...)) -> List<typename Shape<R>::type, typename Shape<A>::type...>;

#define AGREE(Interface, Method) \
    static_assert(std::is_same_v<decltype(shape(&::Interface::Method)), decltype(shape(&hand::Interface::Method))>, \
                  #Interface "::" #Method " is not declared as in the SDK");

// The method lists of layouts.h are the order the SDK declares these three in - which the check
// below shows for every slot - and the order of 016, which no SDK declares.
#define ISTEAMUTILS_METHODS TINYSTEAM_ISTEAMUTILS_METHODS
#define ISTEAMGAMESERVER_METHODS TINYSTEAM_ISTEAMGAMESERVER_METHODS
#define ISTEAMGAMESERVER016_METHODS TINYSTEAM_ISTEAMGAMESERVER016_METHODS
#define ISTEAMCLIENT_METHODS TINYSTEAM_ISTEAMCLIENT_METHODS

#define UTILS(Method) AGREE(ISteamUtils, Method)
#define GAME_SERVER(Method) AGREE(ISteamGameServer, Method)
#define CLIENT(Method) AGREE(ISteamClient, Method)
ISTEAMUTILS_METHODS(UTILS)
ISTEAMGAMESERVER_METHODS(GAME_SERVER)
ISTEAMCLIENT_METHODS(CLIENT)

// One method more than the interface has: its slot is the number of the interface's own methods.
struct UtilsEndSdk : ::ISteamUtils { virtual void end() = 0; };
struct UtilsEndHand : hand::ISteamUtils { virtual void end() = 0; };
struct GameServerEndSdk : ::ISteamGameServer { virtual void end() = 0; };
struct GameServerEndHand : hand::ISteamGameServer { virtual void end() = 0; };
struct GameServer016EndHand : hand::ISteamGameServer016 { virtual void end() = 0; };
struct ClientEndSdk : ::ISteamClient { virtual void end() = 0; };
struct ClientEndHand : hand::ISteamClient { virtual void end() = 0; };

#define SDK_SLOT(Interface, Method) encode(&::Interface::Method),
#define HAND_SLOT(Interface, Method) encode(&hand::Interface::Method),
#define NAME(Method) #Method,
#define UTILS_SDK(Method) SDK_SLOT(ISteamUtils, Method)
#define UTILS_HAND(Method) HAND_SLOT(ISteamUtils, Method)
#define GAME_SERVER_SDK(Method) SDK_SLOT(ISteamGameServer, Method)
#define GAME_SERVER_HAND(Method) HAND_SLOT(ISteamGameServer, Method)
#define GAME_SERVER016_HAND(Method) HAND_SLOT(ISteamGameServer016, Method)
#define CLIENT_SDK(Method) SDK_SLOT(ISteamClient, Method)
#define CLIENT_HAND(Method) HAND_SLOT(ISteamClient, Method)

// The methods' pointers in declaration order, the SDK's and the hand-written ones, and their names.
const Encoding utilsSdk[] = { ISTEAMUTILS_METHODS(UTILS_SDK) };
const Encoding utilsHand[] = { ISTEAMUTILS_METHODS(UTILS_HAND) };
const char* const utilsNames[] = { ISTEAMUTILS_METHODS(NAME) };
const Encoding gameServerSdk[] = { ISTEAMGAMESERVER_METHODS(GAME_SERVER_SDK) };
const Encoding gameServerHand[] = { ISTEAMGAMESERVER_METHODS(GAME_SERVER_HAND) };
const char* const gameServerNames[] = { ISTEAMGAMESERVER_METHODS(NAME) };
// SteamGameServer016 has no SDK side.
const Encoding gameServer016Hand[] = { ISTEAMGAMESERVER016_METHODS(GAME_SERVER016_HAND) };
const char* const gameServer016Names[] = { ISTEAMGAMESERVER016_METHODS(NAME) };
const Encoding clientSdk[] = { ISTEAMCLIENT_METHODS(CLIENT_SDK) };
const Encoding clientHand[] = { ISTEAMCLIENT_METHODS(CLIENT_HAND) };
const char* const clientNames[] = { ISTEAMCLIENT_METHODS(NAME) };

template<size_t N>
bool checkInterface(const char* interface, const char* const (&names)[N], const Encoding (&sdk)[N],
                    const Encoding (&own)[N], const Encoding& sdkEnd, const Encoding& ownEnd)
{
    bool agreed = true;
    for (size_t i = 0; i < N; ++i)
    {
        const size_t sdkSlot = slot(sdk[i]);
        const size_t ownSlot = slot(own[i]);
        if (sdkSlot != i)
        {
            std::printf("%s::%s is vtable slot %zu in the SDK, not %zu: the method list of this check is wrong\n",
                        interface, names[i], sdkSlot, i);
            agreed = false;
        }
        if (ownSlot != sdkSlot)
        {
            std::printf("%s::%s is vtable slot %zu in steamworks.h, %zu in the SDK\n",
                        interface, names[i], ownSlot, sdkSlot);
            agreed = false;
        }
    }
    if (slot(ownEnd) != slot(sdkEnd))
    {
        std::printf("%s has %zu methods in steamworks.h, %zu in the SDK\n", interface, slot(ownEnd), slot(sdkEnd));
        agreed = false;
    }
    return agreed;
}

/// <summary>How many of SteamGameServer015's methods SteamGameServer016 keeps, in the same slots.</summary>
constexpr size_t GameServer016SharedMethods = 36;

// SteamGameServer016 against this file's own list. No public SDK declares the interface; the list
// is the order of the real client, so what is checked is that every method sits in its
// slot, that the first 36 are the methods SteamGameServer015 has in those slots, and that nothing
// follows BUpdateUserData.
bool checkGameServer016()
{
    constexpr size_t Count = sizeof(gameServer016Hand) / sizeof(gameServer016Hand[0]);
    static_assert(sizeof(gameServer016Names) / sizeof(gameServer016Names[0]) == Count, "the two SteamGameServer016 lists differ in length");

    bool agreed = true;
    for (size_t i = 0; i < Count; ++i)
    {
        const size_t ownSlot = slot(gameServer016Hand[i]);
        if (ownSlot != i)
        {
            std::printf("ISteamGameServer016::%s is vtable slot %zu in steamworks.h, not %zu\n",
                        gameServer016Names[i], ownSlot, i);
            agreed = false;
        }

        // SteamGameServer015's methods were checked to be in their slots above, so the same name
        // at the same index is the same method in the same slot.
        if (i < GameServer016SharedMethods && std::strcmp(gameServer016Names[i], gameServerNames[i]) != 0)
        {
            std::printf("ISteamGameServer016::%s is where steamworks.h has ISteamGameServer::%s\n",
                        gameServer016Names[i], gameServerNames[i]);
            agreed = false;
        }
    }

    const size_t end = slot(encode(&GameServer016EndHand::end));
    if (end != Count)
    {
        std::printf("ISteamGameServer016 has %zu methods in steamworks.h, %zu in the list of this check\n", end, Count);
        agreed = false;
    }

    return agreed;
}

// The value types: size, alignment, members, and being passed around by plain copy.
static_assert(std::conjunction_v<std::is_same<hand::HSteamPipe, ::HSteamPipe>, std::is_same<hand::HSteamUser, ::HSteamUser>,
              std::is_same<hand::AppId_t, ::AppId_t>, std::is_same<hand::HAuthTicket, ::HAuthTicket>,
              std::is_same<hand::SteamAPICall_t, ::SteamAPICall_t>>, "the handles are not of the SDK's types");

static_assert(std::conjunction_v<std::is_same<hand::SteamAPIWarningMessageHook_t, ::SteamAPIWarningMessageHook_t>,
              std::is_same<hand::SteamAPI_CheckCallbackRegistered_t, ::SteamAPI_CheckCallbackRegistered_t>>,
              "the function pointer types are not the SDK's");

static_assert(sizeof(hand::CSteamID) == sizeof(::CSteamID) && alignof(hand::CSteamID) == alignof(::CSteamID)
              && std::is_trivially_copyable_v<hand::CSteamID> && std::is_trivially_copyable_v<::CSteamID>,
              "CSteamID is not laid out as in the SDK");

static_assert(sizeof(hand::SteamIPAddress_t) == sizeof(::SteamIPAddress_t)
              && alignof(hand::SteamIPAddress_t) == alignof(::SteamIPAddress_t)
              && offsetof(hand::SteamIPAddress_t, m_eType) == offsetof(::SteamIPAddress_t, m_eType)
              && std::is_trivially_copyable_v<hand::SteamIPAddress_t> && std::is_trivially_copyable_v<::SteamIPAddress_t>,
              "SteamIPAddress_t is not laid out as in the SDK");

static_assert(sizeof(hand::CallbackMsg_t) == sizeof(::CallbackMsg_t)
              && offsetof(hand::CallbackMsg_t, m_hSteamUser) == offsetof(::CallbackMsg_t, m_hSteamUser)
              && offsetof(hand::CallbackMsg_t, m_iCallback) == offsetof(::CallbackMsg_t, m_iCallback)
              && offsetof(hand::CallbackMsg_t, m_pubParam) == offsetof(::CallbackMsg_t, m_pubParam)
              && offsetof(hand::CallbackMsg_t, m_cubParam) == offsetof(::CallbackMsg_t, m_cubParam),
              "CallbackMsg_t is not laid out as in the SDK");

// The enums: the same type, and every enumerator with the SDK's value.
#define AGREE_ENUM(Enum) \
    static_assert(std::is_same_v<std::underlying_type_t<::Enum>, std::underlying_type_t<hand::Enum>>, \
                  #Enum " is not of the SDK's type");
#define AGREE_VALUE(Enum, Value) \
    static_assert(static_cast<long long>(::Enum::Value) == static_cast<long long>(hand::Enum::Value), \
                  #Enum "::" #Value " does not have the SDK's value");
#define V(Enum, Value) AGREE_VALUE(Enum, Value)

V(EUniverse, k_EUniverseInvalid) V(EUniverse, k_EUniversePublic) V(EUniverse, k_EUniverseBeta) \
V(EUniverse, k_EUniverseInternal) V(EUniverse, k_EUniverseDev) V(EUniverse, k_EUniverseMax)
AGREE_ENUM(EUniverse)

V(ESteamIPType, k_ESteamIPTypeIPv4) V(ESteamIPType, k_ESteamIPTypeIPv6)
AGREE_ENUM(ESteamIPType)

V(EAccountType, k_EAccountTypeInvalid) V(EAccountType, k_EAccountTypeIndividual) V(EAccountType, k_EAccountTypeMultiseat) \
V(EAccountType, k_EAccountTypeGameServer) V(EAccountType, k_EAccountTypeAnonGameServer) V(EAccountType, k_EAccountTypePending) \
V(EAccountType, k_EAccountTypeContentServer) V(EAccountType, k_EAccountTypeClan) V(EAccountType, k_EAccountTypeChat) \
V(EAccountType, k_EAccountTypeConsoleUser) V(EAccountType, k_EAccountTypeAnonUser) V(EAccountType, k_EAccountTypeMax)
AGREE_ENUM(EAccountType)

V(EBeginAuthSessionResult, k_EBeginAuthSessionResultOK) V(EBeginAuthSessionResult, k_EBeginAuthSessionResultInvalidTicket) \
V(EBeginAuthSessionResult, k_EBeginAuthSessionResultDuplicateRequest) V(EBeginAuthSessionResult, k_EBeginAuthSessionResultInvalidVersion) \
V(EBeginAuthSessionResult, k_EBeginAuthSessionResultGameMismatch) V(EBeginAuthSessionResult, k_EBeginAuthSessionResultExpiredTicket)
AGREE_ENUM(EBeginAuthSessionResult)

V(EUserHasLicenseForAppResult, k_EUserHasLicenseResultHasLicense) V(EUserHasLicenseForAppResult, k_EUserHasLicenseResultDoesNotHaveLicense) \
V(EUserHasLicenseForAppResult, k_EUserHasLicenseResultNoAuth)
AGREE_ENUM(EUserHasLicenseForAppResult)

V(ENotificationPosition, k_EPositionInvalid) V(ENotificationPosition, k_EPositionTopLeft) V(ENotificationPosition, k_EPositionTopRight) \
V(ENotificationPosition, k_EPositionBottomLeft) V(ENotificationPosition, k_EPositionBottomRight)
AGREE_ENUM(ENotificationPosition)

V(ESteamAPICallFailure, k_ESteamAPICallFailureNone) V(ESteamAPICallFailure, k_ESteamAPICallFailureSteamGone) \
V(ESteamAPICallFailure, k_ESteamAPICallFailureNetworkFailure) V(ESteamAPICallFailure, k_ESteamAPICallFailureInvalidHandle) \
V(ESteamAPICallFailure, k_ESteamAPICallFailureMismatchedCallback)
AGREE_ENUM(ESteamAPICallFailure)

V(EGamepadTextInputMode, k_EGamepadTextInputModeNormal) V(EGamepadTextInputMode, k_EGamepadTextInputModePassword)
AGREE_ENUM(EGamepadTextInputMode)

V(EGamepadTextInputLineMode, k_EGamepadTextInputLineModeSingleLine) V(EGamepadTextInputLineMode, k_EGamepadTextInputLineModeMultipleLines)
AGREE_ENUM(EGamepadTextInputLineMode)

V(EFloatingGamepadTextInputMode, k_EFloatingGamepadTextInputModeModeSingleLine) \
V(EFloatingGamepadTextInputMode, k_EFloatingGamepadTextInputModeModeMultipleLines) \
V(EFloatingGamepadTextInputMode, k_EFloatingGamepadTextInputModeModeEmail) V(EFloatingGamepadTextInputMode, k_EFloatingGamepadTextInputModeModeNumeric)
AGREE_ENUM(EFloatingGamepadTextInputMode)

V(ETextFilteringContext, k_ETextFilteringContextUnknown) V(ETextFilteringContext, k_ETextFilteringContextGameContent) \
V(ETextFilteringContext, k_ETextFilteringContextChat) V(ETextFilteringContext, k_ETextFilteringContextName)
AGREE_ENUM(ETextFilteringContext)

V(ESteamHardwareType, k_ESteamHardwareTypeNone) V(ESteamHardwareType, k_ESteamHardwareTypeSteamDeck) \
V(ESteamHardwareType, k_ESteamHardwareTypeSteamMachine) V(ESteamHardwareType, k_ESteamHardwareTypeSteamFrame)
AGREE_ENUM(ESteamHardwareType)

V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigNone) V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigLow) \
V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigMedium) V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigHigh) \
V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigMax) V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigSteamDeck) \
V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigSteamMachine) V(ESteamHardwareDefaultConfig, k_ESteamHardwareDefaultConfigSteamFrame)
AGREE_ENUM(ESteamHardwareDefaultConfig)

V(ECheckFileSignature, k_ECheckFileSignatureInvalidSignature) V(ECheckFileSignature, k_ECheckFileSignatureValidSignature) \
V(ECheckFileSignature, k_ECheckFileSignatureFileNotFound) V(ECheckFileSignature, k_ECheckFileSignatureNoSignaturesFoundForThisApp) \
V(ECheckFileSignature, k_ECheckFileSignatureNoSignaturesFoundForThisFile)
AGREE_ENUM(ECheckFileSignature)

V(ESteamIPv6ConnectivityProtocol, k_ESteamIPv6ConnectivityProtocol_Invalid) V(ESteamIPv6ConnectivityProtocol, k_ESteamIPv6ConnectivityProtocol_HTTP) \
V(ESteamIPv6ConnectivityProtocol, k_ESteamIPv6ConnectivityProtocol_UDP)
AGREE_ENUM(ESteamIPv6ConnectivityProtocol)

V(ESteamIPv6ConnectivityState, k_ESteamIPv6ConnectivityState_Unknown) V(ESteamIPv6ConnectivityState, k_ESteamIPv6ConnectivityState_Good) \
V(ESteamIPv6ConnectivityState, k_ESteamIPv6ConnectivityState_Bad)
AGREE_ENUM(ESteamIPv6ConnectivityState)

} // namespace

int main()
{
    if (slot(encode(&UtilsEndSdk::end)) == noSlot)
    {
        std::puts("this compiler does not name vtable slots in pointers to member functions as this check reads them");
        return 2;
    }

    bool agreed = true;

    auto agreeVersion = [&agreed](const char* name, const char* sdk, const char* own)
    {
        if (std::strcmp(sdk, own) != 0)
        {
            std::printf("%s is \"%s\" in steamworks.h, \"%s\" in the SDK\n", name, own, sdk);
            agreed = false;
        }
    };
    agreeVersion("STEAMUTILS_INTERFACE_VERSION", sdkUtilsVersion, STEAMUTILS_INTERFACE_VERSION);
    agreeVersion("STEAMGAMESERVER_INTERFACE_VERSION", sdkGameServerVersion, STEAMGAMESERVER_INTERFACE_VERSION);
    agreeVersion("STEAMCLIENT_INTERFACE_VERSION", sdkClientVersion, STEAMCLIENT_INTERFACE_VERSION);

    agreed = checkInterface("ISteamUtils", utilsNames, utilsSdk, utilsHand,
                            encode(&UtilsEndSdk::end), encode(&UtilsEndHand::end)) && agreed;
    agreed = checkInterface("ISteamGameServer", gameServerNames, gameServerSdk, gameServerHand,
                            encode(&GameServerEndSdk::end), encode(&GameServerEndHand::end)) && agreed;
    agreed = checkInterface("ISteamClient", clientNames, clientSdk, clientHand,
                            encode(&ClientEndSdk::end), encode(&ClientEndHand::end)) && agreed;
    agreed = checkGameServer016() && agreed;

    if (agreed)
        std::puts("steamworks.h matches the Steamworks SDK headers");
    return agreed ? 0 : 1;
}
