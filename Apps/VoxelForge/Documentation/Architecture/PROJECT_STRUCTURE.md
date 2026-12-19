# VoxelForge source structure

All application source, project files, and documentation live inside `Apps/VoxelForge`. Keep the tree to two folder levels below the application root wherever practical.

## Folder map

| Folder | Responsibility |
|---|---|
| `App/Startup` | WPF application definition and startup/RAM-limit bootstrap. |
| `UI/Windows` | Main window XAML, shared MainWindow state, and window lifecycle. |
| `Features/Audio` | MainWindow sound integration and the single positional audio engine. |
| `Features/Blocks` | Block palette and block selection UI. |
| `Features/Camera` | Camera orbit, interactive mode, cursor control, and simulation coordination. |
| `Features/Editing` | Placement, breaking, strokes, raycasting, and smart placement. |
| `Features/ImportExport` | Resource-pack import and structure export. |
| `Features/Input` | Viewport pointer and input event handling. |
| `Features/Particles` | Particle simulation and render preparation. |
| `Features/Player` | Keyboard event handling, collision movement, and the single player simulation loop. |
| `Features/Projects` | Projects, structures, waypoints, and autosave. |
| `Features/Rendering` | MainWindow render integration and the OpenGL renderer implementation. |
| `Features/Selection` | Selection bounds, handles, and selection actions. |
| `Features/Settings` | Settings controls and persistence. |
| `Features/World` | World data, chunk indexing, meshing, visibility, and streaming. |
| `Core/Concurrency` | Shared player input buffers and render-frame mailbox. |
| `Core/Performance` | CPU worker scheduling and emergency performance fallback. |
| `Core/Rendering` | Backend contract, render coordination, and CPU render preparation. |
| `Core/World` | Sparse collision occupancy data. |
| `Platform/Hardware` | Cached CPU/GPU capability information. |
| `Platform/Input` | Windows Raw Input integration. |
| `Diagnostics/Performance` | Performance collection, report UI, and render/CPU benchmarks. |
| `Diagnostics/Resources` | Process and system resource sampling. |
| `Documentation/Architecture` | This source map. |
| `Documentation/Guides` | Diagnostic and build guidance. |
| `Documentation/History` | Version/update history. |
| `Properties` | Optional Visual Studio launch profile. |

## Native implementation and reference boundary

VoxelForge is a native C#/.NET 10 Windows application. WPF XAML defines the desktop interface, and OpenTK/OpenGL handles 3D rendering; NAudio handles sound. The original HTML editor is used only as a visual and interaction reference while recreating its behavior in native C#. It is not part of the application, is not embedded or launched, and is not a runtime or build dependency. Do not add WebView/browser controls, JavaScript engines, HTML application files, or browser-based feature implementations to this project. Implement application behavior in C# and native WPF/OpenGL.

## MainWindow design

`UI/Windows/MainWindow.xaml` is the only main window definition. `MainWindow.xaml.cs` owns shared fields, initialization, shared models, and utility code. Feature-specific event handlers and methods remain in partial declarations under `Features` and `Diagnostics`; all compile into the same `VoxelForge.Native.MainWindow` type. Existing XAML event names and shared state therefore remain connected without adding another window or service layer.

## One owner per runtime system

- `PlayerSimulationService` is the single continuous player movement loop. Raw input is accumulated by `AtomicMouseDeltaBuffer`, and the latest camera state is handed back through `PlayerMotionMailbox` in `Core/Concurrency/PlayerInputBuffers.cs`. The unused dispatcher-based legacy movement loop and its duplicate collision path were removed.
- `PositionalAudioEngine` is the single audio mixer. `Features/Audio/Audio.cs` only connects edit events to that engine.
- `VoxelOpenGlRenderer` owns OpenGL rendering. `Features/Rendering/Rendering.cs` bridges the WPF viewport callback to the backend; `Core/Rendering` owns shared contracts and thread coordination.
- `PerformancePhaseCollector` records lightweight phase counters; `PerformanceDiagnosticsTracker` stores timing windows; `SystemResourceMonitor` samples operating-system/process resources; and `BenchmarkSuite` runs explicit benchmark tests. These have separate responsibilities and must not be duplicated.
- `Settings.cs` owns settings UI behavior; `SettingsPersistence.cs` owns loading and saving. Keep one settings model and persistence path.

## Project and build

`VoxelForge.Native.sln`, `VoxelForge.Native.csproj`, and `Build-EXE.bat` stay at the application root. The project explicitly includes `App/Startup/App.xaml` and `UI/Windows/MainWindow.xaml`; the SDK automatically includes the C# files under this app folder. Build output is written to the ignored `artifacts/VoxelForge-EXE` directory.

Do not commit WPF generated files, compiled assemblies, NuGet restore state, or runtime output. These are recreated under ignored `obj/`, `bin/`, and `artifacts/` folders during restore/build.
