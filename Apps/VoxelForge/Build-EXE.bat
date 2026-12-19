@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title VoxelForge 1.5.58 - Incremental Publish

echo ================================================
echo   VoxelForge 1.5.58 - Incremental Publish
echo ================================================
echo.

where dotnet >nul 2>nul
if errorlevel 1 (
echo ERROR: The .NET 10 SDK was not found.
echo Install the .NET 10 SDK for Windows:
echo https://dotnet.microsoft.com/download/dotnet/10.0
echo.
pause
exit /b 1
)

dotnet --list-sdks | findstr /R "^10\." >nul
if errorlevel 1 (
echo ERROR: A .NET 10 SDK was not found.
dotnet --list-sdks
echo.
pause
exit /b 1
)

for /f %%A in ('powershell.exe -NoProfile -Command "[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()" 2^>nul') do set "OS_ARCH=%%A"
if /I "%OS_ARCH%"=="arm64" (
set "RID=win-arm64"
) else if /I "%OS_ARCH%"=="x64" (
set "RID=win-x64"
) else (
echo ERROR: Unsupported Windows architecture: %OS_ARCH%
echo Supported build targets are Windows x64 and Windows ARM64.
pause
exit /b 1
)

echo Detected Windows architecture: %OS_ARCH%
echo Build target: %RID%
echo Configuration: Release
echo Output: %~dp0artifacts\VoxelForge-EXE
echo.
echo Restoring packages...
dotnet restore "%~dp0VoxelForge.Native.csproj" -r %RID%
if errorlevel 1 goto :failed

echo.
echo Incremental single-pass publish (keeps local bin and obj caches)...
dotnet publish "%~dp0VoxelForge.Native.csproj" ^
--configuration Release ^
--runtime %RID% ^
--self-contained true ^
--no-restore ^
-p:PublishSingleFile=true ^
-p:IncludeNativeLibrariesForSelfExtract=true ^
-p:EnableCompressionInSingleFile=true ^
-p:PublishTrimmed=false ^
-p:PublishReadyToRun=false ^
-p:DebugType=None ^
-p:DebugSymbols=false ^
-o "%~dp0artifacts\VoxelForge-EXE"
if errorlevel 1 goto :failed

echo.
echo SUCCESS: Release build and publish completed.
echo Runtime: %RID%
set "EXE_PATH=%~dp0artifacts\VoxelForge-EXE\VoxelForge.exe"
echo Executable: %EXE_PATH%
echo.
if not exist "%EXE_PATH%" (
echo ERROR: The publish completed but VoxelForge.exe was not found.
goto :failed
)
echo Launching VoxelForge...
start "" "%EXE_PATH%"
if errorlevel 1 goto :launch_failed
echo VoxelForge has been started.
echo.
echo This performs one incremental publish. Existing bin, obj, and publish output are retained.
exit /b 0

:launch_failed
echo.
echo ERROR: The build succeeded, but Windows could not launch VoxelForge.exe.
echo Executable: %EXE_PATH%
echo.
pause
exit /b 1

:failed
echo.
echo BUILD FAILED. Review the first compiler or publish error above.
echo.
pause
exit /b 1
