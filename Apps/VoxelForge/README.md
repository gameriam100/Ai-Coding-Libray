# VoxelForge

**Version:** 1.5.54  
**Technology:** C#, .NET 10, WPF, OpenGL  
**Platform:** Windows x64 and ARM64

This folder contains the complete VoxelForge source project. The build script performs a single incremental publish and retains local `bin/`, `obj/`, and publish output. Keep these local build caches between updates; they are intentionally excluded from Git.

## Start here

- Open `VoxelForge.Native.sln` in Visual Studio, or run `Build-EXE.bat` on Windows.
- Read `Documentation/Architecture/PROJECT_STRUCTURE.md` for the source map.
- Read `Documentation/Guides/RESOURCE_DIAGNOSTICS_GUIDE.txt` for performance reports and benchmark interpretation.
- Read `Documentation/History/UPDATE_HISTORY.txt` for the update history.

## Main folders

`App` contains startup; `UI` contains WPF windows; `Features` contains editor systems; `Core` contains shared engine services; `Platform` contains Windows and hardware integration; `Diagnostics` contains profiling and resource monitoring; `Documentation` contains architecture and guides.

The GUI spacing, typography, color, and interaction standard is documented in `Documentation/Guides/GUI_STYLE_RULES.md`.

Generated `bin/`, `obj/`, and `artifacts/` output is excluded from source control. User worlds and settings stay under the local application-data folder, not in this source tree.
