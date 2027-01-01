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
if errorlevel 1 goto try_mirror
if not exist "%ZIP%" goto try_mirror
if exist "%ZIP%" goto verify
:try_mirror
echo [dotnet] trying the mirror source
"%SystemRoot%\System32\curl.exe" -f -L --retry 3 --retry-delay 2 --connect-timeout 30 -o "%ZIP%" "%MIRROR%"
if errorlevel 1 goto failed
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
REM Unpack into a staging directory that lives NEXT TO the target, then swap.
REM Why not unpack straight into %TARGET%:
REM  - the old version deleted %TARGET% before extracting, so a failure
REM    (bad zip, tar error, full disk) destroyed a working SDK and left
REM    nothing behind;
REM  - a half-extracted tree containing dotnet.exe would pass the
REM    "already present" check on the next run and be treated as complete.
REM Staging keeps the previous SDK intact until we know the new one is good.
set "STAGE=%TARGET%.staging"
if exist "%STAGE%" rmdir /s /q "%STAGE%"
mkdir "%STAGE%"
if errorlevel 1 goto stage_failed
REM Call the Windows tar by ABSOLUTE PATH. A bare "tar" resolves through
REM PATH, where Git Bash's GNU tar often comes first; GNU tar reads the
REM colon in "G:/..." as an rsync-style remote host spec and fails with
REM "Cannot connect to G: resolve failed" even though the file is fine.
REM curl and certutil above are already pinned the same way.
REM Both -f and -C also use forward slashes so no colon is mistaken for
REM a host separator by either implementation.
set "ZIP_FS=%ZIP:\=/%"
set "STAGE_FS=%STAGE:\=/%"
"%SystemRoot%\System32\tar.exe" -xf "%ZIP_FS%" -C "%STAGE_FS%"
if errorlevel 1 goto extract_failed
if not exist "%STAGE%\dotnet.exe" goto extract_failed
REM Extraction succeeded: replace the old tree. If the old tree is locked
REM (a dotnet process is running) we stop here and leave it untouched.
if exist "%TARGET%" rmdir /s /q "%TARGET%"
if exist "%TARGET%" goto target_locked
move "%STAGE%" "%TARGET%"
if errorlevel 1 goto move_failed
del /q "%ZIP%"
echo [dotnet] installed %TARGET%\dotnet.exe
exit /b 0

:already
echo [dotnet] already present %TARGET%\dotnet.exe
exit /b 0

:hash_failed
echo [dotnet] ERROR: could not read the sha512 value
goto failed

:stage_failed
echo [dotnet] ERROR: could not create the staging directory
echo [dotnet]   %STAGE%
if exist "%STAGE%" rmdir /s /q "%STAGE%"
goto failed

:extract_failed
echo [dotnet] ERROR: extraction failed (tar returned an error)
echo [dotnet]   archive: %ZIP%
echo [dotnet]   the existing SDK, if any, was NOT touched
if exist "%STAGE%" rmdir /s /q "%STAGE%"
goto failed

:target_locked
echo [dotnet] ERROR: cannot replace the existing SDK at %TARGET%
echo [dotnet]   some file there is in use; close running dotnet processes and retry
echo [dotnet]   the previous SDK was left untouched
if exist "%STAGE%" rmdir /s /q "%STAGE%"
goto failed

:move_failed
echo [dotnet] ERROR: could not move the staged SDK into place
echo [dotnet]   staged tree: %STAGE%
goto failed

:failed
echo [dotnet] ERROR: could not obtain the .NET SDK
exit /b 1

:usage
echo usage: get-dotnet.cmd target-dir [version]
exit /b 2
