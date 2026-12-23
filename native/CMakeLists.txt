cmake_minimum_required(VERSION 3.21)

# The C++ half of TinySteamClient: the Steamworks interface objects the SDK shim asks of
# steamclient64.dll / steamclient.so, built on the C ABI of the .NET core (Core/, include/tinysteam.h).
# The core and the wrapper are one file: this project only compiles the wrapper to an object file, and
# the .NET SDK's publish links that file together with the core and its runtime.
#
# A subproject of the root CMakeLists.txt, whose tinysteam_core target runs the publish and hands it
# this target's object file. Configured on its own (cmake -S native), it builds just the wrapper
# object, the check of the vtable layouts, and, given the SDK, the check against its headers:
#
#   TINYSTEAM_SDK_DIR    optional: the real Steamworks SDK, the directory that holds steam/. It adds
#                        the tinysteam_steamworks_check target, which holds include/steamworks.h
#                        against the SDK's headers.
#
# Everything the wrapper needs is in this repository; the one directory above native/ is the
# repository root.

# On its own it is the project; as a subproject it is part of TinySteamClient.
if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  project(TinySteamClientNative LANGUAGES CXX)
endif()

get_filename_component(TINYSTEAM_ROOT_DIR "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)

if(TINYSTEAM_SDK_DIR)
  get_filename_component(TINYSTEAM_SDK_DIR "${TINYSTEAM_SDK_DIR}" ABSOLUTE BASE_DIR "${CMAKE_CURRENT_SOURCE_DIR}")
  if(NOT EXISTS "${TINYSTEAM_SDK_DIR}/steam/isteamclient.h")
    message(FATAL_ERROR "Steamworks SDK not found at ${TINYSTEAM_SDK_DIR}; set TINYSTEAM_SDK_DIR to the directory that holds steam/.")
  endif()
endif()

# An object library: the publish does the linking. 32-bit Windows gets the 32-bit library Valve's
# 32-bit shim looks for (steamclient.dll); everything else is 64-bit.
add_library(tinysteam_client OBJECT src/steamclient.cpp)

if(NOT WIN32)
  # Nothing of the wrapper is exported but the entry points it marks itself, and it ends up in a
  # shared library.
  set_target_properties(tinysteam_client PROPERTIES
    POSITION_INDEPENDENT_CODE ON
    CXX_VISIBILITY_PRESET hidden
    VISIBILITY_INLINES_HIDDEN ON)
endif()

# tinysteam.h belongs to the core: it is the contract between the two halves. The Steamworks
# declarations the wrapper implements are written out in include/steamworks.h. tinysteam.h is no
# system header: the compiler's warnings and clang-tidy hold it as they hold the wrapper.
target_include_directories(tinysteam_client PRIVATE "${TINYSTEAM_ROOT_DIR}/include")
target_include_directories(tinysteam_client PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_compile_features(tinysteam_client PRIVATE cxx_std_20)
# The core is linked into the same library as the wrapper: its functions are neither imported
# nor exported.
target_compile_definitions(tinysteam_client PRIVATE TINYSTEAM_STATIC)

if(WIN32)
  # Static CRT, whatever the configuration: the publish is a Release build and links the runtime
  # built with it.
  set_property(TARGET tinysteam_client PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded")
  target_compile_definitions(tinysteam_client PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX WIN32_LEAN_AND_MEAN)
  target_compile_options(tinysteam_client PRIVATE /W4)
else()
  # No RTTI: nothing here dynamic_casts or asks for typeid. With it on, the typeinfo of every
  # interface class is emitted into the object file as an undefined reference to the C++ ABI's
  # type_info vtables (__cxxabiv1::__class_type_info), which live in the C++ runtime library. The
  # publish links no C++ runtime, so on macOS that reference has nothing to resolve against and the
  # final link fails; Linux happens to tolerate it.
  target_compile_options(tinysteam_client PRIVATE -Wall -Wextra -fno-rtti)
endif()

# Prove that every interface class of include/steamworks.h has each method in the vtable slot
# the real client has it: tests/layouts.h names them. With every build and on every platform; needs
# nothing but a C++ compiler.
#   ctest --test-dir <build> -C Release -R layout --output-on-failure
add_executable(tinysteam_layout_check tests/layout_check.cpp)
target_compile_features(tinysteam_layout_check PRIVATE cxx_std_20)
target_include_directories(tinysteam_layout_check PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/include")
enable_testing()
add_test(NAME layout_check COMMAND tinysteam_layout_check)

# Exercise the wrapper's runtime behaviour (exports, interface lookup, FilterText, CheckFileSignature,
# atomic session lifecycle) against in-process stubs of the C ABI.
add_executable(tinysteam_wrapper_check tests/wrapper_check.cpp $<TARGET_OBJECTS:tinysteam_client>)
target_compile_features(tinysteam_wrapper_check PRIVATE cxx_std_20)
target_include_directories(tinysteam_wrapper_check PRIVATE "${TINYSTEAM_ROOT_DIR}/include" "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_compile_definitions(tinysteam_wrapper_check PRIVATE TINYSTEAM_STATIC)
if(WIN32)
  set_property(TARGET tinysteam_wrapper_check PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded")
  target_compile_definitions(tinysteam_wrapper_check PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX WIN32_LEAN_AND_MEAN)
  target_compile_options(tinysteam_wrapper_check PRIVATE /W4)
else()
  find_package(Threads REQUIRED)
  target_link_libraries(tinysteam_wrapper_check PRIVATE ${CMAKE_DL_LIBS} Threads::Threads)
  target_compile_options(tinysteam_wrapper_check PRIVATE -Wall -Wextra -fno-rtti)
endif()
add_test(NAME wrapper_check COMMAND tinysteam_wrapper_check)

# Given the real SDK, prove that include/steamworks.h states the SDK's declarations.
if(TINYSTEAM_SDK_DIR)
  add_executable(tinysteam_steamworks_check tests/steamworks_check.cpp)
  target_compile_features(tinysteam_steamworks_check PRIVATE cxx_std_20)
  target_include_directories(tinysteam_steamworks_check SYSTEM PRIVATE "${TINYSTEAM_SDK_DIR}")
  target_include_directories(tinysteam_steamworks_check PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/include")
  # ctest --test-dir <build> -C Release -R steamworks, with the SDK's directory configured in.
  add_test(NAME steamworks_check COMMAND tinysteam_steamworks_check)
endif()
