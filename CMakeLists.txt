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

# The RID the publish targets: TINYSTEAM_RID, otherwise the platform and architecture CMake sees.
if(NOT TINYSTEAM_RID)
  if(WIN32)
    if(CMAKE_SIZEOF_VOID_P EQUAL 4)
      set(TINYSTEAM_RID win-x86)
    elseif(CMAKE_SYSTEM_PROCESSOR MATCHES "^(ARM64|arm64|aarch64)$")
      set(TINYSTEAM_RID win-arm64)
    else()
      set(TINYSTEAM_RID win-x64)
    endif()
  elseif(APPLE)
    if(CMAKE_SYSTEM_PROCESSOR MATCHES "^(arm64|aarch64)$")
      set(TINYSTEAM_RID osx-arm64)
    else()
      set(TINYSTEAM_RID osx-x64)
    endif()
  elseif(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    if(CMAKE_SYSTEM_PROCESSOR MATCHES "^(aarch64|arm64)$")
      set(TINYSTEAM_RID linux-arm64)
    else()
      set(TINYSTEAM_RID linux-x64)
    endif()
  else()
    message(FATAL_ERROR "TinySteamClient is not published for ${CMAKE_SYSTEM_NAME}.")
  endif()
endif()

# Stamped into the core (and into the Windows file version resource). Empty keeps the project's own.
set(TINYSTEAM_VERSION "" CACHE STRING "Version to stamp into the core, e.g. 1.2.3")
set(TINYSTEAM_VERSION_ARG)
if(TINYSTEAM_VERSION)
  set(TINYSTEAM_VERSION_ARG "-p:Version=${TINYSTEAM_VERSION}")
endif()

# Where the library is published to.
set(TINYSTEAM_CORE_DIR "${CMAKE_BINARY_DIR}/core" CACHE PATH "Directory steamclient64.dll / steamclient.so is published to")

# The file a game ships: the name the SDK shim asks for.
if(WIN32)
  if(CMAKE_SIZEOF_VOID_P EQUAL 4)
    set(TINYSTEAM_CLIENT_BINARY "steamclient.dll")
  else()
    set(TINYSTEAM_CLIENT_BINARY "steamclient64.dll")
  endif()
elseif(APPLE)
  set(TINYSTEAM_CLIENT_BINARY "steamclient.dylib")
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
          ${TINYSTEAM_VERSION_ARG}
  WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}"
  COMMENT "Publishing the core and the wrapper as one ${TINYSTEAM_CLIENT_BINARY} (${TINYSTEAM_RID})"
  VERBATIM)
add_dependencies(tinysteam_core tinysteam_client)

# Next to the server executable. The .pdb / .dbg the SDK writes beside it stay in the build tree.
install(FILES "${TINYSTEAM_CORE_DIR}/${TINYSTEAM_CLIENT_BINARY}" DESTINATION .)
