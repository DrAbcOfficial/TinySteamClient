@echo off
rem Builds TinySteamClient end to end on Windows and collects the result in dist\win-<arch>:
rem   1. the C++ wrapper in native\, compiled to an object file by CMake
rem   2. the .NET core: Core\TinySteamClient.csproj published with dotnet, whose link puts the
rem      wrapper's object file and the runtime into steamclient64.dll or steamclient.dll
rem   3. dist\win-<arch> = that file, ready to drop next to the server executable
rem CMake drives both: its tinysteam_client target compiles the wrapper, then tinysteam_core publishes
rem the core and hands dotnet the wrapper's object file.
rem
rem   build.cmd [clean] [x64|x86|arm64] [extra CMake arguments...]
rem   build.cmd           build win-x64 into dist\win-x64
rem   build.cmd x86       build win-x86 into dist\win-x86
rem   build.cmd clean     delete every intermediate first, then build
rem
rem Needs the .NET 10 SDK and CMake in PATH. SteamKit2 comes from nuget.org when dotnet restores.
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul || (echo dotnet SDK not found in PATH & exit /b 1)
where cmake >nul 2>nul || (echo CMake not found in PATH & exit /b 1)
if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" set "PATH=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;%PATH%"

if /i "%~1"=="clean" (
    for %%D in (Core\bin Core\obj build dist) do if exist %%D rmdir /s /q %%D
    shift
)

set "ARCH=x64"
set "VS_ARCH=x64"
set "BUILD_DIR=build"
if /i "%~1"=="x64" (
    shift
) else if /i "%~1"=="x86" (
    set "ARCH=x86"
    set "VS_ARCH=Win32"
    set "BUILD_DIR=build-x86"
    shift
) else if /i "%~1"=="arm64" (
    set "ARCH=arm64"
    set "VS_ARCH=ARM64"
    set "BUILD_DIR=build-arm64"
    shift
)

set "EXTRA_ARGS="
:collect_args
if "%~1"=="" goto done_args
set "EXTRA_ARGS=%EXTRA_ARGS% %1"
shift
goto collect_args
:done_args

set "RID=win-%ARCH%"

echo [1/3] Configure (%RID%)
cmake -S . -B "%BUILD_DIR%" -A "%VS_ARCH%" -DTINYSTEAM_RID=%RID%%EXTRA_ARGS% || exit /b 1

echo [2/3] Build
cmake --build "%BUILD_DIR%" --config Release || exit /b 1

echo [3/3] Collect
cmake --install "%BUILD_DIR%" --config Release --prefix "dist\%RID%" || exit /b 1

dir /b "dist\%RID%"
exit /b 0
