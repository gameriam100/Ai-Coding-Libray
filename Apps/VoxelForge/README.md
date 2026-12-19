# VoxelForge

**Version:** 1.5.68  
**Technology:** C#, .NET 10, WPF, OpenGL  
**Platform:** Windows x64 and ARM64

This folder contains the complete VoxelForge source project. The build script performs a single incremental publish and retains local `bin/`, `obj/`, and publish output. Keep these local build caches between updates; they are intentionally excluded from Git.

## Native runtime boundary

VoxelForge is implemented as a native Windows application in C# on .NET 10, using WPF for its desktop UI and OpenTK/OpenGL for rendering. NAudio provides audio playback. The original HTML editor is a reference for expected appearance and interaction only; it is not loaded, embedded, called, or required at runtime. VoxelForge has no HTML/JavaScript application layer, WebView/browser control, or browser-engine dependency. New application features must be implemented in the native C# project.

## Start here

- Open `VoxelForge.Native.sln` in Visual Studio, or run `Build-EXE.bat` on Windows.
- GitHub Actions runs a Windows Release build, EXE publish, and benchmark-fixture check when VoxelForge files change.
- Read `Documentation/Architecture/PROJECT_STRUCTURE.md` for the source map.
- Read `Documentation/Architecture/ENGINE_REWRITE_PLAN.md` for the staged 10-step engine rewrite.
- Read `Documentation/Benchmarks/STEP1_BASELINE_AND_FEATURE_CHECKLIST.md` for benchmark fixtures, automated three-run capture, and the feature regression checklist.
- Read `Documentation/Guides/RESOURCE_DIAGNOSTICS_GUIDE.txt` for performance reports and benchmark interpretation.
- Read `Documentation/Diagnostics/DIAGNOSTIC_RESULTS.md` for the recorded Step 1 diagnostic results and priority list.
- Read `Documentation/History/UPDATE_HISTORY.txt` for the update history.

## Main folders

`App` contains startup; `UI` contains WPF windows; `Features` contains editor systems; `Core` contains shared engine services; `Platform` contains Windows and hardware integration; `Diagnostics` contains profiling and resource monitoring; `Documentation` contains architecture and guides.

The GUI spacing, typography, color, and interaction standard is documented in `Documentation/Guides/GUI_STYLE_RULES.md`.

Generated `bin/`, `obj/`, and `artifacts/` output is excluded from source control. User worlds and settings stay under the local application-data folder, not in this source tree.
