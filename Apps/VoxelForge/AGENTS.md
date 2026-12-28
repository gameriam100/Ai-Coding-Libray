# VoxelForge AI Work Instructions

Read this file before making any change under `Apps/VoxelForge`. These instructions are intended to reduce repository scanning, context usage, unnecessary rebuilds, and unrelated edits while preserving correctness.

## 1. Start with the smallest useful context

1. Read this file first.
2. Read `README.md` only for project/build/test orientation.
3. Read `Documentation/UpdatePlans.md` only when the requested work relates to planned or completed engine work.
4. Read `Documentation/UpdateLog.md` only when history is needed to understand a regression or prior decision.
5. Search for the exact symbol, UI label, setting, or method named in the request. Inspect the owning file and only its direct dependencies.
6. Do not fetch or summarize the entire repository tree, all source files, or large renderer/world files for a narrow task. Expand scope only when call sites or dependencies require it.

## 2. Keep changes narrow

- Identify the owning subsystem before editing: `App`, `Controllers`, `Core`, `Features`, `UI`, `Sky`, `Debug`, `Diagnostics`, or `Tests`.
- Prefer the smallest change that fully fixes the requested behavior. Avoid opportunistic refactors, formatting churn, renames, and unrelated cleanup.
- Do not duplicate an existing service, cache, scheduler, renderer path, or diagnostic. Search for existing implementations first.
- Preserve public APIs, serialized formats, save compatibility, user settings, and existing behavior unless the request explicitly requires changing them.
- For performance work, follow existing chunk/region batching, dirty/invalidation, worker scheduling, memory-budget, and GPU upload paths rather than adding per-frame work or per-object resources.
- Do not weaken correctness, collision, lighting, texture, or persistence behavior just to reduce code or resource use.
- Keep comments and documentation concise; document non-obvious invariants and why a performance-sensitive choice exists.

## 3. Avoid expensive and unnecessary operations

- Do not run a full build for documentation-only changes.
- Do not run benchmarks or the in-game full diagnostics suite unless the change affects runtime performance or the user asks for measurements.
- Prefer the smallest relevant test or diagnostic project. The standalone test command is:
  `dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release`
- The application is Windows-only WPF/.NET 10 x64 with OpenGL 3.3. A Linux environment cannot validate the Windows GUI/runtime; report that limitation rather than claiming a successful app build.
- Preserve incremental build caches. Do not delete `bin`, `obj`, `VoxelForge_exe`, NuGet caches, or generated outputs unless the task explicitly requires a clean build and the reason is stated.
- `Build-EXE.bat` is the publish workflow. Inspect it before changing build behavior; it intentionally retains intermediate outputs for incremental compilation.
- Do not repeatedly restore packages when project dependencies have not changed. Use `--no-restore` for a build only after a valid restore is already available.

## 4. Tests and verification

- Before editing, identify a relevant existing test or diagnostic and extend it when practical.
- After code changes, run the narrowest relevant test. Run the standalone test project when changes touch shared storage, serialization, indexing, or related core logic.
- For UI, rendering, input, audio, or platform behavior that cannot be exercised in the available environment, state exactly what was not verified.
- Do not claim visual correctness, profiler improvements, successful Windows publishing, or runtime behavior without actually testing them.
- Review the final diff for accidental changes, whitespace churn, generated files, and unrelated modifications.

## 5. Git workflow

- Work from the current `main` branch and create a focused branch for each independent task.
- Keep commits small and use descriptive messages. Do not bundle unrelated requests.
- Whoever adds a version adds their GitHub name and that version to `Core/Credits.cs`; a test fails when the project's version is not listed there.
- Open a pull request with a concise summary and test/verification status.
- Check the PR diff and mergeability before merging. Never force-push, overwrite another person's work, or resolve conflicts by discarding changes without understanding them.
- After merge, report the PR, commit/merge result, changed files, and tests actually run.

## 6. Project architecture quick map

- `App/`: application startup and lifecycle.
- `Controllers/`: focused app and OS-facing controllers, including first-person pointer lock.
- `Core/Concurrency/`: input/frame handoff and concurrency primitives.
- `Core/Performance/`: CPU worker scheduling and performance guards.
- `Core/Rendering/`: shared render interfaces, indexed chunk meshes, packed vertices, GPU range allocation, and render preparation.
- `Core/World/`: voxel storage, world representation, collision occupancy, and memory budgeting.
- `Features/Building/`: block palette, editor modes, placement, selection, microblocks, and texture makers.
- `Features/Rendering/` and `Features/World/`: runtime rendering and world/chunk behavior.
- `Features/Camera/`, `Features/Player/`, `Features/Projects/`, `Features/Settings/`, and `Features/Audio/`: focused runtime features.
- `Features/Projects/`: project and world persistence.
- `UI/Windows/`: WPF window layout and lifecycle.
- `Sky/`: sky configuration, time system, mesh, and shaders.
- `Debug/`: lightweight feature event logs and bounded cross-feature issue history.
- `Diagnostics/` and `Tests/`: performance/resource diagnostics, benchmarks, and regression checks.
- `Assets/Textures/`: built-in texture atlases. Preserve source atlas dimensions and nearest-neighbor/pixel-art expectations.

## 7. Known project constraints

- Target: `.NET 10`, `net10.0-windows`, x64, WPF, OpenGL 3.3.
- Keep the app single-file publish configuration intact unless explicitly asked to change packaging.
- The test project is excluded from the application compile by the main project file.
- Regular blocks and custom microvoxel/tiny-block geometry have distinct meshing paths. Do not assume an optimization or rendering fix for one automatically applies to the other; verify each path.
- Custom block microvoxels use a 16×16×16 local grid (4096 occupancy positions). Preserve the established indexing and parent-cell collision model unless the feature design changes.
- Texture atlas face selection, UV orientation, filtering, and top/bottom face behavior are correctness-sensitive. Validate all six faces when changing mesh generation.
- World editing and custom block maker modes have save/restore and autosave boundaries. Inspect those flows before changing workspace lifecycle or persistence.

## 8. Keep this guide maintained

Update this file only when a durable architecture, workflow, or verification rule changes. Do not append per-task history here; put historical changes in `Documentation/UpdateLog.md` and ongoing work in `Documentation/UpdatePlans.md`.
