# VoxelForge

> **For AI coding assistants:** Read [AI_START_HERE.md](AI_START_HERE.md) before inspecting or changing code. It contains the project map, architecture guardrails, and resource-efficient workflow.

**Version:** 1.6.095  
**Platform:** 64-bit Windows 10 or later  
**Built with:** C#, .NET 10, WPF, and OpenGL 3.3

## Build and run

1. Install the **.NET 10 SDK**.
2. Open the `Apps/VoxelForge` folder.
3. Run `Build-EXE.bat` to build/update and launch the current self-contained executable.
4. Run `Build-EXE.bat --build-only` to build/update the executable without launching it.
5. Run `Build-EXE.bat --publish` to build/update the executable without launching it.

**Current executable:** `Apps/VoxelForge/Release/VoxelForge.exe`. Every successful run of `Build-EXE.bat` refreshes this single easy-to-find distributable location. The obsolete `VoxelForge_exe` output folder and legacy `bin/VoxelForge.exe` are removed after a successful publish. Intermediate build caches are retained.

VoxelForge is x64-only. It does not support 32-bit Windows.

## First-person movement

First-person mode uses creative/fly movement rather than grounded FPS physics. WASD moves horizontally relative to camera yaw, Space ascends, Shift descends, and Ctrl sprints. Gravity, jumping, stepping, and crouching are not part of this control model.

## Tests

Run the standalone tests from the repository root:

```powershell
dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release
```

Use **Run Full Tests** in the in-game diagnostics panel for the performance benchmark. Use **Copy diagnostics** to copy a compact report.

## Project layout

- `App` — application startup.
- `Core` — shared engine and data systems.
- `Features/Building` — block tools, modes, placement, selection, and texture makers.
- `Features` — camera, player, audio, rendering, projects, and settings.
- `UI` — windows and controls.
- `Diagnostics` — performance and resource diagnostics.
- `Tests` — standalone tests.
- `Documentation` — update history and planned work.

## Documentation

- [AI start guide](AI_START_HERE.md)
- [Complete update log](Documentation/UpdateLog.md)
- [Update plans](Documentation/UpdatePlans.md)
- [First-person Windows acceptance matrix](Documentation/FirstPersonWindowsAcceptance.md)

Keep changes small and focused. Build and run tests after code changes.
