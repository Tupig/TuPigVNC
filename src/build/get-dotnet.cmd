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

REM Invariant: never recursively delete an existing target or another run's
REM work. A failed swap keeps the original target or its backup intact.
REM mkdir is the exclusive per-target lock; do not delete a pre-existing lock.
set "LOCK=%TARGET%.install-lock"
set "BACKUP=%TARGET%.install-backup"
mkdir "%LOCK%" 2>nul
if errorlevel 1 goto lock_failed
if exist "%TARGET%\dotnet.exe" goto already
if exist "%BACKUP%" goto backup_exists
set "STAGE=%LOCK%\stage"
set "ZIP=%LOCK%\sdk.zip"

REM Cache the verified archive inside the repo, under logs\cache\dotnet\ so a
REM reinstall (new clone of third_party\dotnet, or a manual wipe) does not have
REM to pull 322MB again.
REM Invariant: only an archive whose SHA-512 matched the official value is ever
REM written to the cache, and the cache lives OUTSIDE the lock directory so that
REM removing the lock on exit cannot destroy it.
REM Invariant: the cache path is always inside the repo. BUILD_ROOT arrives in
REM two shapes -- build.cmd passes it WITHOUT a trailing backslash, while the
REM fallback below produces one WITH it -- so normalise first. Concatenating
REM "%BUILD_ROOT%logs" under the no-backslash shape yielded "G:\VNCViewlogs",
REM which is OUTSIDE the repository; that must never happen again.
set "REPO_ROOT=%BUILD_ROOT%"
if not defined REPO_ROOT for %%d in ("%~dp0..\..") do set "REPO_ROOT=%%~fd"
if "%REPO_ROOT:~-1%"=="\" set "REPO_ROOT=%REPO_ROOT:~0,-1%"
set "CACHE=%REPO_ROOT%\logs\cache\dotnet\download"
set "CACHE_ZIP=%CACHE%\dotnet-sdk-%VERSION%-win-x64.zip"
set "FROM_CACHE="
if not exist "%CACHE%" mkdir "%CACHE%"
if not exist "%CACHE_ZIP%" goto download
copy /y "%CACHE_ZIP%" "%ZIP%" >nul
if errorlevel 1 goto download
if not exist "%ZIP%" goto download
echo [dotnet] using cached archive %CACHE_ZIP%
set "FROM_CACHE=1"
goto verify

:download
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
REM A corrupt cache entry would make every future run fail the same way, so
REM drop it and let the next run download again instead of retrying forever.
if defined FROM_CACHE echo [dotnet] cached archive is corrupt, deleting %CACHE_ZIP%
if defined FROM_CACHE del /q "%CACHE_ZIP%" >nul 2>nul
goto failed

:hash_ok
echo [dotnet] sha512 OK
REM Keep the verified archive for future reinstalls. Copied here (after the
REM hash check) so the cache never holds an unverified file.
if defined FROM_CACHE goto unpack
if exist "%CACHE_ZIP%" goto unpack
copy /y "%ZIP%" "%CACHE_ZIP%" >nul
if exist "%CACHE_ZIP%" echo [dotnet] archive cached at %CACHE_ZIP%
:unpack
REM Unpack into a staging directory that lives NEXT TO the target, then swap.
REM Why not unpack straight into %TARGET%:
REM  - the old version deleted %TARGET% before extracting, so a failure
REM    (bad zip, tar error, full disk) destroyed a working SDK and left
REM    nothing behind;
REM  - a half-extracted tree containing dotnet.exe would pass the
REM    "already present" check on the next run and be treated as complete.
REM Staging stays inside the lock owned by this invocation.
REM Invariant: the lock directory is removed on EVERY exit path, so the staging
REM tree and the 322MB archive are cleaned up whether the install succeeded or
REM failed. A crash leaves them behind; the next run then reports the existing
REM lock instead of silently reusing half-extracted files.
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
REM Invariant: the old target is never deleted before a complete backup exists.
REM Why robocopy instead of move: on some machines (the project's own G: drive,
REM 2027-01-01) renaming a directory tree fails with "Access is denied" while
REM copies succeed. robocopy exit codes below 8 mean success; >= 8 is an error.
if not exist "%TARGET%" goto install_stage
robocopy "%TARGET%" "%BACKUP%" /E /NFL /NDL /NJH /NJS /NC /NS /NP >nul
if errorlevel 8 goto target_locked
if not exist "%BACKUP%" goto target_locked
REM The backup is complete, so removing the old target is now safe.
rmdir /s /q "%TARGET%"
if exist "%TARGET%" goto target_locked
:install_stage
robocopy "%STAGE%" "%TARGET%" /E /MOVE /NFL /NDL /NJH /NJS /NC /NS /NP >nul
if errorlevel 8 goto move_failed
if not exist "%TARGET%\dotnet.exe" goto move_failed
echo [dotnet] installed %TARGET%\dotnet.exe
if exist "%BACKUP%" echo [dotnet] previous directory retained at %BACKUP%
rmdir /s /q "%LOCK%"
exit /b 0

:already
echo [dotnet] already present %TARGET%\dotnet.exe
rmdir /s /q "%LOCK%"
exit /b 0

:hash_failed
echo [dotnet] ERROR: could not read the sha512 value
goto failed

:stage_failed
echo [dotnet] ERROR: could not create the staging directory
echo [dotnet]   %STAGE%
goto failed

:extract_failed
echo [dotnet] ERROR: extraction failed (tar returned an error)
echo [dotnet]   existing target was not touched
goto failed

:target_locked
echo [dotnet] ERROR: could not move existing target to backup
echo [dotnet]   target: %TARGET%
goto failed

:move_failed
echo [dotnet] ERROR: could not copy the staged SDK into place
if not exist "%BACKUP%" goto failed
if exist "%TARGET%" rmdir /s /q "%TARGET%"
if exist "%TARGET%" goto restore_failed
robocopy "%BACKUP%" "%TARGET%" /E /NFL /NDL /NJH /NJS /NC /NS /NP >nul
if errorlevel 8 goto restore_failed
if not exist "%TARGET%" goto restore_failed
echo [dotnet] previous directory restored
goto failed

:restore_failed
echo [dotnet] ERROR: automatic restore failed; backup retained at %BACKUP%
goto failed

:backup_exists
echo [dotnet] ERROR: previous backup exists at %BACKUP%
echo [dotnet] inspect it before retrying; it will not be deleted
goto failed

:failed
echo [dotnet] ERROR: could not obtain the .NET SDK
rmdir /s /q "%LOCK%"
exit /b 1

:lock_failed
echo [dotnet] ERROR: install lock exists or cannot be created: %LOCK%
echo [dotnet] check for another installer before inspecting the lock
exit /b 1

:usage
echo usage: get-dotnet.cmd target-dir [version]
exit /b 2
