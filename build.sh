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
#   build.sh [clean] [android [arm64|x64]] [extra CMake arguments...]
#   build.sh clean              delete every intermediate first, then build
#   build.sh android [arm64]    cross-build Android libsteamclient.so into dist/linux-bionic-arm64
#
# Needs the .NET 10 SDK, CMake, a C++ compiler and clang (which the .NET SDK links with); Android
# builds also need ANDROID_NDK_HOME / ANDROID_NDK_ROOT / ANDROID_NDK_LATEST_HOME. SteamKit2 comes
# from nuget.org when dotnet restores. DOTNET names the dotnet executable if it is not in PATH,
# e.g. DOTNET=$HOME/.dotnet/dotnet.
set -eu
cd "$(dirname "$0")"
case "${1:-}" in
  clean)
    rm -rf Core/bin Core/obj build build-android-* dist
    shift
    ;;
esac

build_dir="build"
extra_cmake=""
rid=""

if [ "${1:-}" = "android" ]; then
  shift
  android_arch="arm64"
  android_abi="arm64-v8a"
  case "${1:-}" in
    arm64|arm64-v8a)
      android_arch="arm64"
      android_abi="arm64-v8a"
      shift
      ;;
    x64|x86_64)
      android_arch="x64"
      android_abi="x86_64"
      shift
      ;;
  esac
  ndk="${ANDROID_NDK_HOME:-${ANDROID_NDK_ROOT:-${ANDROID_NDK_LATEST_HOME:-}}}"
  if [ -z "$ndk" ] || [ ! -f "$ndk/build/cmake/android.toolchain.cmake" ]; then
    echo "Android NDK not found; set ANDROID_NDK_HOME or ANDROID_NDK_ROOT." >&2
    exit 1
  fi
  rid="linux-bionic-${android_arch}"
  build_dir="build-android-${android_arch}"
  android_api="${ANDROID_API_LEVEL:-24}"
  set -- \
    "-DCMAKE_TOOLCHAIN_FILE=${ndk}/build/cmake/android.toolchain.cmake" \
    "-DANDROID_ABI=${android_abi}" \
    "-DANDROID_PLATFORM=android-${android_api}" \
    "-DTINYSTEAM_RID=${rid}" \
    "$@"
  if command -v ninja >/dev/null 2>&1; then
    set -- -G Ninja "$@"
  fi
fi

# Detect host RID unless already set or explicitly passed via -DTINYSTEAM_RID=<rid>.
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
cmake -S . -B "${build_dir}" -DCMAKE_BUILD_TYPE=Release "$@"

echo "[2/3] Build"
cmake --build "${build_dir}" --parallel

echo "[3/3] Collect"
cmake --install "${build_dir}" --prefix "dist/${rid}"

ls -l "dist/${rid}"
