# VoxelForge Diagnostic Results

This file is the running, human-readable log for Step 1. Add new runs newest-first.
Raw timestamped JSON baselines remain under `%LOCALAPPDATA%\\VoxelForge` on the test PC.

## Run 01 — 19 December 2026, 17:22:58 UTC

| Field | Value |
|---|---|
| App version | 1.5.60 |
| Operating system | Windows 11 build 22631 (reported as Microsoft Windows 10.0.22631) |
| CPU | Intel Core i5-1155G7, 8 logical processors |
| GPU | Intel Iris Xe Graphics |
| Graphics API | OpenGL |
| Viewport | 1266 × 742 |
| World | 1,425 blocks, 71 populated chunks |
| Render distance | 384 blocks (24 chunks) |
| VSync / FPS cap | On / 60 FPS |
| Render scale | 100% |
| Test status | Complete: 9 render stages, 8 CPU tests, 9 resource samples |

### Main results

| Area | Measurement | Result |
|---|---|---:|
| Compact header snapshot | FPS / last renderer callback interval | 32 FPS / 31.88 ms |
| Normal app render work | Renderer CPU / GPU | 0.19 ms / 1.80 ms |
| Forced benchmark cadence | Current scene frame interval | 4.8 ms average |
| Forced benchmark cadence | All-passes frame interval | 4.0 ms average |
| All render passes | CPU / GPU | 0.24 ms / 1.65 ms |
| WPF callback | Average / samples | 0.32 ms / 168 |
| Dispatcher lateness | Average / samples | 474.95 ms / 1 |
| Process CPU | Average / peak | 10.2% / 13.5% |
| System CPU | Average / peak | 14.4% / 22.3% |
| Process RAM | Working set peak | 360.9 MB |
| Process RAM | Private bytes peak | 223.9 MB |
| Managed heap | Peak | 14.0 MB |
| GPU memory | Shared peak / dedicated peak | 2.1 GB / unavailable |
| Audio | Active voices / max callback | 0 / 2.828 ms |

### Isolated render stages

| Stage | CPU ms | GPU ms | Average callback interval |
|---|---:|---:|---:|
| Current scene | 0.25 | 1.80 | 4.8 ms |
| Sky | 0.05 | 0.14 | 3.5 ms |
| Void | 0.11 | 0.31 | 7.4 ms |
| Floor | 0.12 | 0.21 | 5.2 ms |
| Grid | 0.12 | 0.97 | 3.6 ms |
| Blocks/chunks | 0.17 | 0.38 | 3.6 ms |
| Particles | 0.05 | 0.19 | 3.5 ms |
| Editor overlays | 0.10 | 0.25 | 3.6 ms |
| All passes | 0.24 | 1.65 | 4.0 ms |

### Synthetic CPU tests

| Test | Average time | Average allocation | Output vertices |
|---|---:|---:|---:|
| Current mesh settings | 4.99 ms | 869.5 KB | 5,940 |
| Greedy meshing off | 7.24 ms | 1.6 MB | 9,900 |
| Hidden-face culling off | 8.98 ms | 897.7 KB | 8,916 |
| Ambient occlusion off | 1.72 ms | 869.5 KB | 5,940 |
| Sunlight shading off | 4.22 ms | 869.5 KB | 5,940 |
| Grid detail 1 | 0.27 ms | 85.0 KB | 1,136 |
| Grid detail 2 | 0.16 ms | 165.9 KB | 2,268 |
| Grid detail 3 | 0.31 ms | 331.2 KB | 4,536 |

### Live workload samples

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.19 ms | 83 |
| Camera update | 0.01 ms | 81 |
| Editing | 0.00 ms | 0 |
| Particle update | 0.00 ms | 0 |
| Chunk mesh build | 0.00 ms | 0 |
| Chunk queue wait | 0.00 ms | 0 |
| Chunk visibility | 0.04 ms | 1 |
| Grid preparation | 0.00 ms | 0 |
| WPF callback | 0.32 ms | 168 |
| Dispatcher lateness | 474.95 ms | 1 |

## Findings and confidence

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 — investigate first | Frame delivery/pacing needs isolation; expensive OpenGL drawing is not supported as the main cause. | The compact header snapshot shows 31.88 ms while renderer CPU is 0.19 ms and GPU is 1.80 ms; forced benchmark intervals are 3.5–7.4 ms. | Medium-low; the header is a point-in-time value and presentation/wait time are not separately timed. |
| 2 — fix measurement | The 474.95 ms dispatcher result is not a reliable stall measurement. | Only one sample was collected, and version 1.5.60 used a DispatcherTimer at `ApplicationIdle`, which waits behind higher-priority dispatcher work. | High. |
| 3 — later optimization | Ambient occlusion is expensive in the synthetic mesh test. | Disabling AO reduced this test from 4.99 ms to 1.72 ms. | Medium; the test uses synthetic input and does not represent a full world rebuild. |
| 4 — preserve | Greedy meshing and hidden-face culling reduce mesh work and geometry. | Turning greedy meshing off raised time to 7.24 ms and vertices to 9,900; turning face culling off raised time to 8.98 ms and vertices to 8,916. | High for this synthetic test. |
| 5 — low priority | Grid GPU work is the largest isolated pass, but is still under 1 ms here. | Grid GPU time was 0.97 ms; all-passes GPU time was 1.65 ms. | Medium. |
| 6 — not tested | Block placement, chunk rebuilding and streaming bottlenecks remain unmeasured. | Editing, mesh build, queue wait and grid preparation all reported zero samples. | High. |

### Important interpretation notes

- The 31.88 ms compact-header interval and 3.5–7.4 ms benchmark intervals are not an apples-to-apples comparison. The benchmark attaches to `CompositionTarget.Rendering` and forces viewport invalidation at each WPF composition tick; normal rendering is demand-driven.
- The documented controlled benchmark profile calls for VSync off and the FPS cap set to Unlimited. This run used VSync on and a 60 FPS cap. The reported world also does not match either documented empty or 7,152-block standard fixture.
- With VSync enabled, the software FPS cap is not applied by this code path. The actual display refresh rate was not included in version 1.5.60's compact report.
- Dispatcher lateness had only one sample and was measured at `ApplicationIdle`; do not treat 474.95 ms as proof that the UI thread froze for that duration.
- Mesh CPU tests use synthetic block data. They do not measure the cost of rebuilding the user's actual 71 populated chunks.
- Zero workload samples mean the activity was not measured during the capture, not that the subsystem is free or broken.
- GPU engine usage is a driver estimate. Dedicated VRAM was unavailable; shared GPU memory is not dedicated VRAM.

## Step 1 action list

1. **1.5.61 — improve measurement:** move the dispatcher probe to `DispatcherPriority.Input`, include frame sample counts and P95 callback intervals, and record the detected display refresh rate in the compact report.
2. **Next user capture:** run again with the documented controlled profile: VSync off, FPS Unlimited, 100% render scale, anti-aliasing off, same viewport size. Use the standard fixture and let chunk streaming settle.
3. **Compare cadence:** check normal-app FPS, average/P95 callback interval, dispatcher lateness and sample count. Repeat with VSync on as a separate run; do not mix the two runs.
4. **Measure actual editing:** perform a short, repeatable block-place/break test during a later diagnostic capture so edit, chunk mesh and queue measurements are populated.
5. **Then optimize:** only after the pacing data is clear, profile AO and grid cost with the same world and controlled settings.

Do not disable greedy meshing or hidden-face culling based on these results. Do not change block placement, world data, or renderer architecture yet.
