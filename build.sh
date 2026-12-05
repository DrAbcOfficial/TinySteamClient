#!/bin/sh
# Builds TinySteamClient end to end on Linux and collects the result in dist/linux-x64:
#   1. the C++ wrapper in native/, compiled to an object file by CMake
#   2. the .NET core: Core/TinySteamClient.csproj published with dotnet, whose link puts the
#      wrapper's object file and the runtime into the one steamclient.so (Native AOT)
#   3. dist/linux-x64 = that file, ready to drop next to the server executable
#
# CMake drives both: its tinysteam_client target compiles the wrapper, then tinysteam_core publishes
# the core and hands dotnet the wrapper's object file.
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
