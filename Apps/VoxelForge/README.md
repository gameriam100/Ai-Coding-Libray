# VoxelForge

**Current source baseline:** 1.5.54 — Skybox Visual Fix  
**Technology:** C#, .NET 10, WPF, OpenGL  
**Platform:** Windows x64

This folder is the home for the VoxelForge application in the app library.

## Project layout

The modular source is organized into:
- `App/Startup` — application initialization
- `Core/` — shared world, concurrency, rendering, and performance systems
- `Features/` — blocks, camera, editing, player, projects, rendering, settings, audio, and world features
- `Diagnostics/` — performance benchmarks and resource monitoring
- `Platform/` — input and graphics platform services
- `UI/Windows` — WPF windows and window lifecycle
- `Documentation/` — architecture, guides, and update history

## Build

Open `VoxelForge.Native.sln` in Visual Studio with the .NET 10 SDK and Windows desktop development workload, or run `Build-EXE.bat` on Windows.

Keep generated `bin/` and `obj/` folders, compiled executables, local world data, and user settings out of source control.

## Release baseline

The source package for version 1.5.54 is maintained as the initial baseline for this folder. Subsequent updates should commit only changed source files and related assets.