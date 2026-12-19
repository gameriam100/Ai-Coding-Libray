@echo off
setlocal EnableExtensions
title Build VoxelForge 1.5.53

echo ================================================
echo   VoxelForge 1.5.53 - Single Build and Publish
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
echo Compiling Release...
dotnet build "%~dp0VoxelForge.Native.csproj" --configuration Release --runtime %RID% --no-restore
if errorlevel 1 goto :failed

echo.
echo Publishing single-file executable...
if exist "%~dp0artifacts\VoxelForge-EXE" rmdir /s /q "%~dp0artifacts\VoxelForge-EXE"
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
echo Executable: %~dp0artifacts\VoxelForge-EXE\VoxelForge.exe
echo.
echo This is the only supported build entry point. It performs restore, compilation and publish.
echo.
pause
exit /b 0

:failed
echo.
echo BUILD FAILED. Review the first compiler or publish error above.
echo.
pause
exit /b 1
