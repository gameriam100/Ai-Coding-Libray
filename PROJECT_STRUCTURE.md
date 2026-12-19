# VoxelForge project structure

The source tree uses a consistent two-level folder layout: a top-level area followed by a specific subsystem.

## Main areas

| Folder | Purpose |
|---|---|
| `App/Startup` | WPF application entry point, startup sequence, and RAM-limit bootstrap. |
| `UI/Windows` | Main WPF window, XAML, shared window state/models, and window lifecycle. |
| `Features/Blocks` | Block palette, favorites, brush controls, and block-selection UI. |
| `Features/Camera` | Orbit camera, camera modes, and camera update logic. |
| `Features/Editing` | Placement, breaking, raycasting, brush strokes, and smart placement. |
| `Features/Audio` | Positional audio engine and edit sound integration. |
| `Features/ImportExport` | Resource-pack import and structure export workflows. |
| `Features/Input` | Viewport mouse and pointer interaction. |
| `Features/Particles` | Particle simulation, texture sampling, and renderer uploads. |
| `Features/Player` | Interactive movement, collision movement, and player simulation service. |
| `Features/Projects` | Project, structure, and waypoint workflows. |
| `Features/Rendering` | OpenGL renderer and the window's rendering integration. |
| `Features/Selection` | Selection bounds, handles, and selection actions. |
| `Features/Settings` | Settings controls, render test switches, persistence, and settings migration. |
| `Features/World` | World data, chunk indexing, chunk meshing, and visibility/streaming. |
| `Core/Concurrency` | Thread-safe mailboxes and input delta buffers. |
| `Core/Performance` | CPU worker scheduling and emergency performance guard. |
| `Core/Rendering` | Render backend contract, backend coordination, and render preparation worker. |
| `Core/World` | World occupancy and collision data structures. |
| `Platform/Hardware` | One-time graphics hardware/context capability information. |
| `Platform/Input` | Windows raw mouse input integration. |
| `Diagnostics/Performance` | Frame, render-phase, and performance report collection. |
| `Diagnostics/Resources` | Process and system resource sampling. |
| `Documentation/Guides` | User-facing diagnostic and build guides. |
| `Documentation/History` | Version history. |
| `Documentation/Architecture` | Developer architecture and file-location map. |

## Main window modules

`UI/Windows/MainWindow.xaml` is the single main application window. Its shared fields, constructor, shared private data types, and settings-independent utility definitions remain in `UI/Windows/MainWindow.xaml.cs`. Feature-specific methods are split into partial-class files next to their subsystem: for example, chunk streaming is in `Features/World/World.cs`, camera controls are in `Features/Camera/Camera.cs`, resource diagnostics UI/report code is in `Diagnostics/Performance/Diagnostics.cs`, and project persistence is in `Features/Projects/Projects.cs`.

All partial files compile into the same `VoxelForge.Native.MainWindow` type. This preserves existing event-handler names and private state access while making each feature easier to locate and maintain. New feature code should be added to the matching area rather than expanding the shared window file.

## Build files

The solution and project file remain at the repository root. `Build-EXE.bat` remains the supported Windows build/publish entry point. The project explicitly declares the nested WPF application and main-window XAML files, while the SDK's default C# source glob includes the partial modules throughout the tree.
