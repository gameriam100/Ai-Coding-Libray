@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title VoxelForge - Build and Publish

set "RID=win-x64"
set "RELEASE_DIR=%~dp0Release"
set "RELEASE_EXE=%RELEASE_DIR%\VoxelForge.exe"
set "BUILD_ONLY=0"
set "PUBLISH_ONLY=0"

if /I "%~1"=="--build-only" set "BUILD_ONLY=1"
if /I "%~1"=="--publish" set "PUBLISH_ONLY=1"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo ERROR: The .NET 10 SDK was not found.
  echo Install the .NET 10 SDK for Windows:
  echo https://dotnet.microsoft.com/download/dotnet/10.0
  exit /b 1
)

dotnet --list-sdks | findstr /R "^10\." >nul
if errorlevel 1 (
  echo ERROR: A .NET 10 SDK was not found.
  dotnet --list-sdks
  exit /b 1
)

if not exist "%RELEASE_DIR%" mkdir "%RELEASE_DIR%"
if errorlevel 1 goto :failed

echo.
echo Publishing the current 64-bit self-contained VoxelForge application...
echo Output: %RELEASE_EXE%
echo.

dotnet restore "%~dp0VoxelForge.Native.csproj" -r %RID%
if errorlevel 1 goto :failed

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
  -o "%RELEASE_DIR%"
if errorlevel 1 goto :failed

if not exist "%RELEASE_EXE%" (
  echo ERROR: Publish completed but VoxelForge.exe was not found.
  goto :failed
)

rem The renderer loads these files from beside the executable at runtime.
if not exist "%RELEASE_DIR%\Sky\sky.config.json" (
  echo ERROR: Publish output is missing Sky\sky.config.json.
  goto :failed
)
if not exist "%RELEASE_DIR%\Sky\Shaders\skybox.vert" (
  echo ERROR: Publish output is missing Sky\Shaders\skybox.vert.
  goto :failed
)
if not exist "%RELEASE_DIR%\Sky\Shaders\skybox.frag" (
  echo ERROR: Publish output is missing Sky\Shaders\skybox.frag.
  goto :failed
)

rem Remove the old, confusing executable locations after the new build succeeds.
if exist "%~dp0VoxelForge_exe" rmdir /s /q "%~dp0VoxelForge_exe"
if exist "%~dp0bin\VoxelForge.exe" del /q "%~dp0bin\VoxelForge.exe"

echo.
echo SUCCESS: Current VoxelForge executable updated.
echo Executable: %RELEASE_EXE%
echo.

if "%BUILD_ONLY%"=="1" exit /b 0
if "%PUBLISH_ONLY%"=="1" exit /b 0

echo Launching VoxelForge from the published Release folder...
start "" /D "%RELEASE_DIR%" "%RELEASE_EXE%"
if errorlevel 1 goto :launch_failed
echo VoxelForge launch request was sent to Windows.
exit /b 0

:launch_failed
echo ERROR: The build succeeded, but Windows could not launch the executable.
echo If VoxelForge reached managed startup, check:
echo %LOCALAPPDATA%\VoxelForge\Logs\startup.log
exit /b 1

:failed
echo.
echo BUILD FAILED. Review the first compiler or publish error above.
exit /b 1
