# TinySteamClient — Technical Reference & Agent Guide

Technical details for contributors and coding agents working on TinySteamClient. End-user usage lives in [README.md](README.md).

## Repository layout

- `Core/` — .NET 10 Native AOT core (`AssemblyName=TinySteamCore`, `RootNamespace=TinySteamClient`) built on SteamKit2:
  - `Core/CoreApi.cs` — `UnmanagedCallersOnly` C ABI exports implementing `include/tinysteam.h`.
  - `Core/Runtime.cs`, `Core/AppIdentity.cs`, `Core/Diagnostics/FileLogger.cs` — process runtime, AppID resolution, rotating file logger.
  - `Core/BuildConstants.cs.in` / `Core/BuildConstants.cs` — CMake template and default values for build-time constants.
  - `Core/Native/` — `CallbackQueue.cs`, `NativeText.cs`.
  - `Core/Steam/` — `GameServerSession.cs`, `HeartbeatScheduler.cs`, `CertificateVerifier.cs`, `LegacyTicket.cs`, `ReplayTokenCache.cs`, `PayloadWriter.cs`, `SteamCallbackEmitter.cs`, `IPv4Formatting.cs`, `Utils.cs`.
  - `Core/Steam/A2S/` — `GameServerSession.A2S.cs`, `ServerQuery.cs`, `A2SChallengeGuard.cs`, `A2SRateLimiter.cs`.
  - `Core/Steam/Network/` — `GameServerSession.Steam.cs`, `SteamBackend.cs`, `CmServerList.cs`, `ServerMemory.cs`, `ServerStatus.cs`, `SteamProtocolMapper.cs`.
- `Core.Tests/` — standalone offline test runner (`dotnet run --project Core.Tests -c Release [-- --filter <substring>]`). Uses `InternalsVisibleTo` (`TinySteamCore.Tests`) to test core internals directly.
- `include/tinysteam.h` — plain C ABI contract between `Core/` and `native/` (`TINYSTEAM_ABI_VERSION`).
- `native/` — C++20 wrapper compiled as an OBJECT library (`tinysteam_client`) and linked into the final shared library by `dotnet publish`:
  - `native/include/steamworks.h` — Steamworks SDK interface declarations (excluded from `clang-tidy`).
  - `native/src/steamclient.cpp` — exported C entry points and `CreateInterface` dispatch.
  - `native/src/steam_client.h`, `steam_gameserver.h`, `steam_utils.h`, `steam_legacy_stubs.h`, `session_state.h`.
  - `native/tests/` — `layout_check.cpp` (against `layouts.h`), `wrapper_check.cpp` (in-process C ABI stubs), optional `steamworks_check.cpp` (requires `TINYSTEAM_SDK_DIR`).
- `lab/` — standalone host/probe binary (`tinysteam_lab`) for live online verification against real Steam. Does not link the library; loads it dynamically.
- `dist/<rid>/` — collected output artifacts produced by `build.cmd` / `build.sh`.

## Architecture & hard invariants

- **Single shared library.** CMake compiles `native/` into an object file (`TINYSTEAM_WRAPPER_OBJ`) and passes it to `dotnet publish` for `Core/TinySteamClient.csproj`. `Core/` is compiled with Native AOT (`PublishAot=true`, `NativeLib=Shared`).
- **C ABI boundary (`include/tinysteam.h`).**
  - Currently `TINYSTEAM_ABI_VERSION` is `3`. Bump it whenever any function is added, removed, or changes signature; update `Core/CoreApi.cs`, `include/tinysteam.h`, and `native/tests/wrapper_check.cpp` together.
  - All functions in `include/tinysteam.h` must be thread-safe, never throw/raise across the boundary, and return neutral values when no session exists.
  - Booleans are `int32_t` (`0` / `1`). All IPv4 values (`unIP`, `unIPClient`, `srcIP`, `*pNetAdr`) are in **host byte order**.
  - `TINYSTEAM_CONV` expands to `__stdcall` on 32-bit Windows to match Native AOT `UnmanagedCallersOnly` exports.
  - `TINYSTEAM_STATIC` is defined during the normal single-library build so core functions are neither imported nor exported.
- **No C++ RTTI or exceptions.** On non-Windows targets, `native/CMakeLists.txt` compiles `tinysteam_client` with `-fno-rtti -fno-exceptions`. Do not introduce `dynamic_cast`, `typeid`, or `throw` in `native/src/`—Native AOT linking does not provide the C++ ABI runtime symbols (notably fails on macOS).
- **Static CRT on Windows.** Both `tinysteam_client` and `tinysteam_wrapper_check` use `MSVC_RUNTIME_LIBRARY "MultiThreaded"` on Windows.
- **Exported symbol list.** The seven public symbols (`CreateInterface`, `Steam_BGetCallback`, `Steam_FreeLastCallback`, `Steam_GetAPICallResult`, `Steam_ReleaseThreadLocalMemory`, `Steam_NotifyMissingInterface`, `Steam_IsKnownInterface`) are explicitly exported via `<IlcArg Include="--export-dynamic-symbol:...">` in `Core/TinySteamClient.csproj` on non-Windows targets and verified in CI on Android. Keep these in sync if exports change.
- **Build-time constants.** When modifying a constant, update **both** `Core/BuildConstants.cs.in` and `Core/BuildConstants.cs` (plus validation in `CMakeLists.txt`). `dotnet build` / `Core.Tests` compile `Core/BuildConstants.cs`; CMake builds compile the generated file with `TINYSTEAM_BUILD_CONSTANTS` defined.
- **Native AOT & packages.**
  - `Core/TinySteamClient.csproj` enables `InvariantGlobalization=true`, `UseSystemResourceKeys=true`, `StripSymbols=true`, `StackTraceSupport=false`, `IlcGenerateStackTraceData=false`.
  - Package versions are managed centrally in `Directory.Packages.props` (`ManagePackageVersionsCentrally=true`, `CentralPackageTransitivePinningEnabled=true`). Do not put versions in `.csproj` files.
- **Environment variables are read once.** Static initializers cache env vars on first access. In tests, set them before touching the type under test (see `Core.Tests/Program.cs`).
- **Android ELF constraints.** `libsteamclient.so` must keep `SONAME` = `libsteamclient.so`, export all seven public symbols, and only depend on `libc.so`, `libm.so`, `libdl.so`, `liblog.so`, `libz.so` (`DT_NEEDED`). CI enforces this with `llvm-readelf`.
- **vtable preservation.** Never reorder or change virtual method signatures in `native/include/steamworks.h` without checking `native/tests/layouts.h` and running `layout_check` (and `steamworks_check` when an SDK is available).

## Coding rules & CI gates

- **C# (`Directory.Build.props`, `.editorconfig`):**
  - `AnalysisMode=All`, `EnforceCodeStyleInBuild=true`, and `TreatWarningsAsErrors=true` are enabled on every build (only `IL2104;IL3053` are exempted for third-party `protobuf-net.Core`).
  - Use file-scoped namespaces and explicit types where `.editorconfig` requires them instead of `var`.
  - CI runs `dotnet format Core/TinySteamClient.csproj --verify-no-changes` and `dotnet format Core.Tests/TinySteamCore.Tests.csproj --verify-no-changes`.
- **C++ (`.clang-tidy`, `native/CMakeLists.txt`):**
  - Warning flags: `/W4` on MSVC; `-Wall -Wextra -fno-rtti -fno-exceptions` on GCC/Clang (`tinysteam_client`).
  - CI runs `clang-tidy --warnings-as-errors='.*'` on `native/src/steamclient.cpp`, `native/tests/layout_check.cpp`, `native/tests/wrapper_check.cpp`, and `lab/lab.cpp` (with headers under `native/`, `lab/`, `include/`; only `native/include/steamworks.h` is excluded).
- **CI matrix:**
  - `.github/workflows/build.yml` builds `linux-x64`, `linux-arm64`, `linux-bionic-arm64`, `linux-bionic-x64`, `osx-arm64`, `win-x64`, and `win-x86` with `-DTINYSTEAM_LAB=ON` (lab is compiled, never executed in CI).
  - `.github/workflows/release.yml` builds all nine targets (adding `osx-x64` and `win-arm64`) on `v*` tags and pins the .NET SDK version (`10.0.404`).

## Build

Needs the .NET 10 SDK, CMake and a C++ compiler (plus Android NDK for Android targets).

```
build.cmd          ; Windows → dist\win-x64\steamclient64.dll
./build.sh         ; Linux   → dist/linux-x64/steamclient.so
./build.sh android ; Android → dist/linux-bionic-arm64/libsteamclient.so
```

CMake takes the target from the platform and architecture it is configured for. `TINYSTEAM_RID` names it
explicitly and has to match: `win-x64`, `win-x86`, `win-arm64`, `linux-x64`, `linux-arm64`,
`linux-bionic-arm64`, `linux-bionic-x64`, `osx-x64`, `osx-arm64`. `TINYSTEAM_VERSION` is stamped into the
Windows file version resource. The protocol sizes and the hard bounds of the core are cache variables as
well; see [Build-time constants](#build-time-constants).

| Target | File |
| --- | --- |
| Windows x64, Windows ARM64 | `steamclient64.dll` |
| Windows x86 | `steamclient.dll` |
| Linux x64, Linux ARM64 | `steamclient.so` |
| Android ARM64 (`arm64-v8a`), Android x64 (`x86_64`) | `libsteamclient.so` |
| macOS x64, macOS ARM64 | `steamclient.dylib` |

Android builds (`linux-bionic-arm64` / `linux-bionic-x64`, API 24+) use .NET 10's Native AOT Bionic
runtime pack and require `libssl.so` / `libcrypto.so` (e.g. `com.android.ndk.thirdparty:openssl`) plus
`SSL_CERT_FILE` pointing to a PEM CA bundle at runtime so HTTPS WebAPI and SteamKit2 TLS verification
succeed.

The classic GoldSrc engines are 32-bit, so their shim is the Windows x86 one:

```
cmake -S . -B build-x86 -A Win32 -DTINYSTEAM_RID=win-x86 && cmake --build build-x86 --config Release
```

## Checks

- `dotnet run --project Core.Tests -c Release` runs the core's offline checks (add `-- --filter <substring>` to run a subset): the layouts that cross the C
  ABI, certificate signatures, connect blobs, server browser replies, the heartbeats, concurrency, and what the engine
  hears of the connection. It needs nothing but the .NET SDK.
- Every build runs two native tests via `ctest --test-dir build -C Release --output-on-failure`:
  - `layout_check` holds the interface classes of `native/include/steamworks.h` against their vtable
    layouts, slot by slot (`native/tests/layouts.h` names them: 34 classes, 1014 slots). The build workflow runs it on Linux, macOS, and Windows (32- and 64-bit).
  - `wrapper_check` exercises the C++ wrapper's runtime behavior (exports, interface lookup, `FilterText`, `CheckFileSignature`, atomic session lifecycle) against in-process stubs of the C ABI.
- ASan/UBSan (Linux, run in CI):
  ```
  cmake -S native -B build-san -G Ninja \
    -DCMAKE_CXX_COMPILER=clang++ \
    -DCMAKE_BUILD_TYPE=RelWithDebInfo \
    -DCMAKE_CXX_FLAGS="-fsanitize=address,undefined -fno-sanitize=vptr -fno-omit-frame-pointer" \
    -DCMAKE_EXE_LINKER_FLAGS="-fsanitize=address,undefined -fno-sanitize=vptr"
  cmake --build build-san --target tinysteam_layout_check tinysteam_wrapper_check --parallel
  ctest --test-dir build-san --output-on-failure
  ```
- `cmake -S native -B <build> -DTINYSTEAM_SDK_DIR=<Steamworks SDK>` adds `steamworks_check`, which holds
  `native/include/steamworks.h` against the SDK's headers - signatures at compile time, slots at run time:
  `ctest --test-dir <build> -C Release -R steamworks`.
- `dotnet format Core/TinySteamClient.csproj --verify-no-changes` and `dotnet format Core.Tests/TinySteamCore.Tests.csproj --verify-no-changes` verify C# formatting against [.editorconfig](.editorconfig).
- `clang-tidy` (CI runs with `--warnings-as-errors='.*'`):
  ```
  cmake -S native -B build-tidy-native -G Ninja -DCMAKE_EXPORT_COMPILE_COMMANDS=ON
  clang-tidy -p build-tidy-native --warnings-as-errors='.*' native/src/steamclient.cpp native/tests/layout_check.cpp native/tests/wrapper_check.cpp
  cmake -S lab -B build-tidy-lab -G Ninja -DCMAKE_EXPORT_COMPILE_COMMANDS=ON
  clang-tidy -p build-tidy-lab --warnings-as-errors='.*' lab/lab.cpp
  ```
  Add `native/tests/steamworks_check.cpp` when `TINYSTEAM_SDK_DIR` is configured. Headers under `native/`, `lab/`, and `include/` are checked with them; `native/include/steamworks.h` alone is left out. [.clang-tidy](.clang-tidy) documents why each disabled check is off.
- [The online check](#online-check) runs the published library against the real Steam.

## Online check

`lab/` holds a host that drives the published library the way an engine does - `CreateInterface`, the
callback exports, and the datagrams of a UDP socket on the game port - and a probe that asks it over UDP
the way a server browser does. It links nothing of the library, so a C++ compiler is all it adds:

```
cmake -S . -B build -DTINYSTEAM_LAB=ON && cmake --build build --config Release
build/lab/Release/tinysteam_lab run                 ; against the library built next to it
build/lab/Release/tinysteam_lab probe <ip> <port>   ; against any server that runs the shim
build/lab/Release/tinysteam_lab steamapi --sdk <Valve's steam_api dll>
                                                    ; the same, through Valve's own steam_api
```

`run` logs a game server on to the real Steam and holds what comes back against this document: the
interfaces served, the logon and its callbacks, the server browser queries and their challenge handshake,
the heartbeats and the removal from the list, and the logoff. Unless `--no-advertise` is given it puts the
server on Steam's list for about half a minute, under the app id it is given (`--app`, 70 by default) and
a name that says it is a check and not a game server. It starts without a cached CM list, so that the
library has to find the CMs as on a machine it has never run on; `--cache` keeps the list of the run
before. `--interface` names the game server version the engine was built against (2 to 16) and `--client`
the `SteamClient` version it asks for first (6 to 23); before 011 the run goes through the calls of that
time - `BSetServerType`, `UpdateServerStatus` and `ISteamMasterServerUpdater001` for the listing, the
heartbeats and the datagrams of the game port - and `--help` names the rest. Every run first asks each
`SteamClient` version, on a pipe and user of its own, for every game server and utils version, the updater
and the other interfaces served, and prints the count per version. The exit code is 0 when nothing failed.
`probe` sends the same queries from another process or machine to a server that advertises itself.

With a single-configuration generator the program stands in `build/lab/` without the `Release`.

`steamapi` puts Valve's own `steam_api.dll` between the host and the library. `--sdk` names a copy of
one - `steam_api64.dll` from Sven Co-op's folder, or `steam_api.dll` from Half-Life's - and from then
on everything goes through its code: the init, the callbacks it dispatches into the objects registered
with it, and, of the later generation, the flat functions it jumps into the vtable with. The library it
loads is found by its own search, and which one it got is compared with the one the lab loads itself;
another is asked nothing. Two generations are told apart:

- Steamworks SDK 1.58 on (`steam_api64.dll`, 64-bit): `SteamInternal_GameServer_Init_V2`, then
  `SteamClient017` and `023`, `SteamGameServer015` and `SteamUtils011`. A local library comes first in
  its search.
- Steamworks SDK 1.34 (`steam_api.dll`, 32-bit): `SteamGameServer_Init`, then `SteamClient012`,
  `SteamGameServer011`, `SteamUtils005` and what it asks for beside the game server before it lets one
  start (`SteamUser016`, `STEAMAPPS_INTERFACE_VERSION005`, `STEAMHTTP_INTERFACE_VERSION002`,
  `SteamNetworking005`, `SteamGameServerStats001`). While Steam runs, it loads the client the registry
  names (`HKCU\Software\Valve\Steam\ActiveProcess\SteamClientDll`) before it looks for a
  `steamclient.dll` of its own, so on a machine with a Steam on it the check needs
  `--steam-not-running`, which hides the user's registry from the process for the init - as it is on a
  machine where no Steam runs. It needs the 32-bit lab:

```
cmake -S . -B build-x86 -A Win32 -DTINYSTEAM_RID=win-x86 -DTINYSTEAM_LAB=ON && cmake --build build-x86 --config Release
build-x86/lab/Release/tinysteam_lab steamapi --sdk <Half-Life>\steam_api.dll --steam-not-running
```

## Interfaces

What `CreateInterface` and the accessors of `ISteamClient` hand out. Every version gets the vtable the
real client serves it by, so the calls of an engine land where it expects them:

| Interface | Versions served | |
| --- | --- | --- |
| `SteamClient` | 006–023 | an object per layout: 006, 007, 008, 009, 010, 011, 012, 013, 014, 015, 016, 017, 018, 019, 020, 021, 022, 023. What sets them apart: 006 has `CreateGlobalUser`, `GetIVAC`, `GetUniverseName` and no generic accessor; 007 and 008 create the local user without an account type; 009 adds the game server stats, 010 `BShutdownIfAllPipesClosed` and HTTP; 011 has the master server updater where 012 has the matchmaking servers; 012 to 017 and 022 the unified messages, 018 to 021 the game search interface before `RunFrame`; 021 has neither the unified messages nor the app list; 022 has the music remote that 023 dropped. In 006 to 022 `SetLocalIPBinding` takes the address as a number. |
| `SteamGameServer` | 002–016 | an object per layout: 002, 003, 004, 005 and 006 (one vtable), 007, 008, 009, 010, 011 and 012, 013, 014, 015, 016 - each with the method names of its SDK, `GSUpdateStatus` and `BSetServerType` before 011, `SetGameType` before 010 |
| `SteamMasterServerUpdater001` | one | what listed the servers of `SteamGameServer002` to `010`: the advertise switch (`SetActive`, `NotifyShutdown`), the heartbeat interval and `ForceHeartbeat`, the datagrams of the game port, the key/values and `SetBasicServerData`; the four about master server addresses answer false and 0 |
| `SteamUtils` | 001–011 | 001–010 through the vtable that still has `GetCSERIPPort`, so `GetAppID` is where these expect it |
| `SteamUser016`, `STEAMAPPS_INTERFACE_VERSION005`, `STEAMHTTP_INTERFACE_VERSION002`, `SteamNetworking005`, `SteamGameServerStats001` | one each | what `steam_api.dll` of SDK 1.34 asks for beside the game server; answered, with nothing behind it |

What an engine brings, by the SDK it was built with; every one of these pairs is served:

| Steamworks SDK | asks first for | game server |
| --- | --- | --- |
| 0.99u to 0.99x | `SteamClient006` | `SteamGameServer002` |
| 0.99y | `SteamClient006` | `SteamGameServer003` |
| 1.00 | `SteamClient007` | `SteamGameServer004` |
| 1.01 to 1.03 | `SteamClient007` | `SteamGameServer005`, `008` |
| 1.04 to 1.07 | `SteamClient008` | `SteamGameServer008`, `009` |
| 1.08 to 1.15 | `SteamClient009`, `010`, `011` | `SteamGameServer010` |
| 1.116 to 1.128 | `SteamClient012` | `SteamGameServer011` |
| 1.128x to 1.146 | `SteamClient013` to `019` | `SteamGameServer012` |
| 1.147 to 1.162 | `SteamClient020`, `021` | `SteamGameServer013`, `014`, `015` |
| 1.163 to 1.165 | `SteamClient023` | `SteamGameServer015` |

No public SDK names `SteamGameServer006`, `007` or `016`; the real client serves them all the same, and
so does this one.

The exports an engine's shim resolves are there as well: `CreateInterface`, `Steam_BGetCallback`,
`Steam_FreeLastCallback`, `Steam_GetAPICallResult`, `Steam_ReleaseThreadLocalMemory`,
`Steam_NotifyMissingInterface` and `Steam_IsKnownInterface`. Every interface asked for is logged
(`shim asks for "SteamGameServer011": served`).

## Limitations

- **Dedicated servers only.** A client-style init (`SteamAPI_Init`) in the same process makes the shim load
  Valve's own `steamclient64.dll` from the Steam installation, which shadows this module by name.
- No player-side interfaces beyond the stubs of SDK 1.34: `ISteamUser016`, `ISteamApps005`,
  `ISteamHTTP002`, `ISteamNetworking005` and `ISteamGameServerStats001` are what Valve's
  `steam_api.dll` of that SDK asks for before it lets a game server start. They answer, and return
  nothing an engine could use: no call results, no HTTP request, no P2P. `ISteamFriends` and the rest
  are refused.
- **An engine of an SDK older than 1.34 gets its game server, and nothing else.** The game server of
  every version from 002 on and `SteamMasterServerUpdater001` are served, so the logon, the listing, the
  heartbeats and the datagrams of the game port work through them; but the `steam_api.dll` of such an SDK
  asks beside them for versions of `SteamUser`, `SteamFriends`, `SteamApps` and the rest that this shim
  does not have, and nothing answers there.
- `SteamGameServer002` and `003` carry the Steam2 authentication of 2003 and 2004. Its connects
  (`GSSendSteam2UserConnect`, `GSSendSteam3UserConnect`, `GSSendUserConnect`) are refused - Steam checked
  their keys and cookies, and nothing here can - and `GSRemoveUserConnect` and `GSSendUserStatusResponse`
  answer false, as the real client does. `GSGetSteam2GetEncryptionKeyToSendToNewClient` hands out the
  27 bytes the real client does.
- `BSetServerType` of `SteamGameServer005` to `010` names no app id, as those SDKs had none: the library
  takes it from `steam_appid.txt` or the environment as `InitGameServer` does. A LAN server
  (`bLANMode`) loses the secure flag and gets the private one, as in the real client; any other loses the
  private one.
- **A running Steam wins on the 1.34 generation.** `steam_api.dll` of Steamworks SDK 1.34 - the one in
  Half-Life's folder, which `hlds.exe` goes through - loads the client that
  `HKCU\Software\Valve\Steam\ActiveProcess\SteamClientDll` names while Steam runs, before it looks
  for a `steamclient.dll` of its own. This shim is what that engine gets where no Steam runs, which is
  what a dedicated server machine is. `steam_api64.dll` of 1.58 on loads a local library first.
- No voice: `GetVoice` and `DecompressVoice` answer `k_EVoiceResultNotInitialized`, so an engine's
  Steam voice path decodes nothing.
- No call results: `GetAPICallResult` always reports failure, and `GetServerReputation`,
  `AssociateWithClan` and `ComputeNewPlayerCompatibility` return invalid handles.
- `RestrictPlayersToSteamClan`, the one method `SteamGameServer016` adds, is granted and nothing
  further happens: the real client answers it through a call result. 016 dropped the six deprecated
  methods of 015, and with them the way to set the heartbeat interval: the library's 300 seconds stand
  there.
- No `ISteamNetworkingSockets`, so FakeIP is unavailable.
- `UserHasLicenseForApp` always reports a license; `GetAuthSessionTicket` issues nothing.
- The description is kept as long as the real client keeps it: 63 bytes of the server name and of the
  game description, 31 of the mod directory and of the map name, 127 of the game tags, 2047 of the
  game data. Where the real client cuts a character in half, this one cuts after a whole one.
- Every server-browser reply is one datagram, as the real client's are: a list of rules or of players
  that does not fit its 2048 bytes is cut after a whole one. There is no GoldSrc `'m'` info reply
  unless `TINYSTEAM_A2S_LEGACY` is set.
- The waits between two connection attempts are this shim's own (see [Connection](#connection)); the
  real client draws them at random from a table of its own.

## Connection

Both anonymous logon (`LogOnAnonymous`) and Game Server Login Token logon (`LogOn(token)`) are
supported, and what the engine hears of the connection is what the real client's callbacks say:

- `SteamServersConnected_t` when the logon succeeds.
- `SteamServerConnectFailure_t` for every attempt that fails while the server is off the line. A
  connection that does not come about is `NoConnection`, with `m_bStillRetrying` set: the attempts
  go on, after 2, 5, 15, 30, 60, 120 and 300 seconds, the last cut off at `TINYSTEAM_RETRY_MAX`. An
  attempt the pump gives up on after `TINYSTEAM_CONNECT_BUDGET`, or a logon after
  `TINYSTEAM_LOGON_BUDGET`, counts as one of those. A logon Steam refuses is reported with Steam's
  answer - the extended one where the answer carries it - and `m_bStillRetrying` set as well,
  unless the answer is one the real client does not reconnect after: a refusal of the account or of
  a login token, `RateLimitExceeded`, and `InvalidName` the second time. Nothing more is tried then
  until the engine calls `LogOn` again.
- `SteamServersDisconnected_t` when a logon is lost: with `NoConnection` for a connection that
  dropped, with Steam's reason when Steam logged the server off, and with `OK` for one the engine
  ended with `LogOff` - once the connection is gone, `BLoggedOn` being false from `LogOff` on. The
  real client reconnects after a lost one without another word, unless the reason is one of those it
  does not reconnect after.
- `GSPolicyResponse_t` for every answer Steam gives to the logon status, with the server's secure
  flag - the same answer twice included.

The CMs prefer TCP netfilter endpoints and fall back to WebSocket CMs when TCP endpoints fail or are
unavailable. Their addresses come from the cache file (`TINYSTEAM_CMLIST`), or, on a machine that has
none, from the eight built-in TCP CMs until the Web API has named a list. The background refresh asks
`ISteamDirectory/GetCMList` (collecting both `serverlist` and `serverlist_websockets`, passing the
`CellID` learned at logon) and falls back to `GetCMListForConnect` if needed; a list from the Web API
is asked for again after `TINYSTEAM_CMLIST_MAXAGE`. The request never holds up a logon: it runs in the
background and its list replaces what the attempts draw from.

## Server browser

The server browser knows a server by nothing but its heartbeats, and they are laid out the way the
real client's are: `AMGameServerUpdate`, carrying everything the browser shows - name, map, game
description, tags, game data, product, region, player count and the players by SteamID. Favorites
reach the server by the address that was typed in, the Internet tab only by what the heartbeats
told Steam.

- A heartbeat goes out only for a server the engine advertises (`SetAdvertiseServerActive(true)`;
  `EnableHeartbeats` in `SteamGameServer011` to `013`, `SetActive` of the master server updater before
  011) and that has a name, and only while logged on. The first follows at once, then one every 300
  seconds (`SetMasterServerHeartbeatInterval` sets another - `SetHeartbeatInterval` in
  `SteamGameServer011` to `013` and in the master server updater, and nothing in `016`; a negative one
  is the 300 again), and one ten
  seconds after the description first changed: a burst of changes is reported once.
- `SetAdvertiseServerActive(false)` takes the server off the list at once (`AMGameServerRemove`),
  once a heartbeat has put it there, and stops the heartbeats. `ForceMasterServerHeartbeat` makes
  the next one due at once, under the same conditions: a heartbeat is what puts a server on the
  list, and the real client sends none for a server the engine does not advertise.
- The logon status (`GSServerType`) goes out once per logon, as in the real client, followed by the
  users that connected before the logon (`GSPlayerList`). Its flags are the engine's, with
  `Dedicated` and `Passworded` added as the server is, and `Linux` where it runs on Linux.
- A shared query socket (`MASTERSERVERUPDATERPORT_USEGAMESOCKETSHARE`, what GoldSrc passes) is
  reported as the game port. Sent as it is, every server browser would query port 65535.
- No address is sent. Steam lists the server under the address its connection comes from; the IP
  the engine names is one of its own interfaces, a LAN address behind NAT.

The queries a server browser sends over UDP are answered the way the real client's dispatcher answers
them:

- Only for a server the engine advertises and that has a name (`TINYSTEAM_A2S_ALWAYS` answers anyway),
  and only from nine bytes up: the connectionless header, a type and a challenge.
- `A2S_PLAYER` and `A2S_RULES` want the challenge: a request that does not echo the one it was handed
  gets `S2A_CHALLENGE` and nothing else. So does `A2S_INFO`, unless the request is longer than 999
  bytes or the real client's own `STEAM_GAMESERVER_A2S_INFO_STRICT_LEGACY_PROTOCOL` is set. A
  challenge is keyed on the sender's address and changes every 15 seconds; the one before the current
  still counts, and loopback needs none.
- The info reply names protocol 17 for an AppID above 199 and 48 for the old ones, with an empty
  version. The server's SteamID and game ID are in it for a request that carries nothing behind its
  challenge; one that carries a revision there gets neither.

The address Steam hands out is where the server browser queries over UDP, so the game port has to
be reachable from the internet: a server behind NAT needs a forward for it, and without a public
address it is there for Favorites on the LAN only.

## Players

A user that connects with a GoldSrc / Source connect blob is reported to Steam the way the real
client reports it: with `GSUserPlaying`, carrying the user's SteamID, the address it connected from
and its 20-byte game connect token, while the server is logged on - and otherwise with the
`GSPlayerList` that follows the next logon. `SendUserDisconnect` sends `GSDisconnectNotice`. The
certificate in the blob is checked locally first (Valve's signature, the app id, the expiry), and a
token is good once.

What the engine hears is what the real client's callbacks say:

- `GSClientApprove_t` when Steam approves the user, and nothing else.
- `GSClientDeny_t` when Steam denies the user - unless the engine named the server private
  (`k_eSteamServerFlagPrivate`) - and for a user Steam has said nothing about for five minutes,
  with `SteamValidationStalled`.
- A blob that is refused is reported through `GSClientDeny_t` with `NotLoggedOn` only to an engine
  that handed it over without asking for a SteamID; one that asked gets `false` and nothing else.
  A blob that is not even laid out like one is refused without a word.
- A ticket handed to `BeginAuthSession` goes to Steam in a `ClientAuthList` that is held back a
  second, to gather the tickets of everyone joining at once. The verdict is
  `ValidateAuthTicketResponse_t`, with the owner, once Steam's state for the ticket is past its
  pending ones.

## Environment variables

| Variable | Purpose |
| --- | --- |
| `TINYSTEAM_LOG` | Log file path; no log is written when unset |
| `TINYSTEAM_LOG_MAX_BYTES` | Rotate the log file to `.1` once it exceeds this size in bytes, default `16777216` (16 MiB; `0` disables rotation, otherwise 65536..1073741824) |
| `TINYSTEAM_LOG_FAILURES` | Consecutive write failures after which the log file is given up on, default `3` (1..100) |
| `TINYSTEAM_APPID` | Overrides the AppID (default: `steam_appid.txt`, `SteamAppId`, `SteamGameId`) |
| `TINYSTEAM_CMLIST` | CM list cache file (default `…/TinySteamClient/cmlist.bin`); without a usable cache the eight CMs the real client carries built in serve until the Web API has named a list |
| `TINYSTEAM_CMLIST_OFFLINE` | Non-zero: never ask the Web API for the CM list. The cache file is all there is beyond the eight built-in CMs |
| `TINYSTEAM_CMLIST_MAXAGE` | Hours before the cached CM list is refreshed from the Web API, default `24` (1..8760) |
| `TINYSTEAM_WEBAPI_TIMEOUT` | Seconds one Web API request may take, default `8` (1..120) |
| `TINYSTEAM_WEBAPI_ADDR_TIMEOUT` | Seconds one address of the Web API host may take, default `4` (1..120, never more than `TINYSTEAM_WEBAPI_TIMEOUT`) |
| `TINYSTEAM_WEBAPI_ATTEMPTS` | How often the Web API is asked before a refresh is given up on, default `3` (1..10) |
| `TINYSTEAM_CONNECT_TIMEOUT` | Seconds SteamKit may take to connect to a CM, default `10` (1..120) |
| `TINYSTEAM_CONNECT_BUDGET` | Seconds a connection attempt may take before the pump gives up on it, default `30` (1..600) |
| `TINYSTEAM_LOGON_BUDGET` | Seconds a logon may take before the pump gives up on it, default `30` (1..600) |
| `TINYSTEAM_RETRY_MAX` | Longest wait between two connection attempts in seconds, default `300` (1..3600) |
| `TINYSTEAM_TRACE_MSGS` | `1` = log every message Steam sends |
| `TINYSTEAM_A2S_ALWAYS` | Answer server browser queries even for a server the engine does not advertise |
| `TINYSTEAM_A2S_LEGACY` | Use the GoldSrc `'m'` layout for A2S_INFO |
| `STEAM_GAMESERVER_A2S_INFO_STRICT_LEGACY_PROTOCOL` | The real client's own switch: non-zero, an A2S_INFO is answered outright, without the challenge, and the heartbeats carry no revision |
| `STEAM_GAMESERVER_RATE_LIMIT_200MS` | The real client's own switch: non-zero, limits each remote IPv4 sender to one A2S query per 200 ms (loopback exempt) |
| `TINYSTEAM_A2S_RATE_LIMIT_MS` | Explicit per-IP A2S query spacing in milliseconds (0..60000; overrides `STEAM_GAMESERVER_RATE_LIMIT_200MS` when set) |
| `TINYSTEAM_NOPIN` | Any non-empty value: do not pin the module in the process |

Every variable is read once, when the code that uses it first runs. The ones with a range in
parentheses are whole numbers: a value that does not parse falls back to the default, and one
outside the range is clamped to it.

## Build-time constants

The protocol sizes and the hard bounds the core works within are CMake cache variables rather than
environment variables: they never change with a deployment, so another value means another build.
`Core/BuildConstants.cs.in` is the template they are written into, and `Core/BuildConstants.cs`
holds the defaults, which is what `dotnet build` and the offline checks compile.

| Variable | Default | Purpose |
| --- | --- | --- |
| `TINYSTEAM_A2S_MAX_DATAGRAM` | `2048` | The buffer a server-browser reply is written into, in bytes: what does not fit is left out, as in the real client's (256..65507) |
| `TINYSTEAM_A2S_MAX_STRING_BYTES` | `128` | Longest string of an `A2S_INFO` reply, in bytes; seven of them plus 64 bytes have to fit `TINYSTEAM_A2S_MAX_DATAGRAM` |
| `TINYSTEAM_A2S_MAX_QUEUED` | `256` | How many server-browser replies may wait for the engine (1..4096) |
| `TINYSTEAM_A2S_CHALLENGE_SECONDS` | `15` | How long the secret behind the A2S challenges stays the same, in seconds; a challenge is good in the slice it was issued in and the one after (1..3600) |
| `TINYSTEAM_MAX_BLOB_BYTES` | `1024` | Largest connect blob or server-browser query the engine may hand over, in bytes (1..65536) |
| `TINYSTEAM_MAX_TICKET_BYTES` | `4096` | Largest ticket handed to `BeginAuthSession`, in bytes (1..65536) |
| `TINYSTEAM_TOKEN_MEMORY_MINUTES` | `30` | How long a used game connect token is remembered, in minutes (1..10080) |
| `TINYSTEAM_MAX_TOKENS` | `4096` | How many used game connect tokens are remembered (1..1048576) |

```
cmake -S . -B build -DTINYSTEAM_MAX_BLOB_BYTES=2048
```

Configuring fails on a value that is not a whole number in its range. A reply larger than the
buffer the engine offers to `GetNextOutgoingPacket` is dropped rather than cut, so a larger
`TINYSTEAM_A2S_MAX_DATAGRAM` needs an engine buffer to match.

## Third party

- [SteamKit2](https://github.com/SteamRE/SteamKit): NuGet package `4.0.0-beta.2`, LGPL-2.1. Source is
  redistributable; SteamKit can be replaced or relinked. `Directory.Packages.props` pins its version and
  those of its dependencies.
- Valve "System" public key (RSA-1024, exponent 17, SHA-1 / PKCS#1 v1.5), used to verify App Ownership
  Certificate signatures. Taken from the public [node-steam-crypto](https://github.com/DoctorMcKay/node-steam-crypto)
  (MIT).
- Steamworks SDK: the declarations in `native/include/steamworks.h` are written after Valve's Steamworks
  SDK headers; copyright Valve Corporation. `ISteamClient`, `ISteamGameServer` (015) and `ISteamUtils`
  after the 1.65 headers, the older versions after the headers of the SDKs that name them, 0.99u to
  1.65, laid out as the real client serves them: `ISteamClient006` to `022`,
  `ISteamGameServer002` to `014` and `016`, `ISteamMasterServerUpdater`, `ISteamUtils010`, and the
  interfaces of SDK 1.34 that later SDKs no longer declare (`ISteamUser016`, `ISteamApps005`,
  `ISteamHTTP002`, `ISteamNetworking005`, `ISteamGameServerStats001`), written after that SDK's headers.
  `native/tests/layouts.h` is the list of every slot of every one of them.
