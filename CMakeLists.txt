cmake_minimum_required(VERSION 3.21)

project(TinySteamClient LANGUAGES CXX)

# TinySteamClient as one CMake project: the .NET core and the C++ wrapper that the Steamworks SDK
# shim loads, meeting in the C ABI of include/tinysteam.h.
#
#   tinysteam_core     publishes Core/TinySteamClient.csproj (Native AOT) into <build>/core
#   tinysteam_client   the wrapper in native/, built against the core's import library
#
# cmake --build publishes the core first and then builds the wrapper; cmake --install puts the two
# files side by side, ready to drop next to the server executable. build.cmd (Windows) and build.sh
# (Linux) do exactly that and collect the result in dist/.

# The dotnet executable that publishes the core: DOTNET names it, otherwise it is looked up in PATH.
if(DEFINED ENV{DOTNET})
  set(TINYSTEAM_DOTNET "$ENV{DOTNET}" CACHE FILEPATH "dotnet executable that publishes the core" FORCE)
endif()
find_program(TINYSTEAM_DOTNET dotnet)
if(NOT TINYSTEAM_DOTNET)
  message(FATAL_ERROR "dotnet was not found in PATH; set DOTNET to the .NET SDK's dotnet executable.")
endif()

# The .NET publish takes a runtime identifier where CMake has a system name.
if(CMAKE_SYSTEM_NAME STREQUAL "Windows")
  set(TINYSTEAM_RID win-x64)
elseif(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  set(TINYSTEAM_RID linux-x64)
else()
  message(FATAL_ERROR "TinySteamClient is published for win-x64 and linux-x64, not for ${CMAKE_SYSTEM_NAME}.")
endif()

# Where the core is published and linked from. Configured on its own (cmake -S native), native/ reads
# the same variable to find the core that was published here.
set(TINYSTEAM_CORE_DIR "${CMAKE_BINARY_DIR}/core" CACHE PATH "Directory the .NET core is published to and linked from")
# The target native/ waits for, so that the core need not exist at configure time.
set(TINYSTEAM_CORE_TARGET tinysteam_core)

set(TINYSTEAM_PUBLISH
  COMMAND "${TINYSTEAM_DOTNET}" publish "${CMAKE_CURRENT_SOURCE_DIR}/Core/TinySteamClient.csproj"
          -c Release -r "${TINYSTEAM_RID}" -o "${TINYSTEAM_CORE_DIR}" --nologo -v q)
if(NOT WIN32)
  # NativeAOT names the library after the assembly, without the usual lib prefix. The linker wants it.
  list(APPEND TINYSTEAM_PUBLISH
    COMMAND "${CMAKE_COMMAND}" -E rename "${TINYSTEAM_CORE_DIR}/TinySteamCore.so" "${TINYSTEAM_CORE_DIR}/libTinySteamCore.so"
    COMMAND "${CMAKE_COMMAND}" -E rm -f "${TINYSTEAM_CORE_DIR}/TinySteamCore.so.dbg")
endif()

# Runs on every build; dotnet itself skips what is up to date.
add_custom_target(tinysteam_core ${TINYSTEAM_PUBLISH}
  WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}"
  COMMENT "Publishing the .NET core (${TINYSTEAM_RID})"
  VERBATIM)

add_subdirectory(native)
