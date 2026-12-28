# AI Start Here — VoxelForge

**Read this file before making any VoxelForge code changes.** It is the project-specific orientation and efficiency guide. Use it to avoid repeatedly scanning the repository or rediscovering established architecture.

## 1. Project facts

- App: VoxelForge, a 64-bit Windows desktop voxel editor/game.
- App shell: C#, .NET 10, WPF, OpenTK, OpenGL 3.3.
- Replacement engine: separate plain .NET 10 class library at `Engine/VoxelForge.Engine.csproj`; it has no WPF or OpenTK dependency.
- Main project: `VoxelForge.Native.csproj`.
- Solution: `VoxelForge.Native.sln`.
- Build entry point: `Build-EXE.bat`.
- Standalone test project: `Tests/RleStorage.Tests.csproj`.
- Main code areas:
  - `App/`: startup and application resources.
  - `Controllers/`: focused app controllers, including first-person pointer locking.
  - `Core/`: legacy engine systems retained only while the replacement is built.
  - `Engine/`: standalone replacement engine; do not add dependencies on legacy app types.
  - `Debug/`: lightweight feature event logs and bounded cross-feature issue history.
  - `Features/Blocks/`: all block, placement, selection, and build-mode code.
  - `Features/`: camera, player, audio, projects, rendering, and settings.
  - `UI/`: WPF windows and controls.
  - `Sky/`: sky configuration and shaders.
  - `Diagnostics/`: performance/resource diagnostics and benchmark tools.
  - `Assets/`: textures and other shipped assets.
  - `Documentation/`: update history and plans.
  - `Tests/`: standalone regression tests.

For a feature request, identify the owning folder and trace only the relevant call path. Do not read every source file by default.

## 2. Resource-efficient coding workflow

1. Read this file, then read only the relevant section(s) of `README.md`, `Documentation/UpdatePlans.md`, and `Documentation/UpdateLog.md` when they affect the task.
2. Inspect the repository tree once only if needed to locate an unfamiliar feature. Search for the specific class, method, setting, or UI label named by the request.
3. Read the smallest relevant source files or line ranges. Follow direct callers/dependencies only where needed to understand behavior.
4. Before editing, identify the owner and cross-feature dependencies. During the rewrite, build new engine behavior inside `Engine/`; do not gradually rename or reuse the old engine as the replacement.
5. Do not perform broad refactors, rename unrelated symbols, reformat whole files, regenerate assets, or touch unrelated subsystems for a focused request.
6. Do not repeatedly fetch the same file or entire repository tree. Reuse already-read source and prior task context when it is still current. Re-fetch only files whose branch/version may have changed or whose content is needed to verify a change.
7. Avoid copying large source files, generated output, binary assets, logs, or full diagnostics into the conversation. Request focused excerpts and summaries.
8. Run the narrowest relevant tests first. Run the full build/test suite only when the change warrants it or the user requests it. Do not claim a test/build passed unless it actually ran successfully.
9. For documentation-only changes, do not run a costly application build.
10. Finish with a short summary of files changed, behavior changed, tests actually run, and any remaining verification.

## 3. Replacement engine rules

- The replacement engine is a separate .NET class library. It must not reference WPF, OpenTK, `MainWindow`, or legacy `VoxelForge.Native` types.
- `Engine/World` owns the only authoritative world data. Meshes, collision, lighting, and far clusters are derived data and can be rebuilt.
- Every derived build records all source chunk revisions. Publish it only when every source revision still matches.
- Edits update world data first, then invalidate affected near meshes, collision data, and containing far clusters through one change path.
- Near chunks own editable detail. Far clusters own render-only regions. A region must never be rendered by both representations at the same time.
- Render distance, streaming priorities, near/far transitions, GPU upload limits, and resource eviction must share one representation-ownership policy.
- Run meshing, cluster merging, collider generation, compression, and expensive preparation from immutable snapshots on workers, never from input or drawing callbacks.
- Keep worker queues, active jobs, and per-frame GPU uploads bounded. Coalesce repeated invalidations and discard stale jobs.
- Do not copy legacy render, streaming, storage, or culling systems into the new engine. Adapt an individual algorithm only after checking its assumptions and validating it against the new contracts.
- Keep the old app working as a reference until the new engine passes feature parity and measured performance checks. Port behavior through explicit adapters; do not keep two live sources of truth.
- Report a feature as incompatible when its data model or ownership rules do not fit. Resolve the contract before wiring it into the new engine.

## 4. Build and test

- App target: `net10.0-windows`, runtime `win-x64`.
- Replacement engine target: `net10.0`, without Windows-only or graphics-package references.
- `VoxelForge.Native.sln` includes both the legacy app and `Engine/VoxelForge.Engine.csproj`.
- Use `Build-EXE.bat` for the supported Windows single-file Release publish workflow.
- The current script intentionally retains existing intermediate/publish caches to support incremental compilation. **Do not delete `bin/`, `obj/`, or `VoxelForge_exe/` as a routine step.** Do not add clean steps unless explicitly required to resolve a demonstrated stale-output issue.
- The script runs incremental NuGet restore and `dotnet publish` with `--no-restore`.
- Standalone tests can be run from the repository root:
  ```powershell
  dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release
  ```
- The test project is currently focused on RLE storage. Do not assume it covers rendering, WPF interaction, physics, or all game behavior.
- This environment may not have Windows/.NET build capability. If a build cannot be run, say so and provide the exact command for Windows verification.

## 5. Git and change management

- Work only under `Apps/VoxelForge/` for VoxelForge-specific changes unless a shared repository file genuinely needs modification.
- Use a focused branch and descriptive commit/PR title.
- Inspect the diff before opening or merging a PR. Ensure no unrelated/generated files are included.
- Merge only when the PR is mergeable and the change is reviewed for scope. The project owner has authorized committing and merging.
- Do not commit build outputs, temporary files, local settings, diagnostics dumps, or generated binaries.

## 6. Documentation discipline

- Update `Documentation/UpdateLog.md` for meaningful user-visible or architectural changes.
- Update `Documentation/UpdatePlans.md` only when priorities/status actually change.
- Keep documentation concise and avoid duplicating this guide.
- If architecture or build commands materially change, update this file and the README in the same change.

## 7. Completion checklist

Before reporting completion, confirm:
- [ ] The change directly addresses the request.
- [ ] Only relevant files were changed.
- [ ] Existing rendering, threading, storage, and collision patterns were respected.
- [ ] Relevant tests/builds were run, or limitations are explicitly stated.
- [ ] The diff contains no generated or unrelated files.
- [ ] The report distinguishes implemented behavior from behavior that still needs in-game verification.

**Default principle:** inspect narrowly, reuse existing systems, change minimally, validate proportionally, and report only verified results.
