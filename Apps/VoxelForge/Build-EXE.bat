@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title VoxelForge 1.5.81 - 32-bit Low-Memory Publish

echo ================================================
echo   VoxelForge 1.5.81 - 32-bit Low-Memory Publish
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

set "RID=win-x86"
echo Target architecture: 32-bit x86
echo Runtime identifier: %RID%
echo Configuration: Release
echo Output: %~dp0artifacts\VoxelForge-EXE
echo.
echo Restoring packages...
dotnet restore "%~dp0VoxelForge.Native.csproj" -r %RID%
if errorlevel 1 goto :failed

echo.
echo Incremental 32-bit single-pass publish (keeps local bin and obj caches)...
dotnet publish "%~dp0VoxelForge.Native.csproj" ^
--configuration Release ^
--runtime %RID% ^
--self-contained true ^
--no-restore ^
-p:PlatformTarget=x86 ^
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
echo SUCCESS: 32-bit Release build and publish completed.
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
echo This performs one incremental 32-bit publish. Existing bin, obj, and publish output are retained.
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
