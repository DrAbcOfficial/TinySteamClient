# TinySteamClient

A minimal `steamclient64.dll` / `steamclient.so` / `steamclient.dylib` for GoldSrc dedicated servers, built on
[SteamKit2](https://github.com/SteamRE/SteamKit).

## Build

Needs the .NET 10 SDK, CMake and a C++ compiler.

```
build.cmd          ; Windows → dist\win-x64\steamclient64.dll
./build.sh         ; Linux   → dist/linux-x64/steamclient.so
```

CMake takes the target from the platform and architecture it is configured for. `TINYSTEAM_RID` names it
explicitly and has to match: `win-x64`, `win-x86`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`,
`osx-arm64`. `TINYSTEAM_VERSION` is stamped into the Windows file version resource.

| Target | File |
| --- | --- |
| Windows x64, Windows ARM64 | `steamclient64.dll` |
| Windows x86 | `steamclient.dll` |
| Linux x64, Linux ARM64 | `steamclient.so` |
| macOS x64, macOS ARM64 | `steamclient.dylib` |

## Checks

- `dotnet run --project Core.Tests -c Release` runs the core's offline checks: the layouts that cross the C
  ABI, certificate signatures, connect blobs, server browser replies, callback payloads. It needs nothing
  but the .NET SDK.
- `cmake -S native -B <build> -DTINYSTEAM_SDK_DIR=<Steamworks SDK>` adds a check that holds
  `native/include/steamworks.h` against the SDK's headers: `ctest --test-dir <build> -R steamworks`.

## Limitations

- **Dedicated servers only.** A client-style init (`SteamAPI_Init`) in the same process makes the shim load
  Valve's own `steamclient64.dll` from the Steam installation, which shadows this module by name.
- No player-side interfaces (`ISteamUser`, `ISteamFriends`, …): they return nothing.
- No call results: `GetAPICallResult` always reports failure, and `GetServerReputation`,
  `AssociateWithClan` and `ComputeNewPlayerCompatibility` return invalid handles.
- No `ISteamNetworkingSockets`, so FakeIP is unavailable.
- `LogOn(token)` cannot redeem a logon token and is treated as an anonymous logon.
- `SetProduct`, `SetGameData`, `SetRegion` and `SetMasterServerHeartbeatInterval` are accepted but not
  forwarded; `UserHasLicenseForApp` always reports a license; `GetAuthSessionTicket` issues nothing.
- `A2S_PLAYER` and `A2S_RULES` are answered outright, as the real client does;
  `TINYSTEAM_A2S_CHALLENGE` adds the challenge handshake.

## Environment variables

| Variable | Purpose |
| --- | --- |
| `TINYSTEAM_LOG` | Log file path; no log is written when unset |
| `TINYSTEAM_APPID` | Overrides the AppID (default: `steam_appid.txt`, `SteamAppId`, `SteamGameId`) |
| `TINYSTEAM_CMLIST` | CM list cache file (default `…/TinySteamClient/cmlist.bin`); without a usable cache the list is fetched from the Web API in the background |
| `TINYSTEAM_TICKET_MODE` | What goes into the ticket field: `0` the whole blob (default), `1` length-prefixed token, `2` token only |
| `TINYSTEAM_TICKET_TYPE` | `CMsgAuthTicket.ticket_type`, default `0` |
| `TINYSTEAM_TRACE_MSGS` | `1` = log every message Steam sends |
| `TINYSTEAM_A2S_ALWAYS` | Answer A2S even before advertising |
| `TINYSTEAM_A2S_LEGACY` | Use the GoldSrc `'m'` layout for A2S_INFO |
| `TINYSTEAM_A2S_CHALLENGE` | Require the challenge handshake for `A2S_PLAYER` and `A2S_RULES`: a query without a challenge gets `S2A_CHALLENGE`, one that echoes it gets its reply |
| `TINYSTEAM_PROTOCOL` | A2S_INFO protocol number, default `48` |
| `TINYSTEAM_NOPIN` | Any non-empty value: do not pin the module in the process |

## Third party

- [SteamKit2](https://github.com/SteamRE/SteamKit): NuGet package `4.0.0-beta.2`, LGPL-2.1. Source is
  redistributable; SteamKit can be replaced or relinked. `Directory.Packages.props` pins its version and
  those of its dependencies.
- Valve "System" public key (RSA-1024, exponent 17, SHA-1 / PKCS#1 v1.5), used to verify App Ownership
  Certificate signatures. Taken from the public [node-steam-crypto](https://github.com/DoctorMcKay/node-steam-crypto)
  (MIT) and checked against certificates issued by Steam.
- Steamworks SDK: the declarations in `native/include/steamworks.h` are written after Valve's Steamworks SDK
  1.65 headers; copyright Valve Corporation.
