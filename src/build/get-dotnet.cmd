@echo off
REM Download and verify the .NET SDK, then unpack it into third_party\dotnet.
REM (Issue #89: the vendored SDK was removed from the repository because the
REM  Microsoft .NET Library license forbids redistributing it.)
REM
REM This script must NOT depend on dotnet: it is what fetches dotnet.
REM It uses only tools that ship with Windows: curl.exe, certutil.exe, tar.exe.
REM All comments are ASCII on purpose: cmd mis-parses non-ASCII bytes in
REM comments and tries to execute them as commands.
REM
REM Usage: get-dotnet.cmd <target-dir> [version]

setlocal EnableDelayedExpansion

set "TARGET=%~1"
set "VERSION=%~2"
if "%TARGET%"=="" (
    echo usage: get-dotnet.cmd target-dir [version]
    exit /b 2
)
if "%VERSION%"=="" set "VERSION=11.0.101"

REM Official SHA-512 for dotnet-sdk-11.0.101-win-x64.zip, taken from the
REM Microsoft release metadata:
REM   release-metadata/11.0/releases.json
REM   -> releases[].release-version == "11.0.1"
REM   -> sdks[].version == "11.0.101"
REM   -> files[].rid == "win-x64" and name == "dotnet-sdk-win-x64.zip"
REM   -> hash
REM Never replace this with a hash computed from a downloaded file: that
REM would only prove the file matches itself.
set "SHA512=990af75124d50732a6a9455cef83ed6bdccb47e46a0aec558cddebcc7767efb7e2d84e1464dbf14f9343d00fbbee24ab43d3a82be0752e0736103a6be73d788f"

set "URL=https://builds.dotnet.microsoft.com/dotnet/Sdk/%VERSION%/dotnet-sdk-%VERSION%-win-x64.zip"
set "MIRROR=https://dotnetcli.azureedge.net/dotnet/Sdk/%VERSION%/dotnet-sdk-%VERSION%-win-x64.zip"

REM Work inside the target's parent directory, NOT %TEMP%.
REM Reasons:
REM  - %TEMP% may point outside the repo (this project's rules forbid
REM    writing outside G:\VNCView).
REM  - the temp dir and the target may be on different volumes, which
REM    breaks cross-directory moves.
REM The work dir sits next to the target, so the final swap is same-volume.
for %%d in ("%TARGET%") do set "PARENT=%%~dpd"
if not exist "%PARENT%" mkdir "%PARENT%" >nul 2>&1
set "WORK=%PARENT%.tupig-dotnet-tmp"
if exist "%WORK%" rmdir /s /q "%WORK%"
mkdir "%WORK%" >nul 2>&1
if not exist "%WORK%" (
    echo [dotnet] ERROR: cannot create the work directory: %WORK%
    exit /b 3
)
set "ZIP=%WORK%\sdk.zip"

REM ---- pick a downloader ----
set "CURL="
if exist "%SystemRoot%\System32\curl.exe" set "CURL=%SystemRoot%\System32\curl.exe"
if not defined CURL (
    for /f "delims=" %%i in ('where curl.exe 2^>nul') do (
        if not defined CURL set "CURL=%%i"
    )
)
if not defined CURL (
    echo [dotnet] ERROR: curl.exe not found; cannot download the SDK.
    echo [dotnet] Install curl or place the SDK at: %TARGET%
    exit /b 3
)

REM ---- try the primary URL, then the mirror ----
set "OK="
call :download "%URL%" && set "OK=1"
if not defined OK (
    echo [dotnet] primary URL failed, trying mirror...
    call :download "%MIRROR%" && set "OK=1"
)
if not defined OK (
    echo [dotnet] ERROR: download failed from both URLs.
    rmdir /s /q "%WORK%" 2>nul
    exit /b 4
)

REM ---- verify the hash before installing anything ----
echo [dotnet] verifying sha512...
REM certutil's output is localized (the header line is Chinese on zh-CN), so
REM do NOT parse it by position. Match the hash line by shape instead: a
REM line that is exactly 128 hex characters.
set "ACTUAL="
for /f "usebackq delims=" %%h in (`certutil -hashfile "%ZIP%" SHA512 ^| findstr /r /c:"^[0-9a-fA-F][0-9a-fA-F]*$"`) do (
    set "H=%%h"
    if "!H:~128!"=="" set "ACTUAL=!H!"
)
if not defined ACTUAL (
    echo [dotnet] ERROR: could not extract the sha512 value.
    rmdir /s /q "%WORK%" 2>nul
    exit /b 5
)
REM certutil prints the hash lowercased with no separators.
if /I not "!ACTUAL!"=="%SHA512%" (
    echo [dotnet] ERROR: sha512 mismatch.
    echo [dotnet]   expected: %SHA512%
    echo [dotnet]   actual  : !ACTUAL!
    echo [dotnet] Refusing to install an unverified package.
    rmdir /s /q "%WORK%" 2>nul
    exit /b 6
)
echo [dotnet] sha512 OK

REM ---- unpack straight into the target directory ----
REM Do NOT extract to a temp dir and move it: "move" of a directory tree
REM fails with "Access is denied" in some cases (and the temp dir may be on
REM a different volume). Extract in place instead, and only move the SDK
REM to the target AFTER the content is verified.
if exist "%TARGET%" rmdir /s /q "%TARGET%"
mkdir "%TARGET%" >nul 2>&1
tar -xf "%ZIP%" -C "%TARGET%"
if errorlevel 1 (
    echo [dotnet] ERROR: extraction failed.
    rmdir /s /q "%TARGET%" 2>nul
    rmdir /s /q "%WORK%" 2>nul
    exit /b 7
)

REM The zip has a single top-level folder; flatten it.
set "TOP="
for /f "delims=" %%d in ('dir /b /ad "%TARGET%"') do (
    if not defined TOP set "TOP=%%d"
)
if defined TOP (
    if exist "%TARGET%\%TOP%\dotnet.exe" (
        rem Move the contents up one level, then drop the now-empty folder.
        for /f "delims=" %%f in ('dir /b /a "%TARGET%\%TOP%"') do (
            move /y "%TARGET%\%TOP%\%%f" "%TARGET%\" >nul
        )
        rmdir /s /q "%TARGET%\%TOP%" >nul 2>&1
    )
)

if not exist "%TARGET%\dotnet.exe" (
    echo [dotnet] ERROR: dotnet.exe not found in the extracted package.
    rmdir /s /q "%TARGET%" 2>nul
    rmdir /s /q "%WORK%" 2>nul
    exit /b 8
)

rmdir /s /q "%WORK%" 2>nul
echo [dotnet] installed: %TARGET%\dotnet.exe
exit /b 0

:download
set "DL_URL=%~1"
echo [dotnet] downloading: %DL_URL%
"%CURL%" -f -L --retry 3 --retry-delay 2 --connect-timeout 30 -o "%ZIP%" "%DL_URL%"
exit /b %ERRORLEVEL%
