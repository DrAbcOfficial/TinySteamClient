#!/bin/sh
# Builds TinySteamClient end to end on Linux and collects the result in dist/linux-x64:
#   1. the .NET core libTinySteamCore.so with its C ABI (Native AOT)
#   2. the C++ wrapper steamclient.so, through CMake
#   3. dist/linux-x64 = both files side by side, ready to drop next to the server executable
#
# CMake drives both builds: its tinysteam_core target publishes Core/TinySteamClient.csproj with
# dotnet, then tinysteam_client builds the wrapper against it.
#
#   build.sh [clean] [extra CMake arguments...]
#   build.sh clean       delete every intermediate first, then build
#
# Needs the .NET 10 SDK, CMake, a C++ compiler and clang (which the .NET SDK links with);
# SteamKit2 comes from nuget.org when dotnet restores. DOTNET names the dotnet executable if it is
# not in PATH, e.g. DOTNET=$HOME/.dotnet/dotnet.
set -eu
cd "$(dirname "$0")"
case "${1:-}" in
  clean) rm -rf Core/bin Core/obj build dist ;;
esac
case "${1:-}" in clean) shift ;; esac

echo "[1/3] Configure"
cmake -S . -B build -DCMAKE_BUILD_TYPE=Release "$@"

echo "[2/3] Build"
cmake --build build --parallel

echo "[3/3] Collect"
cmake --install build --prefix dist/linux-x64

ls -l dist/linux-x64
