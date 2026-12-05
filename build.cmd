@echo off
rem Builds TinySteamClient end to end and collects the result in dist\win-x64:
rem   1. the .NET core: TinySteamCore.dll with its C ABI, plus the TinySteamCore.lib the wrapper links
rem   2. the C++ wrapper steamclient64.dll, through CMake
rem   3. dist\win-x64 = both files side by side, ready to drop next to the server executable
rem CMake drives both builds: its tinysteam_core target publishes Core\TinySteamClient.csproj with
rem dotnet, then tinysteam_client builds the wrapper against it.
rem
rem   build.cmd           build
rem   build.cmd clean     delete every intermediate first, then build
rem
rem Needs the .NET 10 SDK and CMake in PATH. SteamKit2 comes from nuget.org when dotnet restores.
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul || (echo dotnet SDK not found in PATH & exit /b 1)
where cmake >nul 2>nul || (echo CMake not found in PATH & exit /b 1)

if /i "%~1"=="clean" (
    for %%D in (Core\bin Core\obj build dist) do if exist %%D rmdir /s /q %%D
)

echo [1/3] Configure
cmake -S . -B build -A x64 || exit /b 1

echo [2/3] Build
cmake --build build --config Release || exit /b 1

echo [3/3] Collect
cmake --install build --config Release --prefix dist\win-x64 || exit /b 1

dir /b dist\win-x64
exit /b 0
