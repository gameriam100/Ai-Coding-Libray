@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title VoxelForge 1.5.109 - 64-bit Publish

echo ================================================
echo   VoxelForge 1.5.109 - 64-bit Publish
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

set "RID=win-x64"
set "EXE_PATH=%~dp0bin\VoxelForge.exe"
echo Target architecture: 64-bit x64
echo Runtime identifier: %RID%
echo Configuration: Release
echo Output: %EXE_PATH%
echo Build files: %~dp0VoxelForge_exe
echo.
echo Removing stale build folders...
if exist "%~dp0VoxelForge_exe" rmdir /s /q "%~dp0VoxelForge_exe"
if exist "%~dp0Voxel_forge_exe" rmdir /s /q "%~dp0Voxel_forge_exe"
if errorlevel 1 goto :failed
echo.
echo Restoring packages...
dotnet restore "%~dp0VoxelForge.Native.csproj" -r %RID%
if errorlevel 1 goto :failed

echo.
echo Removing previous executable output...
if exist "%~dp0bin" (
rmdir /s /q "%~dp0bin"
if errorlevel 1 goto :failed
)
mkdir "%~dp0bin"
if errorlevel 1 goto :failed

echo.
echo Publishing 64-bit single-file application...
dotnet publish "%~dp0VoxelForge.Native.csproj" ^
--configuration Release ^
--runtime %RID% ^
--self-contained true ^
--no-restore ^
-p:PlatformTarget=x64 ^
-p:PublishSingleFile=true ^
-p:IncludeNativeLibrariesForSelfExtract=true ^
-p:EnableCompressionInSingleFile=true ^
-p:PublishTrimmed=false ^
-p:PublishReadyToRun=false ^
-p:DebugType=None ^
-p:DebugSymbols=false ^
-o "%~dp0bin"
if errorlevel 1 goto :failed

echo.
echo SUCCESS: 64-bit Release build and publish completed.
echo Runtime: %RID%
echo Executable: %EXE_PATH%
echo.
if not exist "%EXE_PATH%" (
echo ERROR: The publish completed but VoxelForge.exe was not found.
goto :failed
)
echo Removing outdated executable copies and intermediates...
for /r "%~dp0" %%F in (*.exe) do if /I not "%%~fF"=="%EXE_PATH%" del /q "%%~fF"
if exist "%~dp0VoxelForge_exe" rmdir /s /q "%~dp0VoxelForge_exe"
if exist "%~dp0Voxel_forge_exe" rmdir /s /q "%~dp0Voxel_forge_exe"
if errorlevel 1 goto :failed
echo.
echo Launching VoxelForge...
start "" "%EXE_PATH%"
if errorlevel 1 goto :launch_failed
echo VoxelForge has been started.
echo.
echo Old executables and intermediate build files were removed.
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
