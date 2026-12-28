# VoxelForge — Complete Engine Rewrite Plan

## Goal

Replace the current world, editing, streaming, collision, and rendering engine with a new standalone .NET engine. The WPF application remains a temporary shell/reference until the replacement reaches feature parity. The target rendering design is **independent per-chunk meshes with chunk-level LOD and batched draw submission**. Do not merge distant chunk geometry at runtime as the default pipeline.

## Core rules

- One authoritative world store owns all voxel and custom-shape data. Meshes, collision, lighting, and LODs are derived caches.
- A chunk is the smallest independently editable, invalidatable, cullable, and evictable render unit.
- Keep geometry ownership per chunk. Reduce draw calls by batching commands, not by joining many chunks into one huge mesh.
- Spatial groups may help broad-phase culling and job priority, but do not own or replace their member chunks' geometry.
- Near chunks stay fully editable. Far chunks stay render-only views of the same source data.
- All heavy work uses immutable snapshots on bounded background workers. No mesh build, LOD conversion, collider rebuild, compression, or disk work in input or draw callbacks.
- Every chunk has a revision. A derived result is publishable only while all source revisions still match.
- One representation-ownership manager coordinates render distance, LOD selection, culling, resource budgets, and eviction.
- Report architecture conflicts before integrating a feature. Replace incompatible systems; do not run two competing owners in parallel.

## 20-step plan

### Phase 1 — protect and define

1. **Protect the current app** — Keep the working app and backup branch unchanged. Build the replacement as a separate library.
2. **Record the baseline** — Capture frame-time consistency, FPS, CPU/GPU use, memory, draw calls, uploads, and known bugs on the target PC. Use the same worlds and actions for later comparisons.
3. **Lock feature requirements** — Record placement, breaking, hold-to-repeat, preview, selection, undo/redo, save/load, custom 3D blocks, microvoxels, collision, camera/mouse, menus, sound, settings, and horizontal/vertical render distance.
4. **Audit the old engine** — Mark each old system reusable as a standalone algorithm, replace, or incompatible. Trace ownership and data dependencies; do not copy an old subsystem merely because it already exists.

### Phase 2 — build the new foundation

5. **Create the engine boundary** — Keep WPF as the temporary app shell. Define a small host interface for lifecycle, input, viewport size, settings, frame submission, and diagnostics. No WPF or OpenTK types inside the engine core.
6. **Set up simple engine modules** — Use clear modules for Core, World, Editing, Meshing, Streaming, Rendering, Collision, Assets, Persistence, and Diagnostics. Avoid unnecessary layers.
7. **Define the complete canonical voxel format** — Support ordinary materials, custom 16³ shape occupancy and per-cell material IDs, microvoxel detail, compressed repeated/uniform regions, and stable asset references. There must be one source of truth, not a material-only world plus separate live stores.
8. **Add chunk revisions and change events** — Edits increment each affected chunk once per transaction. Change sets identify affected chunks and boundary neighbors. Derived meshes, colliders, lighting, and LOD caches record their source revisions.

### Phase 3 — editing and near chunks

9. **Build edit transactions** — Route placement, breaking, strokes, selection tools, undo/redo, and bulk edits through the canonical store. Commit atomically, coalesce repeated writes, and mark only affected data dirty.
10. **Build independently owned chunk meshes** — Each 16³ chunk owns its bounds, mesh revision, GPU range/handle, and lifecycle. Rebuild only edited chunks and neighbors whose shared boundary faces changed.
11. **Build the background meshing pipeline** — Workers consume immutable chunk snapshots plus required neighbor boundary data. Bound active jobs and queued bytes; coalesce duplicate requests; cancel or discard stale results.
12. **Implement the basic chunk mesher** — Start with correct face visibility, indexed geometry, and material groups. Add greedy merging inside an individual chunk where it reduces geometry without increasing edit cost or causing boundary errors. Do not merge geometry across chunk ownership boundaries.

### Phase 4 — render distance and distant detail without merge spikes

13. **Keep one mesh owner per chunk at every distance** — Near and far chunks remain independent mesh resources. Render distance determines which chunk coordinates are resident/visible; it does not change data ownership or require merging chunks into one 3D model.
14. **Add per-chunk LODs, not merged super-meshes** — LOD0 is full detail. Add simpler LODs per chunk only after the base pipeline is stable. LOD meshes are derived caches keyed by chunk revision and LOD algorithm version. For distant chunks, prefer a valid cached/precomputed LOD; otherwise keep the best existing chunk mesh or defer detail upgrades rather than forcing synchronous conversion.
15. **Use spatial groups only for broad-phase work** — Organize chunk bounds into small 2³ or 4³ groups to reject whole areas quickly and prioritize streaming. After a group passes broad-phase checks, frustum-test and draw its visible chunks individually. Group bounds never suppress a visible member chunk and group membership never transfers mesh ownership.
16. **Batch draw submission while preserving chunk identity** — Group visible chunk draw commands by pass/material and use multi-draw/instanced submission when supported. Keep per-chunk bounds, index ranges, revisions, and eviction records. If batching is unavailable, use the simplest correct per-chunk path; do not solve draw-call pressure with one world-sized mesh.
17. **Make LOD preparation spike-safe** — Generate or refresh LODs only on workers from immutable snapshots. Use a low-priority queue, strict worker and byte/time budgets, and at most a small number of uploads per frame. Cache completed LODs optionally on disk using source revision plus algorithm version. Keep the current valid mesh as fallback until the replacement LOD is ready. Edits invalidate affected chunk LODs; they do not synchronously rebuild distant geometry.

### Phase 5 — integration and runtime control

18. **Unify streaming, collision, and resource ownership** — Horizontal and vertical render-distance checks, movement-ahead priority, near edit reach, collision residency, GPU memory budgets, and eviction all consult the same chunk/representation state. Nearby collision derives from canonical data; distant visual meshes are never physics authority. Never evict visible active-view data to admit a less important far upload.
19. **Add engine-wide diagnostics and integration tests** — Report queue depth, active jobs, stale results, chunk/LOD states, mesh build time, upload bytes/time, draw calls, culling counts, memory, and feature-attributed failures. Test editing during builds, chunk seams, negative coordinates, rapid movement, near/far transitions, memory pressure, save/load, and all user controls.

### Phase 6 — switch safely

20. **Reach parity, compare, and switch** — Repeat baseline workloads on the same target PC. Compare frame pacing, CPU/GPU time, memory, draw calls, upload spikes, edit response, visual correctness, and streaming stability. Switch the app to the new engine only when the completion rules pass. Keep rollback until the new path is proven; then remove obsolete owners and duplicate systems.

## Render strategy decision

### Per-chunk geometry is the default

- **Fast edits:** one edit invalidates one chunk and only boundary neighbors; it does not rebuild a multi-chunk mesh.
- **Culling:** each chunk can be rejected independently by render distance and frustum tests. A large merged mesh forces coarse visibility and can keep hidden geometry resident/drawn.
- **Streaming:** chunks can arrive, change LOD, or be evicted independently. A single merged object couples the lifetime of many chunks.
- **Low-end hardware:** avoid large runtime cluster conversions and large one-frame uploads. Load usable chunk geometry first, then make optional upgrades under strict budgets.

### Reduce draw calls without merging geometry

Store chunk mesh ranges independently, then batch visible draw commands by material/pass when the graphics backend supports it. A batch is a submission optimization only: chunk bounds, revision, ownership, visibility, and eviction remain independent. Grouping chunks for broad-phase culling is also allowed, but the final visibility and draw decision remains per chunk.

### Distant chunks and optional caches

Do not dynamically merge every distant chunk into a 2³/4³ cluster mesh during gameplay. The default far path uses independent chunk meshes with lower-detail per-chunk LODs. Reuse a revision-matched cached LOD when available. If absent, the worker may create it gradually at low priority while the existing mesh remains active; when no safe fallback is available, defer the upgrade or keep the chunk outside the active render range. Optional pre-baked cluster geometry may be investigated later for static/exported worlds only, and only if measurements show per-chunk draw submission is still the bottleneck after batching. Such data remains disposable render cache and cannot replace source chunks.

### One ownership policy for distance and LOD

- Render distance is measured in chunk coordinates and applies independently on horizontal and vertical axes.
- Every chunk has exactly one active representation at a time: its selected per-chunk LOD or no draw.
- Use hysteresis between LOD distance bands to avoid rapid toggling while moving near a boundary.
- The old representation remains visible until its replacement is ready; switch atomically to avoid holes.
- A chunk edit increments its revision, refreshes local detail as priority, and invalidates that chunk's far LOD cache. Neighbor boundary edits invalidate only adjacent chunk meshes that share the affected face.
- Spatial groups only accelerate broad-phase visibility/priority; they never cause overlapping chunk and group geometry to be rendered.

## Systems that must not coexist as competing owners

- Legacy RLE and hierarchical write-through stores versus the new canonical world store.
- Legacy compressed microvoxel storage versus the new canonical payload/descriptor system.
- Legacy near/far renderer versus the new per-chunk representation and LOD manager.
- Legacy chunk build queue versus the new revisioned snapshot job pipeline.
- Legacy collision projections versus the new collision cache derived from the canonical world.
- Multiple render-distance controllers, GPU eviction policies, or upload budgets. There must be one shared policy.

## Completion rules

- The engine builds independently without WPF/OpenTK dependencies.
- One canonical store supports ordinary blocks, custom shapes, microvoxels, undo, save/load, and metadata.
- Near and far chunk meshes are independent derived resources; no runtime merged cluster is required for ordinary distant rendering.
- Chunk revisions reject stale mesh, collision, and LOD results.
- Render distance, culling, LOD, uploads, and eviction share one ownership model.
- Edits rebuild only the changed chunk and required boundary neighbors; far LOD regeneration is deferred and bounded.
- Batching reduces submission overhead without losing per-chunk culling or lifecycle.
- No heavy mesh conversion or bulk upload occurs on input/draw callbacks.
- All required controls and features pass individual and cross-feature regression tests.
- Performance is measured against the same target-PC baseline and workload before switching.
- Old systems are removed only after the new engine owns all corresponding responsibilities and rollback checks pass.

## Implementation guardrails

- Build the replacement beside the legacy app. Do not rename the old architecture and call it a rewrite.
- Do not add Vulkan, advanced occlusion, runtime cluster geometry merging, adaptive systems, or speculative optimization layers before the simple chunk pipeline is stable and measured.
- If an existing feature does not fit the new contracts, report the conflict and define its replacement before implementation.
- Test each major stage. Keep updates short and distinguish tested behavior from planned behavior.
