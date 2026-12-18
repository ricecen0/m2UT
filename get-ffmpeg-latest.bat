@echo off
setlocal EnableExtensions
title Get latest FFmpeg for m2UT

set "URL=https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip"
set "DEST=%LOCALAPPDATA%\M2UT\ffmpeg"
set "ZIP=%TEMP%\m2ut-ffmpeg-release-essentials.zip"
set "EXTRACT=%TEMP%\m2ut-ffmpeg-%RANDOM%-%RANDOM%"
set "EXPECTED="
set "ACTUAL="
set "FOUND_EXE="
set "FOUND_LICENSE="

echo Downloading the latest FFmpeg essentials build...
echo %URL%
echo.
curl.exe -L --fail --output "%ZIP%" "%URL%"
if errorlevel 1 goto :download_failed

for /f "usebackq tokens=1" %%H in (`curl.exe -sSL --fail "%URL%.sha256"`) do set "EXPECTED=%%H"
if not defined EXPECTED goto :hash_failed

for /f "skip=1 tokens=1" %%H in ('certutil -hashfile "%ZIP%" SHA256') do if not defined ACTUAL set "ACTUAL=%%H"
if /i not "%ACTUAL%"=="%EXPECTED%" goto :hash_failed

echo.
echo Extracting ffmpeg.exe to:
echo %DEST%\ffmpeg.exe
if not exist "%DEST%" mkdir "%DEST%"
if not exist "%EXTRACT%" mkdir "%EXTRACT%"

tar.exe -xf "%ZIP%" -C "%EXTRACT%" "*/bin/ffmpeg.exe"
if errorlevel 1 goto :extract_failed

rem The license is useful to keep beside the downloaded executable.
tar.exe -xf "%ZIP%" -C "%EXTRACT%" "*/LICENSE*" >nul 2>&1

for /r "%EXTRACT%" %%F in (*.exe) do if /i "%%~nxF"=="ffmpeg.exe" if not defined FOUND_EXE set "FOUND_EXE=%%F"
for /r "%EXTRACT%" %%F in (*) do if /i "%%~nxF"=="LICENSE" if not defined FOUND_LICENSE set "FOUND_LICENSE=%%F"

if not defined FOUND_EXE goto :extract_failed
copy /Y "%FOUND_EXE%" "%DEST%\ffmpeg.exe" >nul
if errorlevel 1 goto :error
if defined FOUND_LICENSE copy /Y "%FOUND_LICENSE%" "%DEST%\LICENSE.txt" >nul

echo.
echo Verifying:
"%DEST%\ffmpeg.exe" -hide_banner -version | findstr /B "ffmpeg version"
if errorlevel 1 goto :verify_failed

echo.
echo Done. Restart m2UT; it will use this downloaded FFmpeg copy.
goto :cleanup_success

:download_failed
echo.
echo Download failed. Check your internet connection and try again.
goto :cleanup_failure

:hash_failed
echo.
echo SHA-256 verification failed. The download was not installed.
goto :cleanup_failure

:extract_failed
echo.
echo Could not find/extract ffmpeg.exe from the downloaded archive.
goto :cleanup_failure

:verify_failed
echo.
echo FFmpeg was copied, but verification failed.
goto :cleanup_failure

:error
echo.
echo Something went wrong while installing FFmpeg.
goto :cleanup_failure

:cleanup_success
if exist "%ZIP%" del /q "%ZIP%" >nul 2>&1
if exist "%EXTRACT%" rmdir /s /q "%EXTRACT%" >nul 2>&1
pause
exit /b 0

:cleanup_failure
if exist "%ZIP%" del /q "%ZIP%" >nul 2>&1
if exist "%EXTRACT%" rmdir /s /q "%EXTRACT%" >nul 2>&1
pause
exit /b 1
