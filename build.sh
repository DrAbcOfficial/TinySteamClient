#!/bin/sh
# Builds TinySteamClient end to end on Linux or macOS and collects the result in dist/<rid>:
#   1. the C++ wrapper in native/, compiled to an object file by CMake
#   2. the .NET core: Core/TinySteamClient.csproj published with dotnet, whose link puts the
#      wrapper's object file and the runtime into the one steamclient.so / steamclient.dylib (Native AOT)
#   3. dist/<rid> = that file, ready to drop next to the server executable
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
  clean)
    rm -rf Core/bin Core/obj build dist
    shift
    ;;
esac

# Detect host RID unless the caller explicitly passes -DTINYSTEAM_RID=<rid>.
rid=""
for arg in "$@"; do
  case "$arg" in
    -DTINYSTEAM_RID=*) rid="${arg#-DTINYSTEAM_RID=}" ;;
  esac
done
if [ -z "$rid" ]; then
  os_name="$(uname -s)"
  arch_name="$(uname -m)"
  case "$os_name" in
    Darwin) os_rid="osx" ;;
    *)      os_rid="linux" ;;
  esac
  case "$arch_name" in
    arm64|aarch64) arch_rid="arm64" ;;
    *)             arch_rid="x64" ;;
  esac
  rid="${os_rid}-${arch_rid}"
fi

echo "[1/3] Configure (${rid})"
cmake -S . -B build -DCMAKE_BUILD_TYPE=Release "$@"

echo "[2/3] Build"
cmake --build build --parallel

echo "[3/3] Collect"
cmake --install build --prefix "dist/${rid}"

ls -l "dist/${rid}"
