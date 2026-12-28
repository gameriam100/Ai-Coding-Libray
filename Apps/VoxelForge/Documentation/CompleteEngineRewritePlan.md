# VoxelForge — Complete Engine Rewrite Plan

## Goal

Replace the current world, editing, streaming, collision, and rendering engine with a new standalone .NET engine. Distant world areas are generated and displayed as **3D model regions**. When the player approaches, those regions are prepared and **materialized into editable 16³ voxel chunks**. When the player leaves, the editable chunks may be cached and later returned to model representation.

The visible model is never the only copy of world data. Both representations come from one authoritative region source, so conversion does not lose block, shape, material, or edit information.

## Core rules

- **One source of truth:** authoritative region data stores the generated world content and committed edits. 3D models, editable chunks, collision, lighting, and GPU meshes are derived representations.
- **Far = model-only:** distant regions render as bounded 3D model tiles. They cannot be mined, placed into, selected as individual blocks, or used as editable voxel collision.
- **Near = editable chunks:** before a region enters interaction reach, materialize its data into 16³ chunks and prepare the required meshes and collision.
- **Never convert the GPU mesh back into the world:** materialize chunks from the original region source data or deterministic generation recipe plus edit journal. A rendered triangle mesh may have lost voxel/material detail.
- **One representation owner:** each region is either model-only, preparing chunks, chunk-editable, or returning to model. Never draw both representations as active geometry for the same region.
- **Finite interaction range:** remove infinite block reach. Mining and placement use a short hard maximum range; model-only regions always reject edit requests, regardless of pointer ray or UI state.
- **Prepare ahead of the player:** start chunk materialization before the player can reach the model-only region. If preparation is late, keep editing disabled and do not let the player enter an unprepared region.
- **Bound all heavy work:** model generation, chunk materialization, meshing, collision generation, compression, and GPU uploads run in budgeted background work, never in input or drawing callbacks.
- **Reject stale work:** every region and chunk has revisions. A model, chunk, mesh, or collider result publishes only if all source revisions still match.
- **One coordinated policy:** render distance, model/chunk transitions, edit reach, culling, streaming priority, memory budgets, and eviction use the same region/chunk ownership state.
- **Replace conflicts:** if a legacy feature assumes a different owner or data format, report it and replace/adapt it before integration. Do not run competing systems side by side.

## 20-step plan

### Phase 1 — protect and define

1. **Protect the current app** — Keep the working WPF app and backup branch unchanged. Build the replacement as a separate .NET engine library until it is ready to host.
2. **Record the baseline** — Capture frame-time consistency, FPS, CPU/GPU use, memory, draw calls, upload spikes, loading stalls, and known bugs on the target PC using repeatable worlds and actions.
3. **Lock feature and range requirements** — Record placement, breaking, held repeat, preview, selection, undo/redo, save/load, custom 3D blocks, microvoxels, collision, camera/mouse, menus, sound, settings, and horizontal/vertical render distance. Remove infinite reach. Set an initial hard mining and placement cap of **4 world blocks** and validate it in play tests.
4. **Audit the old engine** — Mark each system reusable as a standalone algorithm, replace, or incompatible. Trace world data, model/mesh ownership, render distance, editing, collision, input, saving, and memory dependencies.

### Phase 2 — establish the authoritative world source

5. **Create the engine boundary** — Keep WPF as the temporary shell. Define a small interface for engine start/stop, input, viewport size, settings, frame submission, and diagnostics. The engine core must not reference WPF, MainWindow, or legacy renderer types.
6. **Set up simple engine modules** — Use clear owners for Core, World, ModelGeneration, ChunkMaterialization, Editing, Meshing, Streaming, Rendering, Collision, Persistence, Assets, and Diagnostics. Avoid duplicate managers for the same responsibility.
7. **Define canonical region source data** — Store enough information to reproduce exact voxel contents: material IDs, custom 16³ shape occupancy/materials, microvoxel detail, compressed repeated/uniform data, asset references, and procedural seed/parameters where applicable. Store player edits as authoritative changes to this data. A GPU mesh or simplified model is never the source of truth.
8. **Add revisions and dependency tracking** — Give each chunk and 2×2×2-chunk model tile a revision. Change sets identify changed chunks, boundary-dependent neighbor chunks, and affected model tiles. Chunk meshing snapshots capture a 3×3×3 revision neighborhood so a later neighbor edit or insertion invalidates stale geometry. Derived jobs publish only when all recorded revisions still match.

### Phase 3 — generate distant 3D models

9. **Build the model-generation pipeline** — Generate far 3D model geometry directly from canonical region source data or its deterministic generation recipe. Run generation through a bounded background coordinator from immutable region snapshots. Validate CPU geometry before handing it to the host for budgeted GPU upload. Tag results with region revision and model format version; discard stale output. A production builder must support ordinary blocks, custom shapes, and microvoxels.
10. **Use bounded model tiles** — Start with 2×2×2 chunks (eight 16³ chunks) per model tile. Capture only source chunks in that tile and track its region revision. This keeps culling, caching, streaming, and rebuild work local; never combine the entire world into one giant model. Tiles are render-only and cannot own or delete source data.
11. **Build the representation transition manager** — Define explicit states: ModelOnly, PreparingChunks, EditableChunks, and ReturningToModel. Use source-revision job tokens and separate enter/exit thresholds (hysteresis). Begin materialization at least one full chunk before the player can reach the edit boundary. Keep the model visible while chunks prepare, then atomically swap ownership so there are no holes or double draws.

### Phase 4 — materialize editable chunks and restrict interaction

12. **Enforce finite mining and placement reach** — Remove every infinite-range setting, shortcut, and code path. Use a hard 4-world-block maximum for both mining and placing. Validate distance and editable-region ownership inside the atomic world-edit transaction, not only in the UI. Reject all edits against ModelOnly, PreparingChunks, and ReturningToModel regions; validate every target before committing a multi-edit batch.
13. **Materialize 16³ chunks from source data** — When a region enters the preparation radius, decode/generate only the required chunk data from the canonical source and edit journal. Use bounded background jobs and memory budgets. Do not voxelize the rendered model or block the camera/input thread. Discard results when source revisions change.
14. **Prepare near meshes and collision** — Build editable chunk meshes and nearby collision from the same immutable chunk snapshots. Include neighbor boundary data for face correctness. The region remains model-only until the required chunks, mesh, and collision are ready; switch representations atomically.
15. **Route all editing through transactions** — Placement, mining, drag strokes, selection tools, bulk actions, undo, and redo must validate finite reach and EditableChunks ownership, then commit to canonical region data. Update active chunks immediately and mark the corresponding far model tile stale for later regeneration.

### Phase 5 — unify streaming, render distance, and performance

16. **Make render distance control both representations** — Apply horizontal and vertical limits to model tiles and editable chunks around the player. Prioritize immediate edit/collision chunks, the chunk-materialization warm-up ring, visible model tiles, then distant model generation. Do not prepare editable chunks across the entire render distance.
17. **Return distant areas to model representation safely** — When the player moves away, retain recently used chunks for a short cache period, then build/update the model tile from the latest canonical source revision. Keep chunk data until the model is ready; atomically switch and release editable mesh/collision resources only after ownership transfers. Never discard edits during dematerialization.
18. **Apply low-cost far rendering and budget all resources together** — Disable shadow casting for distant model tiles and distant chunks; generate/use shadows only for the close gameplay ring. Use higher texture mip levels, shared basic far materials, and simple lighting with no expensive specular or extra far-material passes. Blend far model silhouettes into atmospheric fog at the configured render edge. Add a small load/unload hysteresis buffer: prepare tiles just inside the visible edge and retain them slightly beyond it, while fog keeps the actual visible boundary fixed. Cull model tiles by bounds and editable chunks individually. Limit model builds, chunk conversions, active worker jobs, shadow work, upload bytes/time per frame, and retained memory. Protect the active view and conversion warm-up ring from eviction. A full GPU or RAM budget must defer far work rather than freeze input or evict nearby editable data.

### Phase 6 — integrate, test, and switch

19. **Add engine-wide diagnostics and cross-feature tests** — Report region representation states, model/chunk counts, conversion queue, active jobs, stale results, edit refusals by reason, finite reach checks, model build time, chunk materialization time, mesh/collider time, upload bytes/time, draw calls, culling, memory, and feature-attributed errors. Test edits during conversion, rapid approach/retreat, boundary seams, negative coordinates, vertical render distance, memory pressure, save/load, and all controls.
20. **Reach feature parity, compare, and switch** — Repeat Step 2 workloads on the same target PC. Compare frame pacing, CPU/GPU use, memory, model/chunk transition spikes, edit response, draw calls, visual correctness, and stability. Switch the app to the new engine only after all completion rules pass. Keep rollback until verified, then remove legacy owners.

## Representation design

### Authoritative region data

The canonical source contains enough exact information to reproduce both render models and editable chunks. It may use compact voxel data, custom-shape descriptors, microvoxel descriptors, procedural recipes, and an edit journal. It is not a GPU resource. Saving and undo/redo operate on this source, not on rendered triangles.

### Distant 3D model regions

- Distant world areas appear as 3D model tiles built from the canonical source.
- Keep tiles bounded (initial target: 2³ or 4³ chunk extents) so visibility, memory, and updates stay local.
- Model tiles are read-only visual representations. They do not expose individual block hit targets or editable voxel collision.
- Model tiles can be cached by region revision and generator/mesher version.
- A change to source data marks only the affected tile dirty; rebuild it later on a worker.

### Near editable chunks

- Use 16³ chunks as the editable unit.
- Materialize only chunks within the player interaction and collision area, plus a warm-up ring.
- Keep per-chunk revision, mesh, collider, and resource ownership.
- Edits update canonical source data and active chunk state in one transaction; only affected chunks and necessary boundary neighbors are rebuilt.
- A chunk may be unloaded after its edit state is committed and the replacement model tile is ready.

### Far rendering quality and edge behavior

- **Shadows:** far 3D model tiles and distant chunks do not cast shadows. Only the close gameplay ring contributes shadow casters and shadow-map work. Shadow distance follows the same active representation/range manager; do not maintain a separate far-shadow distance that can disagree with render distance.
- **Far shaders:** use a simple far-material variant with basic diffuse/ambient lighting. Disable expensive specular response and additional material passes for distant representations. Avoid per-model shader variants that increase state changes.
- **Textures/materials:** select lower-resolution mip levels as distance increases, with safe mip selection and filtering. Share a small set of far materials/texture bindings across model tiles and distant chunks. Keep near materials and texture quality unchanged.
- **Fog:** blend distant model colors and silhouettes into atmospheric fog that matches the current sky/horizon. Fog is a visual boundary treatment only; it must not alter canonical data, chunk conversion, edit reach, collision, or streaming ownership.
- **Hysteresis:** begin loading/refreshing visible model tiles just inside the configured render edge. Retain already-loaded tiles a small distance beyond that edge before unloading. Keep the actual visible limit at the configured distance using fog/fade, so the buffer prevents pop-in without silently increasing render distance.
- **No duplicate owners:** the far shader, fog, and shadow rules apply according to the same ModelOnly/PreparingChunks/EditableChunks state. They are not additional render-distance controllers.

### Transition and interaction rules

- The initial mining/placement hard cap is 4 world blocks. There is no infinite option.
- A target is editable only when its owning region is in EditableChunks and the required chunk is resident and current.
- Being visually close to a model does not make its blocks editable. Pointer hits against model-only regions are ignored.
- Chunk preparation begins before the player reaches the interaction boundary. If preparation fails or falls behind, keep the model visible, refuse edits, and prevent movement into an unprepared collision region.
- Use hysteresis so a player moving along a threshold does not repeatedly convert the same region back and forth.
- At no point may the model and editable chunks both render as active owners of the same region.

### Work scheduling

Prioritize: (1) current edits and their affected data, (2) collision and chunk materialization immediately around the player, (3) nearby mesh rebuilds, (4) visible model generation, (5) far model refreshes and cache upgrades. Coalesce duplicate requests, reject stale results, cap worker concurrency, and process GPU uploads in small budgets.

## Legacy systems that must be replaced or adapted

- RLE plus hierarchical write-through storage must not remain a second live authority beside the canonical region source.
- Compressed microvoxel storage must be represented by the canonical region data format and its edit transactions.
- The old far-chunk/LOD renderer must be replaced by the model-tile and editable-chunk representation manager.
- The old chunk build queue must be replaced with revisioned model-generation and chunk-materialization jobs.
- Legacy infinite or long-range edit paths must be removed at the engine transaction layer, not merely hidden in the UI.
- Collision projections must be rebuilt from canonical data and enabled only for the appropriate nearby editable/materialized area.
- Render distance, model residency, chunk residency, GPU budgets, RAM budgets, and eviction must share one policy.

## Completion rules

- The replacement engine builds independently without WPF/OpenTK dependencies.
- One canonical region source can reproduce model tiles and editable chunks without losing custom shapes, microvoxels, materials, edits, or metadata.
- Distant areas render as bounded 3D model tiles; nearby areas become editable 16³ chunks before the player can interact with them.
- Model-only and preparing regions reject mining and placing at the engine transaction layer.
- Infinite block range is removed; mining and placement obey the finite 4-world-block cap.
- Model/chunk transitions have no holes, overlap, lost edits, or repeated thrashing.
- Distant model tiles/chunks do not cast shadows; shadow-map work is limited to the close gameplay ring.
- Far materials use simple lighting, shared material state, and distance-appropriate texture mips; near material quality remains unchanged.
- Atmospheric fog hides the outer model edge without changing world data or render-distance ownership; hysteresis prevents edge popping while respecting the configured visible limit.
- Chunk revisions prevent stale models, chunks, meshes, and colliders from publishing.
- Render distance applies horizontally and vertically to both representations.
- Worker queues, conversion jobs, model generation, GPU uploads, and memory use stay bounded.
- Placement, breaking, held multi-place, selection, preview, undo/redo, save/load, collision, camera/mouse, menus, sound, and settings pass regression tests.
- Performance and transition spikes are compared against the same target-PC baseline.
- Legacy systems are removed only after the replacement owns their responsibilities and rollback checks pass.

## Implementation guardrails

- Build the replacement beside the old app; do not rename the legacy engine and call it a rewrite.
- Do not build chunks for the entire render distance. Only materialize the edit area and its warm-up ring.
- Do not use rendered model triangles as the only data used to reconstruct editable chunks.
- Do not allow mining, placing, selection, or block-level hit testing on model-only regions.
- Do not put model generation, chunk conversion, meshing, or collision rebuilds on the input or drawing thread.
- Do not render far model/chunk shadow casters or enable expensive far shader passes by default.
- Do not let fog or hysteresis silently expand the configured visible render distance.
- Do not add extra culling, adaptive, graphics-backend, or compression systems until the simple model/chunk pipeline is stable and measured.
- Report incompatible features and their replacement before integration. Test each major stage and distinguish verified behavior from planned work.


## Current implementation status

This status records code that exists in the replacement engine. A step is not considered fully complete merely because its interfaces or tests exist.

| Step | Status | Current result / remaining work |
|---|---|---|
| 1 | Complete | Backup and separate rewrite branch preserved. |
| 2 | Partial | Existing Windows CI baseline exists; repeatable target-PC gameplay measurements are still missing. |
| 3 | Partial | Feature list and 4-block interaction policy are defined; validate final range in the app after host integration. |
| 4 | Partial | Legacy owners and incompatibilities have been identified; full call-site migration audit remains. |
| 5 | Partial | Engine host boundary is now referenced by the Windows app as a separate .NET library and defines start/stop, viewer position, resize, settings, render sink, and diagnostics. A production WPF/OpenGL sink and MainWindow lifecycle wiring remain. |
| 6 | Partial | World, streaming, model generation, and editing modules have started; remaining modules still need implementation. |
| 7 | Partial | Canonical cell payload now supports ordinary blocks, custom-shape descriptors, per-cell shape materials, and uniform/repeated microvoxel descriptors. Save/load, edit journal, asset metadata, and compact persistent region backing remain. |
| 8 | Partial | Chunk and model-tile revisions, affected boundary chunks, adjacent tile invalidation, immutable chunk snapshots, 3x3x3 chunk meshing dependency snapshots, and model-tile boundary halo revisions exist. Persistent change events and full lighting/collision dependencies remain. |
| 9 | Partial | Bounded background model-build queue, CPU geometry validation, stale-result rejection, and empty-tile removal exist. The initial builder renders ordinary solid blocks with cross-chunk/tile face removal; custom-shape and microvoxel far meshing remain unsupported. |
| 10 | Started | 2x2x2-chunk tiles capture eight core chunks plus 24 six-face boundary snapshots. Initial model geometry can cull shared faces across chunks and adjacent tiles. Persistent tile caching and residency integration remain. |
| 11 | Partial | ModelOnly, PreparingChunks, EditableChunks, and ReturningToModel are coordinated by the engine host with hysteresis and revision/token checks. The WPF host is not wired. |
| 12 | Partial | Engine host computes reach from the viewer and routes edits through atomic transactions. Legacy app edit tools are not routed yet. |
| 13 | Partial | Bounded workers, descriptor-aware byte accounting, a revision-aware LRU resident cache, and region preparation hand off all eight current chunks while retaining the model. Main-window hosting remains. |
| 14 | Partial | Background near-chunk meshing and chunk collision publish together for ordinary solid blocks. Custom shapes and microvoxels are explicitly refused. |
| 15 | Partial | Engine placement, mining, batch editing, undo, and redo exist. Legacy app tools and selection are not migrated. |
| 16 | Partial | Resource-aware governor reserves GPU/RAM headroom, slows far tile admissions by free capacity and frame time, rate-limits near chunk conversion, pauses after GPU allocation refusal, and separates near/far upload budgets. Far-model and near-chunk queues require one-use admissions. Live GPU telemetry and application of the returned radius cap to the renderer remain. |
| 17 | Partial | Engine rebuilds distant models from committed world data and releases near chunks after the representation swap. In-game behavior is not verified. |
| 18 | Partial | Resource governor now prevents new far work from consuming reserved GPU/RAM headroom and backs off on allocation failures without increasing the configured GPU budget. Close-ring-only shadows, cheap far shaders/materials, lower mips, fog, and final render-edge integration remain planned, unimplemented, and unmeasured. |
| 19 | Partial | Tests cover canonical payloads, boundaries, stale model builds, chunk materialization, atlas readiness, edit gates, resource admission, ray payloads, GPU transactions, randomized queue/build policies, ten startup regression scenarios, and a host round-trip test. The two-tile admission regression now populates the third tile and passes Windows CI; in-game stress tests and visual integration remain. |
| 20 | Not started | Final comparison, application switch, and legacy removal remain. |

The latest development pass also adds a source-backed chunk materialization worker and a resource-aware streaming governor. The governor does not raise the GPU allocation limit: it preserves reserve headroom, caps near/far admissions and per-frame uploads, and backs off after allocation failures. Its telemetry source and returned radius cap are not yet connected to a live renderer, so this is not yet a fix to the legacy app's disappearing chunks. The replacement engine still is not hosted in the game window.


## Resource-aware render-distance governor

The new controller consumes measured/estimated GPU budget, resident GPU bytes, pending upload bytes, RAM budget and use, estimated near-chunk/far-tile costs, GPU allocation failures, and frame-time telemetry.

- It never raises the configured GPU budget or allocation maximum.
- Far rendering keeps a protected reserve of at least 32 MiB or 20% of the reported GPU budget, whichever is larger (bounded by the budget), plus capacity for two estimated nearby chunks.
- RAM keeps at least 64 MiB or 10% of its reported budget, and protects two estimated nearby chunks.
- Distant model admissions accumulate slowly from remaining capacity (up to 3 tiles/second, with a two-tile burst cap); each coordinator requires a one-use admission.
- Nearby chunk materialization has its own slower resource-based token rate and has priority over far expansion.
- GPU allocation failures pause new GPU work temporarily with an increasing backoff. The current valid representation is to remain visible; never clear it merely because a replacement allocation failed.
- Per-frame upload bytes are divided between near and far work and cannot exceed the existing configured upload limit.

This is implemented as a tested policy/coordinator gate. The real renderer still needs to supply trustworthy telemetry and obey the resulting maximum radius and upload tokens. Until that connection exists, no claim is made that the old app's GPU disappearance problem is fixed.
