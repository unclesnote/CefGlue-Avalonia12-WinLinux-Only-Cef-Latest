@echo off
rem Downloads the small "essentials" FFmpeg build (GPLv3) from gyan.dev for Windows x64 to .\ffmpeg.exe. The demo build copies it next to the app.
setlocal
set "ROOT_DIR=%~dp0"
rem This address always serves the latest release, so there is no version to maintain.
set "NAME=ffmpeg-release-essentials"
set "BASE_URL=https://www.gyan.dev/ffmpeg/builds"
set "WORK_DIR=%TEMP%\cefglue-ffmpeg-%RANDOM%%RANDOM%"
rem Use the Windows tools explicitly: the GNU tar from Git for Windows cannot read zip files.
set "CURL=%SystemRoot%\System32\curl.exe"
set "TAR=%SystemRoot%\System32\tar.exe"

mkdir "%WORK_DIR%" || exit /b 1
call :download
set "RESULT=%ERRORLEVEL%"
rmdir /s /q "%WORK_DIR%"
if not "%RESULT%"=="0" echo FFmpeg download failed. 1>&2
exit /b %RESULT%

:download
echo Downloading %NAME%.zip...
"%CURL%" -fL --retry 3 -o "%WORK_DIR%\%NAME%.zip" "%BASE_URL%/%NAME%.zip" || exit /b 1
"%CURL%" -fsSL --retry 3 -o "%WORK_DIR%\%NAME%.zip.sha256" "%BASE_URL%/%NAME%.zip.sha256" || exit /b 1

set "EXPECTED="
set "ACTUAL="
for /f "usebackq tokens=1" %%A in ("%WORK_DIR%\%NAME%.zip.sha256") do if not defined EXPECTED set "EXPECTED=%%A"
for /f "skip=1 delims=" %%A in ('certutil -hashfile "%WORK_DIR%\%NAME%.zip" SHA256') do if not defined ACTUAL set "ACTUAL=%%A"
if not defined EXPECTED (
    echo No checksum found for %NAME%.zip. 1>&2
    exit /b 1
)
if /i not "%ACTUAL%"=="%EXPECTED%" (
    echo Checksum mismatch for %NAME%.zip. 1>&2
    exit /b 1
)

"%TAR%" -xf "%WORK_DIR%\%NAME%.zip" -C "%WORK_DIR%" --strip-components=2 "*/bin/ffmpeg.exe" || exit /b 1
"%WORK_DIR%\ffmpeg.exe" -version || exit /b 1
move /y "%WORK_DIR%\ffmpeg.exe" "%ROOT_DIR%ffmpeg.exe" >nul || exit /b 1

echo Saved: %ROOT_DIR%ffmpeg.exe
echo Rebuild the demo to use it.
exit /b 0
