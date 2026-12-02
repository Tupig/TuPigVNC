@echo off
rem ============================================================================
rem TuPigVNC one-click build (zero-config).
rem
rem IMPORTANT: this file MUST stay pure ASCII. cmd.exe parses .cmd files using
rem the console code page (GBK on zh-CN Windows). UTF-8 Chinese comments get
rem mis-decoded and executed as commands in an infinite loop.
rem
rem Why .cmd: project rules forbid .ps1 scripts in-repo.
rem The actual build logic lives in build-support\build.ps1.txt and is executed
rem via Invoke-Expression (PowerShell is built into Windows; no extra deps).
rem
rem   build.cmd                 build native core + WPF frontend
rem   build.cmd -Installer      also build the Inno Setup installer
rem   build.cmd -Clean          wipe tmp\build\ first
rem   build.cmd -Test           run all automated tests (ctest + WPF + e2e)
rem   build.cmd -Coverage       also collect real line coverage (needs dotnet-coverage)
rem   build.cmd -Target Core    build only the native core
rem   build.cmd -Target Wpf     build only the WPF frontend
rem ============================================================================
setlocal EnableDelayedExpansion

rem PowerShell writes UTF-8 Chinese error messages; without this the GBK
rem console shows them as mojibake (still functional, just unreadable).
chcp 65001 >nul

set "BUILD_ROOT=%~dp0"
rem Strip the trailing backslash, but keep it when the repo sits at a drive
rem root (C:\): "C:" is a relative path, "C:\" is absolute.
if "%BUILD_ROOT:~-1%"=="\" set "BUILD_ROOT=%BUILD_ROOT:~0,-1%"
if "%BUILD_ROOT:~-1%"==":" set "BUILD_ROOT=%BUILD_ROOT%\"
set "BUILD_INSTALLER=0"
set "BUILD_CLEAN=0"
set "BUILD_TEST=0"
set "BUILD_COVERAGE=0"
set "BUILD_TARGET="

:parse
if "%~1"=="" goto run
if /i "%~1"=="-Installer" ( set "BUILD_INSTALLER=1" & shift & goto parse )
if /i "%~1"=="--installer" ( set "BUILD_INSTALLER=1" & shift & goto parse )
if /i "%~1"=="-Clean"     ( set "BUILD_CLEAN=1" & shift & goto parse )
if /i "%~1"=="--clean"    ( set "BUILD_CLEAN=1" & shift & goto parse )
if /i "%~1"=="-Test"      ( set "BUILD_TEST=1" & shift & goto parse )
if /i "%~1"=="--test"     ( set "BUILD_TEST=1" & shift & goto parse )
if /i "%~1"=="-Coverage"  ( set "BUILD_COVERAGE=1" & shift & goto parse )
if /i "%~1"=="--coverage" ( set "BUILD_COVERAGE=1" & shift & goto parse )
if /i "%~1"=="-Target" (
    if "%~2"=="" ( echo -Target requires a value: Core or Wpf & goto usage )
    set "BUILD_TARGET=%~2" & shift & shift & goto parse
)
if /i "%~1"=="/?" ( goto usage )
if /i "%~1"=="-h" ( goto usage )
echo Unknown argument: %~1
goto usage

:usage
echo Usage: build.cmd [-Installer] [-Clean] [-Test] [-Coverage] [-Target Core^|Wpf]
exit /b 2

:run
where pwsh >nul 2>nul && (set "PS=pwsh") || (set "PS=powershell")
"%PS%" -NoProfile -ExecutionPolicy Bypass -Command "Get-Content -LiteralPath '%BUILD_ROOT%\build-support\build.ps1.txt' -Raw | Invoke-Expression"

exit /b %ERRORLEVEL%
