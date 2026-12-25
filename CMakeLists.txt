cmake_minimum_required(VERSION 3.21)

project(TinySteamClient LANGUAGES CXX)

# TinySteamClient as one CMake project that produces one file: steamclient64.dll on Windows,
# steamclient.so elsewhere. The .NET core (Core/TinySteamClient.csproj, Native AOT) and the C++
# wrapper that the Steamworks SDK shim loads (native/) meet in the C ABI of include/tinysteam.h and
# are linked into that file by the .NET SDK itself.
#
#   tinysteam_client   compiles the wrapper in native/ to an object file
#   tinysteam_core     publishes the core; the publish links the wrapper's object file and the
#                     runtime into <build>/core/steamclient64.dll
#
# cmake --build builds the wrapper first and then publishes; cmake --install puts the file next to
# the server executable. build.cmd (Windows) and build.sh (Linux) do exactly that and collect the
# result in dist/.

# The dotnet executable that publishes the core: DOTNET names it, otherwise it is looked up in PATH.
if(DEFINED ENV{DOTNET})
  set(TINYSTEAM_DOTNET "$ENV{DOTNET}" CACHE FILEPATH "dotnet executable that publishes the core" FORCE)
endif()
find_program(TINYSTEAM_DOTNET dotnet)
if(NOT TINYSTEAM_DOTNET)
  message(FATAL_ERROR "dotnet was not found in PATH; set DOTNET to the .NET SDK's dotnet executable.")
endif()

# The architecture the wrapper is compiled for. The Visual Studio generator reports the processor of
# the host in CMAKE_SYSTEM_PROCESSOR, so "-A ARM64" on an x64 runner would look like an x64 build;
# the platform the generator was asked to build for is what counts there.
set(TINYSTEAM_TARGET_ARCH "${CMAKE_SYSTEM_PROCESSOR}")
if(APPLE AND CMAKE_OSX_ARCHITECTURES)
  list(GET CMAKE_OSX_ARCHITECTURES 0 TINYSTEAM_TARGET_ARCH)
elseif(WIN32 AND CMAKE_VS_PLATFORM_NAME)
  set(TINYSTEAM_TARGET_ARCH "${CMAKE_VS_PLATFORM_NAME}")
endif()

# The RID the publish targets: TINYSTEAM_RID, otherwise the platform and architecture CMake sees.
if(NOT TINYSTEAM_RID)
  if(WIN32)
    if(CMAKE_SIZEOF_VOID_P EQUAL 4)
      set(TINYSTEAM_RID win-x86)
    elseif(TINYSTEAM_TARGET_ARCH MATCHES "^(ARM64|arm64|aarch64)$")
      set(TINYSTEAM_RID win-arm64)
    else()
      set(TINYSTEAM_RID win-x64)
    endif()
  elseif(APPLE)
    if(TINYSTEAM_TARGET_ARCH MATCHES "^(arm64|aarch64)$")
      set(TINYSTEAM_RID osx-arm64)
    else()
      set(TINYSTEAM_RID osx-x64)
    endif()
  elseif(ANDROID)
    if(ANDROID_ABI STREQUAL "arm64-v8a" OR TINYSTEAM_TARGET_ARCH MATCHES "^(aarch64|arm64)$")
      set(TINYSTEAM_RID linux-bionic-arm64)
    elseif(ANDROID_ABI STREQUAL "x86_64" OR TINYSTEAM_TARGET_ARCH MATCHES "^(x86_64|AMD64)$")
      set(TINYSTEAM_RID linux-bionic-x64)
    else()
      message(FATAL_ERROR "TinySteamClient Android supports arm64-v8a (linux-bionic-arm64) and x86_64 (linux-bionic-x64), got ${ANDROID_ABI}/${TINYSTEAM_TARGET_ARCH}.")
    endif()
  elseif(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    if(TINYSTEAM_TARGET_ARCH MATCHES "^(aarch64|arm64)$")
      set(TINYSTEAM_RID linux-arm64)
    else()
      set(TINYSTEAM_RID linux-x64)
    endif()
  else()
    message(FATAL_ERROR "TinySteamClient is not published for ${CMAKE_SYSTEM_NAME}.")
  endif()
endif()

# The wrapper's object file is linked into the library the publish builds for TINYSTEAM_RID, so the
# two have to be of the same platform and architecture: otherwise the link fails in a way that
# says little, or produces a wrapper that is not the one the runtime was built for.
string(REGEX MATCH "^(.+)-([^-]+)$" TINYSTEAM_RID_MATCH "${TINYSTEAM_RID}")
set(TINYSTEAM_RID_OS "${CMAKE_MATCH_1}")
set(TINYSTEAM_RID_ARCH "${CMAKE_MATCH_2}")
if(NOT TINYSTEAM_RID_MATCH)
  message(FATAL_ERROR "TINYSTEAM_RID is \"${TINYSTEAM_RID}\"; it names a platform and an architecture, e.g. win-x64 or linux-bionic-arm64.")
endif()

if(TINYSTEAM_RID_OS STREQUAL "win")
  if(NOT WIN32)
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is for Windows, but the wrapper is being compiled for ${CMAKE_SYSTEM_NAME}.")
  endif()
elseif(TINYSTEAM_RID_OS STREQUAL "linux")
  if(NOT CMAKE_SYSTEM_NAME STREQUAL "Linux")
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is for Linux, but the wrapper is being compiled for ${CMAKE_SYSTEM_NAME}.")
  endif()
elseif(TINYSTEAM_RID_OS STREQUAL "linux-bionic")
  if(NOT ANDROID)
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is for Android, but the wrapper is being compiled for ${CMAKE_SYSTEM_NAME} (pass the NDK android.toolchain.cmake).")
  endif()
elseif(TINYSTEAM_RID_OS STREQUAL "osx")
  if(NOT APPLE)
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is for macOS, but the wrapper is being compiled for ${CMAKE_SYSTEM_NAME}.")
  endif()
else()
  message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is not one of win-x86, win-x64, win-arm64, linux-x64, linux-arm64, linux-bionic-x64, linux-bionic-arm64, osx-x64, osx-arm64.")
endif()

if(TINYSTEAM_RID_ARCH STREQUAL "x86")
  if(NOT CMAKE_SIZEOF_VOID_P EQUAL 4)
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is 32-bit, but the wrapper is being compiled for ${TINYSTEAM_TARGET_ARCH} (${CMAKE_SIZEOF_VOID_P} bytes per pointer).")
  endif()
elseif(TINYSTEAM_RID_ARCH MATCHES "^(x64|arm64)$")
  if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is 64-bit, but the wrapper is being compiled for ${TINYSTEAM_TARGET_ARCH} (${CMAKE_SIZEOF_VOID_P} bytes per pointer).")
  endif()
  if(TINYSTEAM_RID_ARCH STREQUAL "arm64" AND NOT TINYSTEAM_TARGET_ARCH MATCHES "^(ARM64|arm64|aarch64)$")
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is ARM64, but the wrapper is being compiled for ${TINYSTEAM_TARGET_ARCH}.")
  endif()
  if(TINYSTEAM_RID_ARCH STREQUAL "x64" AND TINYSTEAM_TARGET_ARCH MATCHES "^(ARM64|arm64|aarch64)$")
    message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is x64, but the wrapper is being compiled for ${TINYSTEAM_TARGET_ARCH}.")
  endif()
else()
  message(FATAL_ERROR "TINYSTEAM_RID ${TINYSTEAM_RID} is not one of win-x86, win-x64, win-arm64, linux-x64, linux-arm64, linux-bionic-x64, linux-bionic-arm64, osx-x64, osx-arm64.")
endif()

# The online check of lab/: a host that loads the published library and drives it the way an engine
# does, and a probe for its server browser queries. Off by default - no part of what a game ships -
# and built next to the library when on:
#
#   cmake -S . -B build -DTINYSTEAM_LAB=ON
#   build/lab/tinysteam_lab run          # connects to Steam; README.md, Online check
option(TINYSTEAM_LAB "Build the online check, tinysteam_lab" OFF)

# Stamped into the core (and into the Windows file version resource). Empty keeps the project's own.
set(TINYSTEAM_VERSION "" CACHE STRING "Version to stamp into the core, e.g. 1.2.3")
set(TINYSTEAM_VERSION_ARG)
if(TINYSTEAM_VERSION)
  set(TINYSTEAM_VERSION_ARG "-p:Version=${TINYSTEAM_VERSION}")
endif()

# Where the library is published to.
set(TINYSTEAM_CORE_DIR "${CMAKE_BINARY_DIR}/core" CACHE PATH "Directory steamclient64.dll / steamclient.so is published to")

# Constants fixed at build time: the protocol sizes and the hard bounds the core works within. They
# are not deployment knobs - those are the environment variables of README.md - so they are cache
# variables: an integrator who needs another value rebuilds with it. Core/BuildConstants.cs.in is
# the template, and the generated file is compiled in place of the defaults in
# Core/BuildConstants.cs.
set(TINYSTEAM_A2S_MAX_DATAGRAM 2048 CACHE STRING "Largest server-browser reply sent in one datagram, in bytes (256..65507)")
set(TINYSTEAM_A2S_MAX_STRING_BYTES 128 CACHE STRING "Longest string of an A2S_INFO reply, in bytes (16.., and seven of them plus 64 bytes have to fit TINYSTEAM_A2S_MAX_DATAGRAM)")
set(TINYSTEAM_A2S_MAX_QUEUED 256 CACHE STRING "How many server-browser replies may wait for the engine (1..4096)")
set(TINYSTEAM_A2S_CHALLENGE_SECONDS 15 CACHE STRING "How long the secret behind the A2S challenges stays the same, in seconds (1..3600)")
set(TINYSTEAM_MAX_BLOB_BYTES 1024 CACHE STRING "Largest connect blob or server-browser query the engine may hand over, in bytes (1..65536)")
set(TINYSTEAM_MAX_TICKET_BYTES 4096 CACHE STRING "Largest ticket handed to BeginAuthSession, in bytes (1..65536)")
set(TINYSTEAM_TOKEN_MEMORY_MINUTES 30 CACHE STRING "How long a used game connect token is remembered, in minutes (1..10080)")
set(TINYSTEAM_MAX_TOKENS 4096 CACHE STRING "How many used game connect tokens are remembered (1..1048576)")

# Every one of them is written into C# source as a literal: a value that is not a whole number
# would not compile, and one outside its range would break something the code relies on.
function(tinysteam_constant name minimum maximum)
  if(NOT "${${name}}" MATCHES "^[0-9]+$")
    message(FATAL_ERROR "${name} is \"${${name}}\"; it has to be a whole number.")
  endif()
  string(LENGTH "${${name}}" digits)
  if(digits GREATER 9)
    message(FATAL_ERROR "${name} is \"${${name}}\"; it has to be a whole number below 1000000000.")
  endif()
  math(EXPR value "${${name}}")
  if(value LESS minimum OR value GREATER maximum)
    message(FATAL_ERROR "${name} is ${value}; it has to be between ${minimum} and ${maximum}.")
  endif()
endfunction()

tinysteam_constant(TINYSTEAM_A2S_MAX_DATAGRAM 256 65507)
tinysteam_constant(TINYSTEAM_A2S_MAX_STRING_BYTES 16 65507)
tinysteam_constant(TINYSTEAM_A2S_MAX_QUEUED 1 4096)
tinysteam_constant(TINYSTEAM_A2S_CHALLENGE_SECONDS 1 3600)
tinysteam_constant(TINYSTEAM_MAX_BLOB_BYTES 1 65536)
tinysteam_constant(TINYSTEAM_MAX_TICKET_BYTES 1 65536)
tinysteam_constant(TINYSTEAM_TOKEN_MEMORY_MINUTES 1 10080)
tinysteam_constant(TINYSTEAM_MAX_TOKENS 1 1048576)

# An A2S_INFO reply carries up to seven strings - name, map, folder, game, version, spectator name
# and tags - and 36 bytes of fixed fields: all of them at their longest have to stay inside one
# datagram, which is what the truncation is for.
math(EXPR a2s_info_longest "7 * (${TINYSTEAM_A2S_MAX_STRING_BYTES} + 1) + 64")
if(a2s_info_longest GREATER TINYSTEAM_A2S_MAX_DATAGRAM)
  message(FATAL_ERROR "TINYSTEAM_A2S_MAX_STRING_BYTES ${TINYSTEAM_A2S_MAX_STRING_BYTES} makes an A2S_INFO reply of up to ${a2s_info_longest} bytes, which does not fit TINYSTEAM_A2S_MAX_DATAGRAM ${TINYSTEAM_A2S_MAX_DATAGRAM}.")
endif()

set(TINYSTEAM_GENERATED_DIR "${CMAKE_BINARY_DIR}/generated")
file(MAKE_DIRECTORY "${TINYSTEAM_GENERATED_DIR}")
configure_file(Core/BuildConstants.cs.in "${TINYSTEAM_GENERATED_DIR}/TinySteamBuildConstants.cs" @ONLY)

# The file a game ships: the name the SDK shim asks for (Android requires the lib prefix for
# System.loadLibrary and APK nativeLibraryDir extraction).
if(WIN32)
  if(CMAKE_SIZEOF_VOID_P EQUAL 4)
    set(TINYSTEAM_CLIENT_BINARY "steamclient.dll")
  else()
    set(TINYSTEAM_CLIENT_BINARY "steamclient64.dll")
  endif()
elseif(APPLE)
  set(TINYSTEAM_CLIENT_BINARY "steamclient.dylib")
elseif(ANDROID)
  set(TINYSTEAM_CLIENT_BINARY "libsteamclient.so")
else()
  set(TINYSTEAM_CLIENT_BINARY "steamclient.so")
endif()

# Android Native AOT publish invokes the NDK's target-prefixed clang driver (not clang++, so
# libsteamclient.so avoids an unnecessary libc++_shared.so dependency) and llvm-objcopy from PATH.
set(TINYSTEAM_PUBLISH_ENV)
set(TINYSTEAM_ANDROID_PUBLISH_ARGS)
if(ANDROID)
  # On Windows, CMake shortens NDK paths with spaces (e.g. "Program Files") to 8.3 names like
  # CLANG_~1.EXE, preventing Clang from inferring C++ driver mode when linking native test/lab EXEs.
  if(CMAKE_HOST_WIN32)
    if(ANDROID_STL STREQUAL "c++_shared")
      add_link_options(-lc++_shared)
    else()
      add_link_options(-lc++_static -lc++abi)
    endif()
  endif()

  get_filename_component(TINYSTEAM_ANDROID_TOOLCHAIN_BIN "${CMAKE_CXX_COMPILER}" DIRECTORY)
  set(TINYSTEAM_ANDROID_API "${ANDROID_PLATFORM_LEVEL}")
  if(NOT TINYSTEAM_ANDROID_API)
    set(TINYSTEAM_ANDROID_API 24)
  endif()
  if(TINYSTEAM_RID_ARCH STREQUAL "arm64")
    set(TINYSTEAM_ANDROID_TRIPLE "aarch64-linux-android")
  else()
    set(TINYSTEAM_ANDROID_TRIPLE "x86_64-linux-android")
  endif()
  if(CMAKE_HOST_WIN32)
    set(TINYSTEAM_ANDROID_CLANG "${TINYSTEAM_ANDROID_TRIPLE}${TINYSTEAM_ANDROID_API}-clang.cmd")
    set(TINYSTEAM_ANDROID_OBJCOPY "llvm-objcopy.exe")
  else()
    set(TINYSTEAM_ANDROID_CLANG "${TINYSTEAM_ANDROID_TRIPLE}${TINYSTEAM_ANDROID_API}-clang")
    set(TINYSTEAM_ANDROID_OBJCOPY "llvm-objcopy")
  endif()
  if(NOT EXISTS "${TINYSTEAM_ANDROID_TOOLCHAIN_BIN}/${TINYSTEAM_ANDROID_CLANG}")
    message(FATAL_ERROR "Android NDK linker wrapper not found: ${TINYSTEAM_ANDROID_TOOLCHAIN_BIN}/${TINYSTEAM_ANDROID_CLANG}")
  endif()
  file(TO_NATIVE_PATH "${TINYSTEAM_ANDROID_TOOLCHAIN_BIN}" TINYSTEAM_ANDROID_TOOLCHAIN_BIN_NATIVE)
  set(TINYSTEAM_PUBLISH_ENV
    ${CMAKE_COMMAND} -E env --modify "PATH=path_list_prepend:${TINYSTEAM_ANDROID_TOOLCHAIN_BIN_NATIVE}"
  )
  set(TINYSTEAM_ANDROID_PUBLISH_ARGS
    "-p:CppCompilerAndLinker=${TINYSTEAM_ANDROID_CLANG}"
    "-p:ObjCopyName=${TINYSTEAM_ANDROID_OBJCOPY}"
  )
endif()

# native/ adds the check that holds the interface classes of include/steamworks.h against their vtable
# layouts, and, with the real SDK configured in, the one that holds the header against the SDK's
# headers: ctest --test-dir build -C Release --output-on-failure
enable_testing()
add_subdirectory(native)

# The wrapper's object file goes to the publish, which links it into the library together with the
# core. The final link is the .NET SDK's own: its build targets know the runtime libraries and the
# linker flags, none of which is repeated here. Runs on every build; dotnet itself skips what is up
# to date, and a change to the wrapper alone only relinks.
add_custom_target(tinysteam_core ALL
  COMMAND ${TINYSTEAM_PUBLISH_ENV} "${TINYSTEAM_DOTNET}" publish "${CMAKE_CURRENT_SOURCE_DIR}/Core/TinySteamClient.csproj"
          -c Release -r "${TINYSTEAM_RID}" -o "${TINYSTEAM_CORE_DIR}" --nologo -v n
          "-p:NativeBinary=${TINYSTEAM_CORE_DIR}/${TINYSTEAM_CLIENT_BINARY}"
          "-p:TINYSTEAM_WRAPPER_OBJ=$<TARGET_OBJECTS:tinysteam_client>"
          "-p:TINYSTEAM_CONSTANTS_FILE=${TINYSTEAM_GENERATED_DIR}/TinySteamBuildConstants.cs"
          "-p:IlcExportUnmanagedEntrypoints=false"
          ${TINYSTEAM_ANDROID_PUBLISH_ARGS}
          ${TINYSTEAM_VERSION_ARG}
  WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}"
  COMMENT "Publishing the core and the wrapper as one ${TINYSTEAM_CLIENT_BINARY} (${TINYSTEAM_RID})"
  VERBATIM)
add_dependencies(tinysteam_core tinysteam_client)

# Next to the server executable. The .pdb / .dbg the SDK writes beside it stay in the build tree.
install(FILES "${TINYSTEAM_CORE_DIR}/${TINYSTEAM_CLIENT_BINARY}" DESTINATION .)

if(TINYSTEAM_LAB)
  add_subdirectory(lab)
endif()
