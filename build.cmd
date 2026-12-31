@echo off
rem ============================================================================
rem TuPigVNC one-click build (zero-config).
rem
rem IMPORTANT: this file MUST stay pure ASCII. cmd.exe parses .cmd files using
rem the console code page (GBK on zh-CN Windows). UTF-8 Chinese comments get
rem mis-decoded and executed as commands in an infinite loop.
rem
rem Why .cmd: project rules forbid .ps1 scripts in-repo.
rem The actual build logic lives in src\build\build.cs (a .NET file-based
rem C# app, run with `dotnet run --file`). C# handles System.Text.Json
rem natively, which the deps.json rewrite needs.
rem
rem   build.cmd                 build native core + WPF frontend
rem   build.cmd -Installer      also build the Inno Setup installer
rem   build.cmd -Clean          wipe logs\cache\build\ first
rem
rem This repo is the production environment: no test wiring of any kind.
rem ============================================================================
setlocal EnableDelayedExpansion

rem The C# build script writes UTF-8 Chinese messages; without this the GBK
rem console shows them as mojibake (still functional, just unreadable).
chcp 65001 >nul

set "BUILD_ROOT=%~dp0"
rem Strip the trailing backslash, but keep it when the repo sits at a drive
rem root (C:\): "C:" is a relative path, "C:\" is absolute.
if "%BUILD_ROOT:~-1%"=="\" set "BUILD_ROOT=%BUILD_ROOT:~0,-1%"
if "%BUILD_ROOT:~-1%"==":" set "BUILD_ROOT=%BUILD_ROOT%\"
set "BUILD_INSTALLER=0"
set "BUILD_CLEAN=0"


:parse
if "%~1"=="" goto run
if /i "%~1"=="-Installer" ( set "BUILD_INSTALLER=1" & shift & goto parse )
if /i "%~1"=="--installer" ( set "BUILD_INSTALLER=1" & shift & goto parse )
if /i "%~1"=="-Clean"     ( set "BUILD_CLEAN=1" & shift & goto parse )
if /i "%~1"=="--clean"    ( set "BUILD_CLEAN=1" & shift & goto parse )
if /i "%~1"=="/?" ( goto usage )
if /i "%~1"=="-h" ( goto usage )
echo Unknown argument: %~1
goto usage

:usage
echo Usage: build.cmd [-Installer] [-Clean]
exit /b 2

:run
rem Keep TEMP/TMP inside the repo for the WHOLE run, including the SDK
rem download below. The system TEMP may point outside G:\VNCView, which
rem this project must not write to.
if not exist "%BUILD_ROOT%\logs\cache\build-temp" mkdir "%BUILD_ROOT%\logs\cache\build-temp"
set "TEMP=%BUILD_ROOT%\logs\cache\build-temp"
set "TMP=%BUILD_ROOT%\logs\cache\build-temp"

rem Use the repo-local dotnet SDK. Since 2026-12-31 (#89) the SDK is no
rem longer committed to the repository: its Microsoft .NET Library license
rem forbids redistributing it, and the repository is public. When it is
rem missing we fetch it from Microsoft's official CDN and verify the
rem published SHA-512 before unpacking.
rem
rem The download lives in src\build\get-dotnet.cmd because it must run
rem BEFORE any dotnet exists -- bootstrapping through build.cs would need
rem a working SDK first, and the system SDK may be too old for file-based
rem C# scripts (they need .NET 10+).
set "DOTNET_EXE=%BUILD_ROOT%\third_party\dotnet\dotnet.exe"
if not exist "%DOTNET_EXE%" (
    echo [build] .NET SDK not found. Downloading the pinned version 11.0.101...
    echo [build] (this happens once; the SDK is verified against Microsoft's published SHA-512)
    call "%BUILD_ROOT%\src\build\get-dotnet.cmd" "%BUILD_ROOT%\third_party\dotnet" 11.0.101
    if errorlevel 1 (
        echo [ERROR] Could not obtain the .NET SDK.
        echo [ERROR] If this machine has no internet access, download it manually from:
        echo [ERROR]   https://dotnet.microsoft.com/download/dotnet/11.0
        echo [ERROR] and unpack it to: %BUILD_ROOT%\third_party\dotnet
        exit /b 1
    )
)
if not exist "%DOTNET_EXE%" (
    echo [ERROR] dotnet not found: %DOTNET_EXE%
    exit /b 1
)

rem dotnet run --file compiles build.cs into %TEMP%\dotnet\runfile\ BEFORE it
rem runs. -Clean deletes logs\cache\build\, so TEMP must NOT live under it --
rem otherwise the running build.dll is locked and the delete fails with
rem "Access to the path 'build.dll' is denied". Keep it under logs\cache\build-temp.

set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"
set "DOTNET_CLI_HOME=%BUILD_ROOT%\logs\cache\dotnet\cli-home"
set "NUGET_PACKAGES=%BUILD_ROOT%\logs\cache\nuget\packages"
set "DOTNET_GENERATE_ASPNET_CERTIFICATE=false"
"%DOTNET_EXE%" run --file "%BUILD_ROOT%\src\build\build.cs"

exit /b %ERRORLEVEL%
