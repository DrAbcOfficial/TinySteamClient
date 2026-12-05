#!/bin/sh
# Builds TinySteamClient end to end on Linux and collects the result in dist/linux-x64:
#   1. the .NET core libTinySteamCore.so with its C ABI (Native AOT)
#   2. the C++ wrapper steamclient.so, through CMake
#   3. dist/linux-x64 = both files side by side, ready to drop next to the server executable
#
#   build.sh [clean] [extra CMake arguments...]
#   build.sh clean       delete every intermediate first, then build
#
# Needs the .NET 10 SDK, CMake, a C++ compiler and clang (which the .NET SDK links with);
# SteamKit2 comes from nuget.org when dotnet restores. DOTNET names the dotnet executable if it is
# not in PATH, e.g. DOTNET=$HOME/.dotnet/dotnet.
set -eu
cd "$(dirname "$0")"
DOTNET="${DOTNET:-dotnet}"

case "${1:-}" in
  clean) rm -rf bin obj build dist ;;
esac
case "${1:-}" in clean) shift ;; esac

echo "[1/2] .NET core"
"$DOTNET" publish TinySteamClient.csproj -c Release -r linux-x64 -o build/core-linux --nologo -v q
# NativeAOT names the library after the assembly, without the usual lib prefix.
if [ -f build/core-linux/TinySteamCore.so ]; then
  mv build/core-linux/TinySteamCore.so build/core-linux/libTinySteamCore.so
fi
rm -f build/core-linux/TinySteamCore.so.dbg

echo "[2/2] C++ wrapper"
cmake -S native -B build/native -DCMAKE_BUILD_TYPE=Release "-DTINYSTEAM_CORE_DIR=$PWD/build/core-linux" "$@"
cmake --build build/native --parallel
cmake --install build/native --prefix dist/linux-x64

ls -l dist/linux-x64
