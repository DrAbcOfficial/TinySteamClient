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

# The .NET publish takes a runtime identifier where CMake has a system name.
if(CMAKE_SYSTEM_NAME STREQUAL "Windows")
  set(TINYSTEAM_RID win-x64)
elseif(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  set(TINYSTEAM_RID linux-x64)
else()
  message(FATAL_ERROR "TinySteamClient is published for win-x64 and linux-x64, not for ${CMAKE_SYSTEM_NAME}.")
endif()

# Where the library is published to.
set(TINYSTEAM_CORE_DIR "${CMAKE_BINARY_DIR}/core" CACHE PATH "Directory steamclient64.dll / steamclient.so is published to")

# The file a game ships: the name the SDK shim asks for.
if(WIN32)
  set(TINYSTEAM_CLIENT_BINARY "steamclient64.dll")
else()
  set(TINYSTEAM_CLIENT_BINARY "steamclient.so")
endif()

add_subdirectory(native)

# The wrapper's object file goes to the publish, which links it into the library together with the
# core. The final link is the .NET SDK's own: its build targets know the runtime libraries and the
# linker flags, none of which is repeated here. Runs on every build; dotnet itself skips what is up
# to date, and a change to the wrapper alone only relinks.
add_custom_target(tinysteam_core ALL
  COMMAND "${TINYSTEAM_DOTNET}" publish "${CMAKE_CURRENT_SOURCE_DIR}/Core/TinySteamClient.csproj"
          -c Release -r "${TINYSTEAM_RID}" -o "${TINYSTEAM_CORE_DIR}" --nologo -v q
          "-p:NativeBinary=${TINYSTEAM_CORE_DIR}/${TINYSTEAM_CLIENT_BINARY}"
          "-p:TINYSTEAM_WRAPPER_OBJ=$<TARGET_OBJECTS:tinysteam_client>"
          "-p:IlcExportUnmanagedEntrypoints=false"
  WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}"
  COMMENT "Publishing the core and the wrapper as one ${TINYSTEAM_CLIENT_BINARY} (${TINYSTEAM_RID})"
  VERBATIM)
add_dependencies(tinysteam_core tinysteam_client)

# Next to the server executable. The .pdb / .dbg the SDK writes beside it stay in the build tree.
install(FILES "${TINYSTEAM_CORE_DIR}/${TINYSTEAM_CLIENT_BINARY}" DESTINATION .)
