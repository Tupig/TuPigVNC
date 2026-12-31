@echo off
REM Download and verify the .NET SDK, then unpack it into third_party\dotnet.
REM (Issue #89: the SDK is no longer committed to the repository because the
REM  Microsoft .NET Library license forbids redistributing it.)
REM
REM This script must not depend on dotnet: it is what fetches dotnet.
REM It uses only tools that ship with Windows: curl.exe, certutil.exe, tar.exe.
REM Every line below is a single command with no parenthesised block and no
REM special characters in the comments: cmd mis-parses REM lines that contain
REM a percent sign, a quote or an exclamation mark.
REM
REM Usage: get-dotnet.cmd <target-dir> [version]

setlocal

set "TARGET=%~1"
set "VERSION=%~2"
if "%TARGET%"=="" goto usage
if "%VERSION%"=="" set "VERSION=11.0.101"

REM Official SHA-512 for dotnet-sdk-11.0.101-win-x64.zip, taken from the
REM Microsoft release metadata: release-metadata/11.0/releases.json, then
REM the release with version 11.0.1, then the sdk with version 11.0.101, then
REM the file for win-x64 named dotnet-sdk-win-x64.zip, then its hash.
REM Never use a hash computed from the downloaded file: that only proves
REM the file matches itself.
set "SHA512=990af75124d50732a6a9455cef83ed6bdccb47e46a0aec558cddebcc7767efb7e2d84e1464dbf14f9343d00fbbee24ab43d3a82be0752e0736103a6be73d788f"

set "URL=https://builds.dotnet.microsoft.com/dotnet/Sdk/%VERSION%/dotnet-sdk-%VERSION%-win-x64.zip"
set "MIRROR=https://dotnetcli.azureedge.net/dotnet/Sdk/%VERSION%/dotnet-sdk-%VERSION%-win-x64.zip"

if exist "%TARGET%\dotnet.exe" goto already

REM The cache must stay inside the repo: the system TEMP may point
REM outside G:\VNCView and this project never writes there.
if not defined BUILD_ROOT for %%d in ("%~dp0..\..") do set "BUILD_ROOT=%%~fd\"
set "CACHE=%BUILD_ROOT%logs\cache\dotnet-download"
if not exist "%CACHE%" mkdir "%CACHE%"
set "ZIP=%CACHE%\sdk-%RANDOM%.zip"

echo [dotnet] downloading %URL%
"%SystemRoot%\System32\curl.exe" -f -L --retry 3 --retry-delay 2 --connect-timeout 30 -o "%ZIP%" "%URL%"
if not exist "%ZIP%" goto try_mirror
if exist "%ZIP%" goto verify
:try_mirror
echo [dotnet] trying the mirror source
"%SystemRoot%\System32\curl.exe" -f -L --retry 3 --retry-delay 2 --connect-timeout 30 -o "%ZIP%" "%MIRROR%"
if not exist "%ZIP%" goto failed

:verify
echo [dotnet] verifying sha512
set "ACTUAL="
for /f "usebackq delims=" %%h in (`certutil -hashfile "%ZIP%" SHA512 ^| findstr /r /c:"^[0-9a-fA-F][0-9a-fA-F]*$"`) do set "ACTUAL=%%h"
if "%ACTUAL%"=="" goto hash_failed
if /I "%ACTUAL%"=="%SHA512%" goto hash_ok
echo [dotnet] ERROR: sha512 mismatch
echo [dotnet]   expected %SHA512%
echo [dotnet]   actual   %ACTUAL%
goto failed

:hash_ok
echo [dotnet] sha512 OK
if exist "%TARGET%" rmdir /s /q "%TARGET%"
mkdir "%TARGET%"
REM Use forward slashes for the -C argument: bsdtar reads a colon in
REM a G:\path argument as a remote host spec (host:path) and fails with
REM a cannot-connect-to-G error.
set "TARGET_FS=%TARGET:\=/%"
tar -xf "%ZIP%" -C "%TARGET_FS%"
if not exist "%TARGET%\dotnet.exe" goto flatten_failed
del /q "%ZIP%"
echo [dotnet] installed %TARGET%\dotnet.exe
exit /b 0

:already
echo [dotnet] already present %TARGET%\dotnet.exe
exit /b 0

:hash_failed
echo [dotnet] ERROR: could not read the sha512 value
goto failed

:flatten_failed
echo [dotnet] ERROR: dotnet.exe not found after extraction
goto failed

:failed
echo [dotnet] ERROR: could not obtain the .NET SDK
exit /b 1

:usage
echo usage: get-dotnet.cmd target-dir [version]
exit /b 2
