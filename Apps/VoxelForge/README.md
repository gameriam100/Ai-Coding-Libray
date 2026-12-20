# VoxelForge

**Version:** 1.5.107  
**Platform:** 64-bit Windows 10 or later  
**Built with:** C#, .NET 10, WPF, and OpenGL 3.3

## Build and run

1. Install the **.NET 10 SDK**.
2. Open the `Apps/VoxelForge` folder.
3. Run `Build-EXE.bat`.
4. The script clears old files from `bin`, builds, and starts VoxelForge.

The executable is created directly in:

`bin/VoxelForge.exe`

Build intermediates are stored in the top-level `VoxelForge_exe` folder, separate from source files and `artifacts`.

VoxelForge is x64-only. It does not support 32-bit Windows.

## Tests

Run the standalone tests from the repository root:

```powershell
dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release
```

Use **Run Full Tests** in the in-game diagnostics panel for the performance benchmark. Use **Copy diagnostics** to copy a compact report.

## Project layout

- `App` — application startup.
- `Core` — shared engine and data systems.
- `Features` — gameplay, editing, rendering, and settings.
- `UI` — windows and controls.
- `Diagnostics` — performance and resource diagnostics.
- `Tests` — standalone regression tests.
- `Documentation` — update history and planned work.

## Documentation

- [Complete update log](Documentation/UpdateLog.md)
- [Update plans](Documentation/UpdatePlans.md)

Keep changes small and focused. Build and run tests after code changes.
