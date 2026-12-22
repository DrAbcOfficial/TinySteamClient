cmake_minimum_required(VERSION 3.21)

# The online check of TinySteamClient: lab.cpp is a host that drives the published library the way
# an engine does, and a probe that asks it over UDP the way a server browser does. It loads the
# library when it runs and links nothing of it, so a C++ compiler is all it takes to build.
#
# A subproject of the root CMakeLists.txt, which builds it when TINYSTEAM_LAB is ON and copies the
# published library next to it. On its own:
#
#   cmake -S lab -B build/lab && cmake --build build/lab --config Release
#
# tinysteam_lab run then loads steamclient64.dll from the directory the program stands in, or the
# one --dll names; tinysteam_lab probe asks any server that runs the shim.
#
# Everything it needs is in this repository: the Steamworks declarations of native/include, which
# are the ones an engine's shim asks by.

if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  project(TinySteamClientLab LANGUAGES CXX)
endif()

get_filename_component(TINYSTEAM_ROOT_DIR "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)

add_executable(tinysteam_lab lab.cpp)
target_compile_features(tinysteam_lab PRIVATE cxx_std_20)
# native/include has the Steamworks declarations an engine's shim asks by, native/tests the lists
# that name every vtable slot of every interface, which the lab goes through version by version.
target_include_directories(tinysteam_lab SYSTEM PRIVATE "${TINYSTEAM_ROOT_DIR}/native/include" "${TINYSTEAM_ROOT_DIR}/native/tests")

if(WIN32)
  target_compile_definitions(tinysteam_lab PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX WIN32_LEAN_AND_MEAN)
  target_compile_options(tinysteam_lab PRIVATE /W4)
  target_link_libraries(tinysteam_lab PRIVATE ws2_32 advapi32)
else()
  find_package(Threads REQUIRED)
  target_link_libraries(tinysteam_lab PRIVATE ${CMAKE_DL_LIBS} Threads::Threads)
  target_compile_options(tinysteam_lab PRIVATE -Wall -Wextra)
endif()

# As a subproject, the library it loads is the one this build publishes: copied next to the program
# once that is done.
if(TARGET tinysteam_core)
  add_dependencies(tinysteam_lab tinysteam_core)
  add_custom_command(TARGET tinysteam_lab POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "${TINYSTEAM_CORE_DIR}/${TINYSTEAM_CLIENT_BINARY}" "$<TARGET_FILE_DIR:tinysteam_lab>"
    VERBATIM)
endif()
