cmake_minimum_required(VERSION 3.21)

# The C++ half of TinySteamClient: the steamclient64.dll / steamclient.so that the Steamworks SDK
# shim loads. It links against the C ABI of the .NET core built from Core/TinySteamClient.csproj.
#
# A subproject of the root CMakeLists.txt, whose tinysteam_core target publishes the core and names
# it in TINYSTEAM_CORE_TARGET. Configured on its own (cmake -S native), it takes the core from:
#
#   TINYSTEAM_CORE_DIR   publish output of the core: TinySteamCore.lib + TinySteamCore.dll on
#                        Windows, libTinySteamCore.so elsewhere. Defaults to <root>/build/core,
#                        where build.cmd / build.sh publish it.
#   TINYSTEAM_SDK_DIR    optional: the real Steamworks SDK, the directory that holds steam/. It adds
#                        the tinysteam_steamworks_check target, which holds include/steamworks.h
#                        against the SDK's headers.
#
# Everything the wrapper needs is in this repository or on nuget.org; the one directory above
# native/ is the repository root.

# On its own it is the project; as a subproject it is part of TinySteamClient.
if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  project(TinySteamClientNative LANGUAGES CXX)
endif()

get_filename_component(TINYSTEAM_ROOT_DIR "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)

if(NOT TINYSTEAM_CORE_DIR)
  set(TINYSTEAM_CORE_DIR "${TINYSTEAM_ROOT_DIR}/build/core")
endif()
# Normalize to forward slashes: the path is embedded in quotes in the install script.
get_filename_component(TINYSTEAM_CORE_DIR "${TINYSTEAM_CORE_DIR}" ABSOLUTE BASE_DIR "${CMAKE_CURRENT_SOURCE_DIR}")

if(TINYSTEAM_SDK_DIR)
  get_filename_component(TINYSTEAM_SDK_DIR "${TINYSTEAM_SDK_DIR}" ABSOLUTE BASE_DIR "${CMAKE_CURRENT_SOURCE_DIR}")
  if(NOT EXISTS "${TINYSTEAM_SDK_DIR}/steam/isteamclient.h")
    message(FATAL_ERROR "Steamworks SDK not found at ${TINYSTEAM_SDK_DIR}; set TINYSTEAM_SDK_DIR to the directory that holds steam/.")
  endif()
endif()

add_library(tinysteam_client SHARED src/steamclient.cpp)

if(WIN32)
  if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "steamclient64 is a 64-bit library; configure the project for x64.")
  endif()

  set(TINYSTEAM_CORE_LIBRARY "${TINYSTEAM_CORE_DIR}/TinySteamCore.lib")
  set(TINYSTEAM_CORE_BINARY "${TINYSTEAM_CORE_DIR}/TinySteamCore.dll")
  # The SDK shim asks for steamclient64.dll by name.
  set_target_properties(tinysteam_client PROPERTIES OUTPUT_NAME "steamclient64")
else()
  set(TINYSTEAM_CORE_LIBRARY "${TINYSTEAM_CORE_DIR}/libTinySteamCore.so")
  set(TINYSTEAM_CORE_BINARY "${TINYSTEAM_CORE_DIR}/libTinySteamCore.so")
  # Valve's Linux client is steamclient.so without a lib prefix, and the shim looks it up by that
  # name. The core is found next to this library through $ORIGIN.
  set_target_properties(tinysteam_client PROPERTIES
    OUTPUT_NAME "steamclient"
    PREFIX ""
    BUILD_RPATH "$ORIGIN"
    INSTALL_RPATH "$ORIGIN"
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON)
endif()

# Published by tinysteam_core, the core does not exist until that target has run; taken from
# TINYSTEAM_CORE_DIR, it has to be there.
if(TINYSTEAM_CORE_TARGET)
  add_dependencies(tinysteam_client "${TINYSTEAM_CORE_TARGET}")
elseif(NOT EXISTS "${TINYSTEAM_CORE_LIBRARY}")
  message(FATAL_ERROR
    "The core is missing at ${TINYSTEAM_CORE_LIBRARY}. Publish Core/TinySteamClient.csproj for this "
    "platform first (build.cmd / build.sh), or point TINYSTEAM_CORE_DIR at its output.")
endif()

# tinysteam.h belongs to the core: it is the contract between the two halves. The Steamworks
# declarations the wrapper implements are written out in include/steamworks.h.
target_include_directories(tinysteam_client SYSTEM PRIVATE "${TINYSTEAM_ROOT_DIR}/include")
target_include_directories(tinysteam_client PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_compile_features(tinysteam_client PRIVATE cxx_std_17)

if(WIN32)
  # Static CRT: the wrapper then needs nothing beyond the OS. It exchanges only pointers to the
  # caller's memory with the core, so the two runtimes never meet.
  set_property(TARGET tinysteam_client PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
  target_compile_definitions(tinysteam_client PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX WIN32_LEAN_AND_MEAN)
  target_compile_options(tinysteam_client PRIVATE /W4)
else()
  # With the C++ runtime linked in statically the wrapper needs nothing but libc, like Valve's.
  target_link_options(tinysteam_client PRIVATE -static-libstdc++ -static-libgcc)
endif()

# By name, in the core's directory. Nothing then has to exist at generate time, so the core can be
# built by this same project, and the wrapper depends on "libTinySteamCore.so" itself, not on
# wherever the core happened to be at build time.
target_link_directories(tinysteam_client PRIVATE "${TINYSTEAM_CORE_DIR}")
target_link_libraries(tinysteam_client PRIVATE TinySteamCore)

# What a game ships: the wrapper and the core it imports, side by side, next to the server executable.
# (A DLL is a RUNTIME target for CMake, an ELF shared library a LIBRARY one.)
install(TARGETS tinysteam_client RUNTIME DESTINATION . LIBRARY DESTINATION .)
install(FILES "${TINYSTEAM_CORE_BINARY}" DESTINATION .)

# Given the real SDK, prove that include/steamworks.h states the SDK's declarations.
if(TINYSTEAM_SDK_DIR)
  add_executable(tinysteam_steamworks_check tests/steamworks_check.cpp)
  target_compile_features(tinysteam_steamworks_check PRIVATE cxx_std_17)
  target_include_directories(tinysteam_steamworks_check SYSTEM PRIVATE "${TINYSTEAM_SDK_DIR}")
  target_include_directories(tinysteam_steamworks_check PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/include")
endif()
