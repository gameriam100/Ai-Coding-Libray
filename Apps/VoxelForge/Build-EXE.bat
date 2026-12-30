@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title VoxelForge - Incremental Development Build

set "RID=win-x64"
set "DEV_BASE=%~dp0bin\dev"
set "DEV_DIR=%DEV_BASE%\Release\net10.0-windows"
set "DEV_EXE=%DEV_DIR%\VoxelForge.exe"
set "PUBLISH_EXE=%~dp0bin\VoxelForge.exe"
set "BUILD_ONLY=0"
set "FORCE_RESTORE=0"
set "ANALYZER_FLAGS=-p:EnableVoxelForgeAnalyzers=false"
if /I "%~1"=="--analyzers" set "ANALYZER_FLAGS=-p:EnableVoxelForgeAnalyzers=true"
if /I "%~2"=="--analyzers" set "ANALYZER_FLAGS=-p:EnableVoxelForgeAnalyzers=true"

if /I "%~1"=="--publish" goto :publish
if /I "%~1"=="--build-only" set "BUILD_ONLY=1"
if /I "%~2"=="--build-only" set "BUILD_ONLY=1"
if /I "%~1"=="--restore" set "FORCE_RESTORE=1"
if /I "%~2"=="--restore" set "FORCE_RESTORE=1"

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

if exist "%~dp0Assets\VoxelForge_AudioAssets.zip" (
  echo Audio asset pack found; development build will copy it beside the EXE.
) else (
  echo WARNING: Audio pack not found. VoxelForge will start without music or sound effects.
  echo Copy VoxelForge_AudioAssets.zip into "%~dp0Assets" before building for audio.
)

if not exist "%DEV_BASE%" mkdir "%DEV_BASE%"
if errorlevel 1 goto :failed

echo.
echo Building VoxelForge incrementally for development...
echo Output: %DEV_EXE%
echo Project-specific build folders are kept between updates.
echo Only changed source files and their dependents should be rebuilt.
echo Large audio files stay outside the development EXE to avoid resource recompiles.
echo SDK analyzers are skipped; pass --analyzers to run them.
echo.

if "%FORCE_RESTORE%"=="1" goto :restore_dev
if not exist "%~dp0obj\project.assets.json" goto :restore_dev
if not exist "%~dp0Engine\obj\project.assets.json" goto :restore_dev

echo Skipping NuGet restore; existing dependency assets are present.
echo Use --restore after changing package references or when refreshing dependencies.
goto :build_dev

:restore_dev
echo Restoring NuGet dependencies for the framework-dependent development build...
dotnet restore "%~dp0VoxelForge.Native.csproj"
if errorlevel 1 goto :failed

:build_dev
dotnet build "%~dp0VoxelForge.Native.csproj" ^
  --configuration Release ^
  --no-restore ^
  -p:PlatformTarget=x64 ^
  -p:BaseOutputPath="%DEV_BASE%/" ^
  -p:UseAppHost=true ^
  -p:EmbedAudioAssets=false ^
  -p:DebugType=None ^
  -p:DebugSymbols=false ^
  -p:UseSharedCompilation=true ^
  -p:BuildInParallel=true ^
  %ANALYZER_FLAGS% ^
  -m
if errorlevel 1 goto :failed

if not exist "%DEV_EXE%" (
  echo ERROR: The development build did not produce VoxelForge.exe.
  echo Expected: %DEV_EXE%
  goto :failed
)

echo.
echo SUCCESS: Incremental development build completed.
echo Output: %DEV_EXE%

if "%BUILD_ONLY%"=="1" exit /b 0

echo.
echo Starting VoxelForge with its working folder set to the project directory...
start "" /D "%~dp0" "%DEV_EXE%"
if errorlevel 1 goto :launch_failed
echo.
echo If the window closes immediately, check:
echo %LOCALAPPDATA%\VoxelForge\Logs\startup-error.log
exit /b 0

:publish
if exist "%~dp0Assets\VoxelForge_AudioAssets.zip" (
  echo Audio asset pack found; music and effects will be embedded.
) else (
  echo WARNING: Audio pack not found. VoxelForge will start without music or sound effects.
  echo Copy VoxelForge_AudioAssets.zip into "%~dp0Assets" before building for audio.
)

echo.
echo Publishing the self-contained 64-bit single-file application...
echo Output: %PUBLISH_EXE%
echo.

where dotnet >nul 2>nul
if errorlevel 1 (
  echo ERROR: The .NET 10 SDK was not found.
  exit /b 1
)

echo Restoring the win-x64 publish target...
dotnet restore "%~dp0VoxelForge.Native.csproj" -r %RID%
if errorlevel 1 goto :failed

if not exist "%~dp0bin" mkdir "%~dp0bin"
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
  %ANALYZER_FLAGS% ^
  -o "%~dp0bin"
if errorlevel 1 goto :failed

if not exist "%PUBLISH_EXE%" (
  echo ERROR: The publish completed but VoxelForge.exe was not found.
  goto :failed
)

echo.
echo SUCCESS: Self-contained single-file publish completed.
echo Executable: %PUBLISH_EXE%
echo.
exit /b 0

:launch_failed
echo ERROR: The development build succeeded, but Windows could not start the VoxelForge executable.
echo Check the startup log at:
echo %LOCALAPPDATA%\VoxelForge\Logs\startup-error.log
exit /b 1

:failed
echo.
echo BUILD FAILED. Review the first compiler or publish error above.
exit /b 1
