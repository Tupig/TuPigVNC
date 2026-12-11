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
rem   build.cmd -Clean          wipe tmp\build\ first
rem   build.cmd -Target Core    build only the native core
rem   build.cmd -Target Wpf     build only the WPF frontend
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
set "BUILD_TARGET="

:parse
if "%~1"=="" goto run
if /i "%~1"=="-Installer" ( set "BUILD_INSTALLER=1" & shift & goto parse )
if /i "%~1"=="--installer" ( set "BUILD_INSTALLER=1" & shift & goto parse )
if /i "%~1"=="-Clean"     ( set "BUILD_CLEAN=1" & shift & goto parse )
if /i "%~1"=="--clean"    ( set "BUILD_CLEAN=1" & shift & goto parse )
if /i "%~1"=="-Target" (
    if "%~2"=="" ( echo -Target requires a value: Core or Wpf & goto usage )
    set "BUILD_TARGET=%~2" & shift & shift & goto parse
)
if /i "%~1"=="/?" ( goto usage )
if /i "%~1"=="-h" ( goto usage )
echo Unknown argument: %~1
goto usage

:usage
echo Usage: build.cmd [-Installer] [-Clean] [-Target Core^|Wpf]
exit /b 2

:run
rem Use the repo-vendored dotnet (zero-config); fall back to PATH if missing.
set "DOTNET_EXE=%BUILD_ROOT%\tool\dotnet\dotnet.exe"
if not exist "%DOTNET_EXE%" (
    where dotnet >nul 2>nul && (set "DOTNET_EXE=dotnet") || (
        echo [ERROR] dotnet not found: %BUILD_ROOT%\tool\dotnet\dotnet.exe
        exit /b 1
    )
)

rem dotnet run --file compiles build.cs into %TEMP%\dotnet\runfile\ BEFORE it
rem runs. -Clean deletes tmp\build\, so TEMP must NOT live under tmp\build\ --
rem otherwise the running build.dll is locked and the delete fails with
rem "Access to the path 'build.dll' is denied". Keep it at tmp\temp.
if not exist "%BUILD_ROOT%\tmp\temp" mkdir "%BUILD_ROOT%\tmp\temp"
set "TEMP=%BUILD_ROOT%\tmp\temp"
set "TMP=%BUILD_ROOT%\tmp\temp"

"%DOTNET_EXE%" run --file "%BUILD_ROOT%\src\build\build.cs"

exit /b %ERRORLEVEL%
