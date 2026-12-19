# VoxelForge Engine Rewrite — 10-Step Plan

## Goal

Rebuild VoxelForge as a simpler, modular native C# application with predictable performance and room for new editor features. The original HTML editor is a visual and behavior reference only. The rewritten application must remain native C#; it must not embed or depend on HTML, JavaScript, WebView, or a browser runtime.

## Migration rules

- Migrate one subsystem at a time. Keep the current application buildable while each replacement is developed and verified.
- Do not remove a working legacy subsystem until its replacement passes the same feature checks.
- Keep world data and engine code independent of WPF, SDL, ImGui, OpenGL, and other presentation APIs wherever practical.
- Keep save files and exports compatible: existing VoxelForge projects, autosaves, resource packs, Bedrock `.mcstructure`, and Java structure exports must continue to work.
- Use measurements before optimization. Every performance change must be compared against a recorded baseline.
- Keep one owner for each major responsibility. Avoid shared global state, duplicate update loops, and one giant window/controller class.
- Each step must compile and pass its exit checks before work proceeds to the next step.

## Step 1 — Record the current behavior and performance baseline

**Implementation status:** The repeatable empty/standard project fixtures, benchmark capture protocol, and feature regression checklist have been added. The diagnostics HUD now exposes the existing saved-report exporter. Numeric baseline capture is still pending execution on the target Windows machine; do not mark Step 1 complete until three runs per fixture have been saved. A Windows GitHub Actions build gate now checks Release compilation, EXE publishing, and fixture validity; it does not replace GUI testing.

**Build:** Create a feature inventory and repeatable test scenes from the current application. Record startup time, idle CPU/GPU use, memory use, frame time, chunk-build time, edit latency, and save/load time. Add regression checks for camera controls, menu transitions, selection, block editing, undo/redo, render distance, and exports.

**Why:** The rewrite needs a reliable target. Without a baseline, it is easy to remove features or make performance worse without noticing.

**Exit checks:** The current project builds; the baseline can be repeated; and the feature checklist describes the expected behavior of every existing tool.

## Step 2 — Establish clean engine boundaries

**Build:** Introduce a small composition root and explicit service interfaces. Separate application startup, world state, editing, selection, chunk scheduling, rendering, camera/input, audio, persistence, and UI. Replace feature code that depends directly on `MainWindow` with narrow dependencies and data contracts. Keep the current WPF window as a temporary host.

**Why:** Many current features are implemented as partial declarations on the same `MainWindow` type. The rewrite should stop sharing unrelated state through that class.

**Exit checks:** Each subsystem can be constructed and tested without creating the main window; engine projects do not reference WPF controls; and there is still only one owner for each runtime service.

## Step 3 — Rebuild the world-data core

**Build:** Create a UI-independent world model for blocks, block definitions, coordinates, dimensions, and chunk addresses. Add a single world API for querying and changing blocks. Keep world data separate from render meshes and UI objects. Add safe snapshot/versioning rules for background work.

**Why:** The world model should be the source of truth. Rendering and editing should consume world data rather than owning copies of it.

**Exit checks:** Create, query, change, and remove blocks without a window or graphics context; preserve the 16×16 chunk layout and 300-block vertical range; and load existing project data without loss.

## Step 4 — Rebuild editing, selection, and history

**Build:** Move ray-hit results, placement rules, brushes, connected-block edits, drawing, selection bounds/handles, fill/hollow/replace operations, and undo/redo into an editing service. Represent edits as commands or compact change sets. Keep input interpretation separate from the actual world mutation.

**Why:** Editing tools should share one reliable way to change the world. This prevents UI behavior, brush behavior, and world updates from becoming tangled.

**Exit checks:** Single-block placement/breaking is immediate; brush and connected edits are not throttled by single-block speed settings; selection matches the reference behavior; undo/redo restores the exact prior state; and existing editing tests pass.

## Step 5 — Rebuild chunk preparation and streaming

**Build:** Create one chunk scheduler that prioritizes chunks around the player/camera in all three axes. Build immutable block snapshots, mesh chunks on worker threads, cancel obsolete jobs, and publish completed results through a bounded queue. Keep the existing maximum of five in-flight chunk pipeline jobs unless measurements justify a different limit. Load/update only the chunks needed for the selected render distance.

**Why:** Chunk work must not stall input or the render loop. A bounded, prioritized pipeline is easier to reason about than multiple overlapping queues.

**Exit checks:** Moving the player updates the 3D render radius; no more than the configured pipeline limit is in flight; stale jobs cannot overwrite newer chunk data; and chunk streaming does not block the UI or renderer.

## Step 6 — Build a dedicated rendering subsystem

**Build:** Put graphics-device ownership, resource creation/destruction, texture uploads, chunk meshes, overlays, sky/void, and frame presentation behind a renderer interface. Keep CPU mesh generation off the graphics thread and perform GPU operations only on the renderer's owning thread. Implement and measure frustum culling, hidden-face removal, greedy meshing, mipmaps/texture LOD, and reusable GPU buffers.

**Why:** The renderer should not depend on WPF's render lifecycle. World and chunk code should not need to know which graphics API is active.

**Exit checks:** A standalone renderer can display a test world; hidden block faces are omitted; off-screen chunks are skipped; near textures remain crisp and distant textures use appropriate mip levels; and measured frame time improves or remains within the recorded budget.

## Step 7 — Rebuild camera, player, and input

**Build:** Give the player simulation one fixed-timestep owner. Separate raw input collection from movement and camera simulation. Route keyboard, mouse, movement, cursor capture, collision, no-clip, and 2D view through typed input/state messages. Do not let UI event handlers update world or camera state directly.

**Why:** Camera movement and editing input should remain responsive even when chunk generation or UI work is busy.

**Exit checks:** No duplicate movement loops; opening/closing the menu never teleports the camera; mouse-look is smooth; collision and no-clip work; and input latency is measurable and stable.

## Step 8 — Replace the WPF host only after a benchmarked prototype

**Build:** Prototype a native desktop host and tool UI using C# libraries. Evaluate SDL3 + Silk.NET for window/input/graphics integration and Dear ImGui.NET for the editor interface. Compare responsiveness, rendering overhead, memory, startup time, DPI handling, controller/input behavior, docking/panels, and UI customization against the WPF host. Recreate the established GUI rules and reference layout in the selected native UI.

**Why:** Changing UI frameworks is a significant migration. A small prototype must prove the benefit before the main application is moved.

**Exit checks:** The prototype opens a world, displays the renderer, and handles basic editing input. A measured comparison shows whether it is worth replacing WPF. If it does not provide a meaningful benefit, keep the renderer decoupled and select a better-supported host rather than forcing a migration.

## Step 9 — Reconnect audio, assets, settings, and project workflows

**Build:** Integrate positional audio, particles, block/resource-pack loading, settings, autosave, project files, structure library, waypoints, and export/import through the new service boundaries. Keep file-format code independent from the UI. Add migrations for settings and project versions where needed.

**Why:** The core engine is not complete until all user workflows work with the new architecture.

**Exit checks:** Existing worlds and settings load; autosave and undo remain reliable; resource packs work; audio and particles do not stall the main loop; and Bedrock/Java exports pass compatibility checks.

## Step 10 — Run parity, performance, and release validation; retire legacy code

**Build:** Run the complete regression suite and performance scenes. Compare results with Step 1. Fix regressions, document the final architecture, update build/publish scripts, and create a clean Windows x64/ARM64 release. Remove the temporary WPF host and obsolete code only after the replacement passes every required check.

**Why:** The old implementation must remain available until the new one proves it can replace it.

**Exit checks:** The app builds and launches from the publish script; all required features work; project/export compatibility is verified; there are no browser/HTML/JavaScript runtime dependencies; performance results are recorded; and only then is the old host removed.

## Target architecture

```text
VoxelForge
├── App                 Startup, configuration, dependency wiring
├── Engine
│   ├── World           Blocks, dimensions, chunks, world queries
│   ├── Editing         Commands, brushes, selection, history
│   ├── Streaming       Chunk scheduling, snapshots, worker queues
│   ├── Rendering       Renderer contract, GPU resources, frame loop
│   ├── Player          Camera, movement, collision, input state
│   ├── Audio           Mixer, spatial audio, sound effects
│   └── Persistence     Projects, settings, autosave, import/export
├── Platform            Window, native input, hardware capabilities
├── UI                  Panels, menus, tools, editor presentation
└── Diagnostics         Benchmarks, profiling, logs
```

The UI talks to engine services through explicit commands and read-only state snapshots. The engine never reaches into UI controls. Rendering consumes world snapshots and never owns the authoritative block data.

## Important scope boundary

This is a staged architecture rewrite, not a promise that all ten steps are already implemented. Step 1 is the first implementation milestone. Do not switch the shipping application to a new host or delete the existing WPF code before the relevant exit checks pass.
