# VoxelForge

**Version declared by the checked-in project:** 1.5.53  
**Technology:** C#, .NET 10, WPF, OpenGL  
**Platform:** Windows x64 and ARM64

This folder contains the complete VoxelForge source project. The previous README described this as 1.5.54, but the checked-in project, XAML title, and build script identify the source as 1.5.53. The version label is left unchanged until the actual 1.5.54 source is present.

## Start here

- Open `VoxelForge.Native.sln` in Visual Studio, or run `Build-EXE.bat` on Windows.
- Read `Documentation/Architecture/PROJECT_STRUCTURE.md` for the source map.
- Read `Documentation/Guides/RESOURCE_DIAGNOSTICS_GUIDE.txt` for performance reports and benchmark interpretation.
- Read `Documentation/History/UPDATE_HISTORY.txt` for the update history.

## Main folders

`App` contains startup; `UI` contains WPF windows; `Features` contains editor systems; `Core` contains shared engine services; `Platform` contains Windows and hardware integration; `Diagnostics` contains profiling and resource monitoring; `Documentation` contains architecture and guides.

Generated `bin/`, `obj/`, and `artifacts/` output is excluded from source control. User worlds and settings stay under the local application-data folder, not in this source tree.
