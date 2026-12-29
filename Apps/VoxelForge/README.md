# VoxelForge

> **For AI coding assistants:** Read [AI_START_HERE.md](AI_START_HERE.md) before inspecting or changing code. It contains the project map, architecture guardrails, and resource-efficient workflow.

**Version:** 1.7.1  
**Platform:** 64-bit Windows 10 or later  
**Built with:** C#, .NET 10, WPF, and OpenGL 3.3

## Build and run

1. Install the **.NET 10 SDK**.
2. Open the `Apps/VoxelForge` folder.
3. Run `Build-EXE.bat` for the fast incremental development build. It compiles into `bin/dev` and launches that build without repacking a compressed single-file executable.
4. Run `Build-EXE.bat --publish` only when you need the distributable, self-contained single-file executable at `bin/VoxelForge.exe`.
5. Run `Build-EXE.bat --build-only` to compile the development build without launching it.

The development and publish outputs are kept separate. Development builds keep the 25 MB audio archive outside the EXE and copy it only when it changes; the final publish embeds it for a self-contained app. Development builds also skip SDK code analyzers and debug-symbol generation. Pass `--analyzers` to run analyzers during a development build. Intermediate caches are retained for incremental builds.

VoxelForge is x64-only. It does not support 32-bit Windows.

## First-person movement

First-person mode uses creative/fly movement rather than grounded FPS physics. WASD moves horizontally relative to camera yaw, Space ascends, Shift descends, and Ctrl sprints. Gravity, jumping, stepping, and crouching are not part of this control model.

## Controls worth knowing

- **R** rotates the block, structure or paste you are placing in four steps; **F** flips it upside down.
- **Tools > Selection** has copy, cut, paste, move, stack, mirror and the shape tools. **Structures** places saved builds at the cursor.
- On a touch screen: tap to place, hold to break, drag to look, two fingers to pan, pinch to zoom.

## Replacement engine

The new engine is a separate `net10.0` class library at `Engine/VoxelForge.Engine.csproj`. It is intentionally not connected to the legacy app yet. The standalone tests reference it directly while the world format, editing, streaming, rendering, and collision systems are rebuilt.

## Tests

Run the standalone tests from the repository root:

```powershell
dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release
```

Turn on **Settings > Graphics > Test box**, then use **Run Full Tests** for the performance benchmark. Use **Copy diagnostics** to copy a compact report.

## Project layout

- `App` — application startup.
- `Controllers` — focused app and input controllers.
- `Engine` — new standalone .NET engine being built alongside the legacy app.
- `Core` — legacy engine and data systems retained during the rewrite.
- `Debug` — feature event logs and recent cross-feature issues.
- `Features/Blocks` — block tools, modes, placement, selection, and texture makers.
- `Features` — camera, player, audio, rendering, projects, and settings.
- `UI` — windows and controls.
- `Diagnostics` — performance and resource diagnostics.
- `Tests` — standalone tests.
- `Documentation` — update history and planned work.

## Documentation

- [AI start guide](AI_START_HERE.md)
- [Complete update log](Documentation/UpdateLog.md)
- [Update plans](Documentation/UpdatePlans.md)
- [Renderer](Documentation/Renderer.md)
- [First-person Windows acceptance matrix](Documentation/FirstPersonWindowsAcceptance.md)

Keep changes small and focused. Build and run tests after code changes.
