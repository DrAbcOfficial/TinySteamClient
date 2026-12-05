# TinySteamClient

A minimal `steamclient64.dll` / `steamclient.so` for GoldSrc dedicated servers, built on
[SteamKit2](https://github.com/SteamRE/SteamKit).

## Build

Needs the .NET 10 SDK, CMake and a C++ compiler.

```
build.cmd          ; Windows → dist\win-x64\steamclient64.dll
./build.sh         ; Linux   → dist/linux-x64/steamclient.so
```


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

## Environment variables

| Variable | Purpose |
| --- | --- |
| `TINYSTEAM_LOG` | Log file path; no log is written when unset |
| `TINYSTEAM_APPID` | Overrides the AppID (default: `steam_appid.txt`, `SteamAppId`, `SteamGameId`) |
| `TINYSTEAM_CMLIST` | CM list cache file (default `…/TinySteamClient/cmlist.bin`); the built-in snapshot is used when there is no usable cache |
| `TINYSTEAM_TICKET_MODE` | What goes into the ticket field: `0` the whole blob (default), `1` length-prefixed token, `2` token only |
| `TINYSTEAM_TICKET_TYPE` | `CMsgAuthTicket.ticket_type`, default `0` |
| `TINYSTEAM_TRACE_MSGS` | `1` = log every message Steam sends |
| `TINYSTEAM_A2S_ALWAYS` | Answer A2S even before advertising |
| `TINYSTEAM_A2S_LEGACY` | Use the GoldSrc `'m'` layout for A2S_INFO |
| `TINYSTEAM_PROTOCOL` | A2S_INFO protocol number, default `48` |
| `TINYSTEAM_NOPIN` | Do not pin the module in the process |

## Third party

- [SteamKit2](https://github.com/SteamRE/SteamKit): NuGet package `4.0.0-beta.2`, LGPL-2.1. Source is
  redistributable; SteamKit can be replaced or relinked.
- Valve "System" public key (RSA-1024, exponent 17, SHA-1 / PKCS#1 v1.5), used to verify App Ownership
  Certificate signatures. Taken from the public [node-steam-crypto](https://github.com/DoctorMcKay/node-steam-crypto)
  (MIT) and checked against certificates issued by Steam.
- Steamworks SDK: the declarations in `native/include/steamworks.h` are written after Valve's Steamworks SDK
  1.65 headers; copyright Valve Corporation.
