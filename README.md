# TinySteamClient

A lightweight, standalone Steam client library for GoldSrc dedicated servers, built on [SteamKit2](https://github.com/SteamRE/SteamKit). Drop it next to your server executable—no Steam client installation required.

## Installation

Download the binary for your platform from the releases page and place it next to the server executable:

| Platform | File |
| --- | --- |
| Windows x64, Windows ARM64 | `steamclient64.dll` |
| Windows x86 (classic 32-bit GoldSrc, e.g. `hlds.exe`) | `steamclient.dll` |
| Linux x64, Linux ARM64 | `steamclient.so` |
| Android ARM64 (`arm64-v8a`), Android x64 (`x86_64`) | `libsteamclient.so` |
| macOS x64, macOS ARM64 | `steamclient.dylib` |

> **Windows note:** On 32-bit servers using Steamworks SDK 1.34 (`steam_api.dll`, such as `hlds.exe`), a running Steam client on the same machine takes precedence over the local `steamclient.dll`. Run the server on a machine without Steam running.

> **Android note:** Targets API 24+. Requires `libssl.so` / `libcrypto.so` and `SSL_CERT_FILE` pointing to a PEM CA bundle so TLS connections to Steam succeed.

## Configuration

The library works out of the box with no extra setup. It reads the AppID from `steam_appid.txt`, `SteamAppId`, or `SteamGameId` and supports both anonymous and Game Server Login Token (GSLT) logon.

Common environment variables:

| Variable | Description |
| --- | --- |
| `TINYSTEAM_LOG` | Path to a log file (logging is disabled when unset) |
| `TINYSTEAM_APPID` | Override the server AppID |
| `TINYSTEAM_CMLIST` | Custom path for the cached Steam server list (`cmlist.bin`) |
| `TINYSTEAM_CMLIST_OFFLINE` | Set non-zero to disable fetching the server list from the Steam Web API |
| `TINYSTEAM_A2S_ALWAYS` | Answer server-browser queries even when the server is not advertising |
| `TINYSTEAM_A2S_LEGACY` | Use the legacy GoldSrc `'m'` format for `A2S_INFO` replies |
| `STEAM_GAMESERVER_A2S_INFO_STRICT_LEGACY_PROTOCOL` | Set non-zero to answer `A2S_INFO` immediately without a challenge |
| `STEAM_GAMESERVER_RATE_LIMIT_200MS` | Set non-zero to limit remote IPv4 senders to one A2S query per 200 ms |

## Server Browser & Networking

- Steam lists your server using the public IP your connection comes from.
- Forward your **game port (UDP)** through NAT/firewall so players on the Internet server browser can query it. Without port forwarding, the server is only reachable on LAN / via Favorites.

## Limitations

- **Dedicated servers only.** Not intended for game clients (`SteamAPI_Init`).
- **No Steam voice**, **no P2P / HTTP / Friends / FakeIP**, and **no auth session tickets or call results**.
- **Older SDKs (< 1.34)** receive the game server and master server updater interfaces only; additional player-side interfaces requested by their `steam_api.dll` are not implemented.

## Build from Source

Requires the .NET 10 SDK, CMake, and a C++ compiler (plus Android NDK for Android).

```sh
build.cmd          # Windows → dist\win-x64\steamclient64.dll
./build.sh         # Linux   → dist/linux-x64/steamclient.so
./build.sh android # Android → dist/linux-bionic-arm64/libsteamclient.so
```

## Documentation & License

For architecture, supported interface versions, protocol details, all environment variables, build-time constants, tests, and online verification tools, see [AGENTS.md](AGENTS.md).

Licensed under [LICENSE](LICENSE). Built with [SteamKit2](https://github.com/SteamRE/SteamKit) (LGPL-2.1).
