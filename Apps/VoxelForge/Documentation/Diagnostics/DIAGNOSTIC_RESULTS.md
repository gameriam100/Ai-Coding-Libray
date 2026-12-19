# VoxelForge Diagnostic Results

## Run 07 — 19 December 2026, 18:17:48 UTC

| Field | Value |
|---|---|
| App version | 1.5.67 |
| Operating system | Windows 11 build 22631 (reported as Microsoft Windows 10.0.22631) |
| CPU / GPU | Intel Core i5-1155G7, 8 logical processors / Intel Iris Xe Graphics |
| Graphics API | OpenGL |
| Viewport / refresh | 1266 × 742 / 60 Hz |
| World / render distance | 1,506 blocks, 71 populated chunks / 384 blocks |
| VSync / cap / render scale | On / 60 FPS / 100% |
| Test | Complete: 9 render tests, 8 CPU tests, 9 resource samples |

### Main results

| Measurement | Result |
|---|---:|
| Rolling renderer FPS / last callback interval | 87 / 39.83 ms |
| Current scene frame average / P95 | 5.6 / 9.8 ms |
| All-passes frame average / P95 | 9.0 / 16.7 ms |
| All-passes renderer CPU / GPU | 0.23 / 3.80 ms |
| Grid renderer CPU / GPU | 0.10 / 1.38 ms |
| WPF callback full-benchmark average / max / samples | 0.43 / 4.91 ms / 33 |
| Dispatcher queue wait full-benchmark average / max / samples | 92.19 / 511.44 ms / 38 |
| Dispatcher queue wait latest-window average / samples | 240.56 ms / 1 |
| Process CPU average / peak | 6.6% / 10.5% |
| System CPU average / peak | 8.0% / 13.1% |
| Working set peak / private bytes peak | 351.8 / 214.3 MB |
| Managed heap peak | 14.3 MB |
| Process GPU engine peak | 71% |
| Dedicated VRAM / shared GPU memory peak | Unavailable / 4.0 GB |
| System RAM load maximum | 40% |
| Audio active voices / maximum voices | 0 / 24 |
| Audio callback average / maximum | 0.018 / 2.344 ms |

### Isolated render stages

| Stage | Frames | CPU ms | GPU ms | Frame avg / P95 ms |
|---|---:|---:|---:|---:|
| Current scene | 562 | 0.24 | 2.76 | 5.6 / 9.8 |
| Sky | 77 | 0.05 | 0.20 | 9.9 / 17.2 |
| Void | 146 | 0.10 | 0.59 | 4.9 / 16.7 |
| Floor | 242 | 0.09 | 0.45 | 3.2 / 8.6 |
| Grid | 167 | 0.10 | 1.38 | 4.2 / 8.5 |
| Blocks/chunks | 169 | 0.12 | 0.33 | 4.4 / 14.1 |
| Particles | 113 | 0.05 | 0.20 | 6.7 / 16.8 |
| Editor overlays | 117 | 0.08 | 0.25 | 6.2 / 16.7 |
| All passes | 84 | 0.23 | 3.80 | 9.0 / 16.7 |

### Synthetic CPU tests

| Test | Average ms | Allocation | Vertices |
|---|---:|---:|---:|
| Current mesh settings | 1.18 | 869.5 KB | 5,940 |
| Greedy meshing off | 1.75 | 1.6 MB | 9,900 |
| Hidden-face culling off | 1.91 | 897.7 KB | 8,916 |
| Ambient occlusion off | 0.98 | 869.7 KB | 5,940 |
| Sunlight shading off | 1.05 | 869.5 KB | 5,940 |
| Grid detail 1 | 0.56 | 83.4 KB | 1,136 |
| Grid detail 2 | 0.44 | 167.3 KB | 2,268 |
| Grid detail 3 | 0.32 | 331.2 KB | 4,536 |

### Latest one-second workload window

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.04 ms | 21 |
| Camera update | 0.01 ms | 8 |
| Editing | 0.00 ms | 0 |
| Particle update | 0.00 ms | 0 |
| Chunk mesh build / queue wait | 0.00 / 0.00 ms | 0 / 0 |
| Chunk visibility / grid preparation | 0.00 / 0.00 ms | 0 / 0 |
| WPF callback | 0.43 ms | 33 |
| Dispatcher queue wait | 240.56 ms | 1 |
| Render snapshot preparation | 0.00 ms | 32 |

### Findings

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 | Dispatcher queue delays remain variable and substantial. | Full benchmark average/max 92.19/511.44 ms across 38 samples; latest-window sample 240.56 ms. | High that long waits occurred; one sample cannot establish the latest-window trend. |
| 2 | WPF callback durations increased compared with Run 06, but remain much shorter than the queue-wait maximum. | Average/max 0.43/4.91 ms across 33 samples, versus 0.27/0.56 ms across 96 samples in Run 06. | High for measured values; 33 samples make the max sensitive to a single event. |
| 3 | All-pass GPU time and frame P95 are higher than Run 06. | GPU 3.80 vs 1.33 ms; frame P95 16.7 vs 9.1 ms. | Medium; GPU timing, workload and sample counts vary, so repeat before optimizing a stage. |
| 4 | Grid GPU time is higher than Run 06 but below Run 05. | 1.38 ms vs 0.88 ms in Run 06 and 2.42 ms in Run 05. | Medium; validate with repeat captures. |
| 5 | Synthetic mesh CPU times are much lower than Run 06. | Current settings 1.18 ms vs 4.97 ms; AO-off 0.98 ms vs 1.76 ms. | High that the reported values differ; low confidence in a performance change because the synthetic test is sensitive to run conditions. |
| 6 | No live chunk rebuild or edit work was measured in this phase window. | Edit, mesh, queue, visibility and grid samples are all zero. | High. |

### Comparison with Run 06

- World blocks increased from 1,485 to 1,506; populated chunks, viewport, refresh, render distance, VSync, cap and scale match.
- Full-benchmark dispatcher average/max increased from 60.14/484.22 ms to 92.19/511.44 ms. Both runs have 38 samples.
- Latest-window queue wait increased from 3.25 to 240.56 ms, but both latest-window values have only one sample.
- WPF callback average/max increased from 0.27/0.56 ms (96 samples) to 0.43/4.91 ms (33 samples). The different sample counts mean the maxima are not directly comparable as distributions.
- All-pass GPU time increased from 1.33 to 3.80 ms, and frame P95 from 9.1 to 16.7 ms. Repeat under controlled conditions before attributing this to a code regression.
- Grid GPU time increased from 0.88 to 1.38 ms.
- Current-settings synthetic mesh time fell from 4.97 to 1.18 ms, demonstrating substantial run-to-run variability. Do not infer a code improvement from this single comparison.
- Run 07 did not capture chunk meshing or editing samples, unlike Run 06's 31 mesh samples.

### Step 1 next actions

1. Continue dispatcher investigation with timestamped post/execute samples and correlation against WPF callback duration. Do not change thread priorities based on aggregate measurements alone.
2. Repeat the benchmark to determine whether Run 07's higher all-pass GPU time and frame P95 persist.
3. Repeat synthetic mesh tests under controlled conditions; the Run 06/07 spread is too large for a reliable regression claim.
4. Perform a short, repeatable block-place/break test to collect edit and chunk rebuild samples.
5. Capture normal gameplay after the world settles, without forced benchmark invalidation.

Do not disable greedy meshing, hidden-face culling, or ambient occlusion based on these results.

---

## Run 06 — 19 December 2026, 18:16:08 UTC

| Field | Value |
|---|---|
| App version | 1.5.67 |
| Operating system | Windows 11 build 22631 (reported as Microsoft Windows 10.0.22631) |
| CPU / GPU | Intel Core i5-1155G7, 8 logical processors / Intel Iris Xe Graphics |
| Graphics API | OpenGL |
| Viewport / refresh | 1266 × 742 / 60 Hz |
| World / render distance | 1,485 blocks, 71 populated chunks / 384 blocks |
| VSync / cap / render scale | On / 60 FPS / 100% |
| Test | Complete: 9 render tests, 8 CPU tests, 9 resource samples |

### Main results

| Measurement | Result |
|---|---:|
| Rolling renderer FPS / last callback interval | 51 / 8.00 ms |
| Current scene frame average / P95 | 4.1 / 6.3 ms |
| All-passes frame average / P95 | 4.0 / 9.1 ms |
| All-passes renderer CPU / GPU | 0.23 / 1.33 ms |
| Grid renderer CPU / GPU | 0.12 / 0.88 ms |
| WPF callback full-benchmark average / max / samples | 0.27 / 0.56 ms / 96 |
| Dispatcher queue wait full-benchmark average / max / samples | 60.14 / 484.22 ms / 38 |
| Dispatcher queue wait latest-window average / samples | 3.25 ms / 1 |
| Process CPU average / peak | 14.2% / 19.5% |
| System CPU average / peak | 15.8% / 20.2% |
| Working set peak / private bytes peak | 366.5 / 228.5 MB |
| Managed heap peak | 17.6 MB |
| Process GPU engine peak | 54% |
| Dedicated VRAM / shared GPU memory peak | Unavailable / 3.1 GB |
| System RAM load maximum | 40% |
| Audio active voices / maximum voices | 0 / 24 |
| Audio callback average / maximum | 0.028 / 2.418 ms |

### Isolated render stages

| Stage | Frames | CPU ms | GPU ms | Frame avg / P95 ms |
|---|---:|---:|---:|---:|
| Current scene | 499 | 0.24 | 1.55 | 4.1 / 6.3 |
| Sky | 250 | 0.05 | 0.15 | 3.0 / 6.4 |
| Void | 219 | 0.11 | 0.20 | 3.6 / 11.3 |
| Floor | 285 | 0.11 | 0.31 | 2.7 / 5.9 |
| Grid | 292 | 0.12 | 0.88 | 3.0 / 5.9 |
| Blocks/chunks | 277 | 0.18 | 0.31 | 2.7 / 6.0 |
| Particles | 343 | 0.04 | 0.11 | 2.1 / 4.7 |
| Editor overlays | 336 | 0.05 | 0.08 | 2.1 / 5.9 |
| All passes | 195 | 0.23 | 1.33 | 4.0 / 9.1 |

### Synthetic CPU tests

| Test | Average ms | Allocation | Vertices |
|---|---:|---:|---:|
| Current mesh settings | 4.97 | 869.5 KB | 5,940 |
| Greedy meshing off | 5.84 | 1.6 MB | 9,900 |
| Hidden-face culling off | 8.75 | 897.7 KB | 8,916 |
| Ambient occlusion off | 1.76 | 870.1 KB | 5,940 |
| Sunlight shading off | 3.74 | 869.5 KB | 5,940 |
| Grid detail 1 | 0.06 | 83.4 KB | 1,136 |
| Grid detail 2 | 0.12 | 165.9 KB | 2,268 |
| Grid detail 3 | 0.44 | 331.2 KB | 4,536 |

### Latest one-second workload window

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.07 ms | 29 |
| Camera update | 0.01 ms | 10 |
| Editing | 0.00 ms | 0 |
| Particle update | 0.00 ms | 0 |
| Chunk mesh build / queue wait | 0.32 / 0.00 ms | 31 / 31 |
| Chunk visibility / grid preparation | 0.02 / 0.00 ms | 3 / 0 |
| WPF callback | 0.27 ms | 96 |
| Dispatcher queue wait | 3.25 ms | 1 |
| Render snapshot preparation | 0.00 ms | 95 |

### Findings

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 | Dispatcher queue delays remain present but are substantially lower than Run 05. | Full benchmark average/max 60.14/484.22 ms across 38 samples, versus 185.65/976.07 ms across 45 samples in Run 05. | High that delays occurred; this is one run and does not establish their cause. |
| 2 | Long queue waits are not explained by time spent inside the WPF render callback. | WPF callback average/max 0.27/0.56 ms across 96 samples. | High for the measured callback duration; other dispatcher work and scheduling remain possible causes. |
| 3 | The latest one-second queue-wait sample is low. | 3.25 ms from one sample. | Low for sustained behavior because only one sample was collected. |
| 4 | Grid GPU time has fallen from Run 05. | 0.88 ms versus 2.42 ms; all-pass GPU time is 1.33 ms versus 2.32 ms. | Medium; driver timing and benchmark variation can affect GPU results. |
| 5 | Chunk meshing is now sampled, but editing remains unmeasured. | 31 mesh samples averaging 0.32 ms; edit samples 0. | High for this capture. |
| 6 | Synthetic mesh work remains materially slower than Run 04. | Current settings 4.97 ms versus 1.39 ms in Run 04; AO-off 1.76 ms versus 0.82 ms. | Low for a regression conclusion; repeat under controlled conditions. |

### Comparison with Run 05

- Viewport, refresh rate, populated chunk count, render distance, VSync, FPS cap and render scale match; the world has 62 more blocks in Run 06.
- Full-benchmark dispatcher average fell from 185.65 to 60.14 ms, and maximum fell from 976.07 to 484.22 ms. Sample counts were 45 and 38 respectively.
- WPF callback average rose from 0.18 to 0.27 ms, while remaining short; Run 06 also reports a 0.56 ms maximum.
- Grid GPU time fell from 2.42 to 0.88 ms; all-pass GPU time fell from 2.32 to 1.33 ms. Repeat before attributing this to a code change.
- Current-settings synthetic mesh time changed from 6.01 to 4.97 ms. This remains above Run 04's 1.39 ms and should be repeated under controlled conditions.
- Run 06 has 31 chunk mesh samples averaging 0.32 ms, compared with one sample in Run 05. Editing still has zero samples.
- The latest-window dispatcher value of 3.25 ms is based on one sample and should not be treated as a stable average.

### Step 1 next actions

1. Continue investigating dispatcher queue delays. The short WPF callback duration makes time inside the render callback an unlikely explanation for the measured long waits; instrument other dispatcher activity and correlate timestamps before changing priorities.
2. Repeat the benchmark to establish whether the lower queue-wait average persists.
3. Repeat the synthetic mesh test under controlled thermal and system conditions.
4. Perform a short, repeatable block-place/break test so edit and rebuild costs are measured.
5. Capture normal gameplay after the world settles, without forced benchmark invalidation.

Do not change dispatcher priorities or disable greedy meshing, hidden-face culling, or ambient occlusion based on these captures alone.

---

## Run 05 follow-up — 1.5.67 measurement update

- Added full-benchmark WPF callback average, maximum and sample count beside full-benchmark dispatcher queue-wait statistics.
- This allows the next capture to compare time spent inside render callbacks with time waiting for an Input-priority callback to execute.
- A short dispatcher wait paired with a long WPF callback maximum would support render-callback blocking; long dispatcher waits with short callback durations would point toward other dispatcher work or scheduling delays. These are diagnostic clues, not proof of a single cause.
- No thread priorities, rendering cadence, or world/editing behavior were changed.

## Run 05 — 19 December 2026, 18:08:33 UTC

| Field | Value |
|---|---|
| App version | 1.5.65 |
| Operating system | Windows 11 build 22631 (reported as Microsoft Windows 10.0.22631) |
| CPU / GPU | Intel Core i5-1155G7, 8 logical processors / Intel Iris Xe Graphics |
| Graphics API | OpenGL |
| Viewport / refresh | 1266 × 742 / 60 Hz |
| World / render distance | 1,423 blocks, 71 populated chunks / 384 blocks |
| VSync / cap / render scale | On / 60 FPS / 100% |
| Test | Complete: 9 render tests, 8 CPU tests, 10 resource samples |

### Main results

| Measurement | Result |
|---|---:|
| Rolling renderer FPS / last callback interval | 14 / 65.14 ms |
| Current scene frame average / P95 | 5.7 / 10.1 ms |
| All-passes frame average / P95 | 4.4 / 7.9 ms |
| Grid frame average / P95 | 4.8 / 8.2 ms |
| Block/chunk frame average / P95 | 3.4 / 7.9 ms |
| All-passes renderer CPU / GPU | 0.17 / 2.32 ms |
| Grid renderer CPU / GPU | 0.11 / 2.42 ms |
| WPF callback average / samples | 0.18 ms / 225 |
| Dispatcher queue wait, full benchmark avg / max / samples | 185.65 / 976.07 ms / 45 |
| Dispatcher queue wait, latest-window avg / samples | 389.58 ms / 2 |
| Process CPU average / peak | 6.2% / 9.0% |
| System CPU average / peak | 8.1% / 14.3% |
| Working set peak / private bytes peak | 352.8 / 215.1 MB |
| Managed heap peak | 13.0 MB |
| Process GPU engine peak | 71% |
| Dedicated VRAM / shared GPU memory peak | Unavailable / 5.5 GB |
| System RAM load maximum | 40% |
| Audio active voices / maximum voices | 0 / 24 |
| Audio callback average / maximum | 0.024 / 4.150 ms |

### Isolated render stages

| Stage | Frames | CPU ms | GPU ms | Frame avg / P95 ms |
|---|---:|---:|---:|---:|
| Current scene | 986 | 0.26 | 2.42 | 5.7 / 10.1 |
| Sky | 154 | 0.05 | 0.19 | 4.8 / 13.3 |
| Void | 285 | 0.11 | 0.51 | 3.6 / 8.6 |
| Floor | 225 | 0.10 | 0.37 | 3.4 / 8.8 |
| Grid | 205 | 0.11 | 2.42 | 4.8 / 8.2 |
| Blocks/chunks | 221 | 0.15 | 0.54 | 3.4 / 7.9 |
| Particles | 223 | 0.04 | 0.19 | 3.3 / 7.8 |
| Editor overlays | 237 | 0.05 | 0.22 | 3.2 / 8.5 |
| All passes | 546 | 0.17 | 2.32 | 4.4 / 7.9 |

### Synthetic CPU tests

| Test | Average ms | Allocation | Vertices |
|---|---:|---:|---:|
| Current mesh settings | 6.01 | 869.5 KB | 5,940 |
| Greedy meshing off | 6.24 | 1.6 MB | 9,900 |
| Hidden-face culling off | 6.64 | 898.6 KB | 8,916 |
| Ambient occlusion off | 1.56 | 869.8 KB | 5,940 |
| Sunlight shading off | 3.66 | 870.6 KB | 5,940 |
| Grid detail 1 | 0.10 | 83.4 KB | 1,136 |
| Grid detail 2 | 0.24 | 165.9 KB | 2,268 |
| Grid detail 3 | 0.53 | 331.2 KB | 4,536 |

### Latest one-second workload window

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.10 ms | 116 |
| Camera update | 0.01 ms | 113 |
| Editing / particles | 0.00 ms | 0 / 0 |
| Chunk mesh build / queue wait | 0.03 / 0.00 ms | 1 / 1 |
| Chunk visibility / grid preparation | 0.21 / 0.00 ms | 1 / 0 |
| WPF callback | 0.18 ms | 225 |
| Dispatcher queue wait | 389.58 ms | 2 |
| Render snapshot preparation | 0.00 ms | 224 |

### Findings

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 | Dispatcher queue delay is confirmed across the full benchmark, but its distribution still needs investigation. | 185.65 ms average, 976.07 ms maximum across 45 samples; latest window 389.58 ms across 2 samples. | High that long waits were sampled; the maximum may be an isolated event and does not establish a sustained freeze. |
| 2 | The grid GPU result is elevated in this capture. | Isolated grid GPU 2.42 ms, compared with 0.31 ms in Run 04. | Medium; stage timings are driver-dependent and the reported grid and current-scene GPU values match exactly. Validate with repeated captures before changing grid code. |
| 3 | All-pass rendering remains relatively inexpensive in the forced benchmark. | All-pass CPU/GPU 0.17/2.32 ms and frame average/P95 4.4/7.9 ms. | High for this benchmark only; it is not physical display scan-out. |
| 4 | Synthetic mesh timings rose substantially from Run 04. | Current settings 6.01 ms versus 1.39 ms; AO-off 1.56 ms versus 0.82 ms. | Low for a real regression conclusion; repeat the synthetic test under controlled thermal and system conditions. |
| 5 | AO and sunlight shading have measurable synthetic costs. | AO off: 1.56 ms vs 6.01 ms; sunlight off: 3.66 ms vs 6.01 ms. | Medium for this synthetic workload; actual chunk rebuilds remain uncharacterized. |
| 6 | Editing remains unmeasured; chunk mesh and visibility have only one sample each. | Edit samples 0; mesh and visibility samples 1 each. | High. |

### Comparison with Run 04

- Viewport, refresh rate, world block count, populated chunk count, render distance, VSync, FPS cap and render scale match.
- All-pass frame average/P95 changed from 4.1/6.0 ms to 4.4/7.9 ms; all-pass GPU changed from 2.01 to 2.32 ms. These small differences do not establish a regression.
- Grid GPU changed from 0.31 to 2.42 ms. This is worth repeating because it is a large isolated difference, but one run is insufficient to justify a code change.
- Current-settings synthetic mesh time changed from 1.39 to 6.01 ms. Synthetic timings are sensitive to run conditions; repeat before attributing this to a code or hardware regression.
- Run 05 is the first supplied capture showing full-benchmark dispatcher statistics: 45 samples, 185.65 ms average and 976.07 ms maximum. Run 04's 315.89 ms value was only a latest-window average from three samples, so it is not directly comparable.
- The compact rolling renderer FPS of 14 and last callback interval of 65.14 ms are point-in-time readings; benchmark frame averages use a separate capture window.
- The benchmark forces one viewport invalidation per WPF composition tick. Renderer submission intervals are not monitor scan-out measurements.
- Zero edit samples mean editing was not exercised or recorded, not that editing is cost-free. One chunk-mesh sample is not enough to characterize rebuild performance.

### Step 1 next actions

1. **Dispatcher tracing:** investigate why Input-priority callbacks can wait nearly one second. Add timestamped post/execute samples and correlate long waits with WPF callback activity before changing thread priorities.
2. **Repeat grid test:** rerun the same viewport and world at least twice; compare isolated grid GPU time and frame P95 before optimizing it.
3. **Controlled mesh repeat:** repeat the synthetic mesh benchmark after the system is idle and thermally settled.
4. **Editing test:** place and break a short row of blocks during the benchmark to populate edit and chunk rebuild counters.
5. **Normal gameplay capture:** record callback behavior after the world settles without forced benchmark invalidation.

Do not disable greedy meshing, hidden-face culling, or ambient occlusion based on one synthetic run. Do not change dispatcher priorities or renderer architecture until targeted tracing identifies the source of the delay.

## Run 04 — 19 December 2026, 18:01:39 UTC

| Field | Value |
|---|---|
| App version | 1.5.64 |
| Operating system | Windows 11 build 22631 (reported as Microsoft Windows 10.0.22631) |
| CPU / GPU | Intel Core i5-1155G7, 8 logical processors / Intel Iris Xe Graphics |
| Graphics API | OpenGL |
| Viewport / refresh | 1266 × 742 / 60 Hz |
| World / render distance | 1,423 blocks, 71 populated chunks / 384 blocks |
| VSync / cap / render scale | On / 60 FPS / 100% |
| Test | Complete: 9 render stages, 8 CPU tests, 9 resource samples |

### Main results

| Measurement | Result |
|---|---:|
| Rolling renderer FPS / last callback interval | 109 / 32.30 ms |
| Current scene frame average / P95 | 5.0 / 11.9 ms |
| All-passes frame average / P95 | 4.1 / 6.0 ms |
| Grid frame average / P95 | 3.5 / 7.2 ms |
| Block/chunk frame average / P95 | 3.5 / 6.8 ms |
| All-passes renderer CPU / GPU | 0.26 / 2.01 ms |
| Grid renderer CPU / GPU | 0.12 / 0.31 ms |
| WPF callback average / samples | 0.21 ms / 205 |
| Dispatcher queue wait / latest-window samples | 315.89 ms / 3 |
| Process CPU average / peak | 10.8% / 15.1% |
| System CPU average / peak | 15.4% / 27.0% |
| Working set peak / private bytes peak | 353.6 / 215.6 MB |
| Managed heap peak | 13.4 MB |
| Process GPU engine peak | 62% |
| Dedicated VRAM / shared GPU memory peak | Unavailable / 2.5 GB |
| System RAM load maximum | 45% |
| Audio active voices / maximum voices | 0 / 24 |
| Audio callback average / maximum | 0.025 / 3.223 ms |

### Isolated render stages

| Stage | Frames | CPU ms | GPU ms | Frame avg / P95 ms |
|---|---:|---:|---:|---:|
| Current scene | 242 | 0.23 | 1.74 | 5.0 / 11.9 |
| Sky | 215 | 0.05 | 0.16 | 3.4 / 7.2 |
| Void | 176 | 0.10 | 0.46 | 4.2 / 8.0 |
| Floor | 220 | 0.11 | 0.45 | 3.4 / 7.1 |
| Grid | 209 | 0.12 | 0.31 | 3.5 / 7.2 |
| Blocks/chunks | 213 | 0.22 | 0.29 | 3.5 / 6.8 |
| Particles | 214 | 0.05 | 0.11 | 3.5 / 7.2 |
| Editor overlays | 204 | 0.11 | 0.13 | 3.6 / 7.7 |
| All passes | 541 | 0.26 | 2.01 | 4.1 / 6.0 |

### Synthetic CPU tests

| Test | Average ms | Allocation | Vertices |
|---|---:|---:|---:|
| Current mesh settings | 1.39 | 869.5 KB | 5,940 |
| Greedy meshing off | 1.67 | 1.6 MB | 9,900 |
| Hidden-face culling off | 2.23 | 897.7 KB | 8,916 |
| Ambient occlusion off | 0.82 | 869.8 KB | 5,940 |
| Sunlight shading off | 0.90 | 869.5 KB | 5,940 |
| Grid detail 1 | 0.10 | 83.4 KB | 1,136 |
| Grid detail 2 | 0.21 | 165.9 KB | 2,268 |
| Grid detail 3 | 0.63 | 331.2 KB | 4,536 |

### Latest one-second workload window

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.07 ms | 110 |
| Camera update | 0.01 ms | 108 |
| Editing / particles | 0.00 ms | 0 / 0 |
| Chunk mesh build / queue wait | 0.00 ms | 0 / 0 |
| Chunk visibility / grid preparation | 0.00 ms | 0 / 0 |
| WPF callback | 0.21 ms | 205 |
| Dispatcher queue wait | 315.89 ms | 3 |
| Render snapshot preparation | 0.00 ms | 204 |

### Findings

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 | Rendering itself remains relatively inexpensive in this benchmark. | All-pass CPU/GPU 0.26/2.01 ms; all-pass frame average/P95 4.1/6.0 ms. | High for this forced-render benchmark, not normal monitor scan-out. |
| 2 | Dispatcher queue wait is still unusually high. | Latest one-second phase window averaged 315.89 ms over 3 Input-priority samples. | Medium that queue delay occurred; low about its frequency or duration across the full test because only one second is summarized and no maximum is shown. |
| 3 | Grid is no longer a large isolated GPU cost in this run. | Grid GPU time 0.31 ms, down from Run 03's 1.24 ms. | High for these isolated captures, but viewport sizes differ. |
| 4 | Ambient occlusion remains a synthetic mesh cost. | AO off reduced current-settings mesh time from 1.39 to 0.82 ms, about 41%. | Medium; actual world chunk rebuilds remain unmeasured. |
| 5 | Real editing and chunk costs remain unknown. | Edit, mesh build and chunk queue all reported zero samples. | High. |
| 6 | The header FPS is not physical display FPS. | 109 rolling renderer callbacks per second on a reported 60 Hz display, while the last callback interval was 32.30 ms. | High that the header is not a display scan-out measurement. |

### Comparison notes

- Run 04 used 1266 × 742, while Run 03 used 1536 × 793. Do not interpret their render-time differences as a controlled performance improvement or regression.
- Run 04 matches Run 01's reported viewport and refresh rate, but software/report versions and benchmark sampling methods differ.
- All-pass GPU time was 2.01 ms; grid GPU time was 0.31 ms. The grid does not currently appear to be the main renderer cost.
- The 109 rolling FPS value and 32.30 ms last callback interval describe different windows. Renderer callback counts are not actual display refresh or scan-out measurements.
- The 315.89 ms dispatcher queue-wait average is calculated from only three samples in the final one-second phase window. The report did not include their maximum or full-benchmark average.
- Working set peaked at 353.6 MB. Dedicated VRAM was unavailable on the integrated Intel GPU; shared GPU memory is not dedicated VRAM.

### Step 1 next actions

1. **1.5.65 — full-window queue statistics:** record dispatcher queue-wait average, maximum and sample count across the entire benchmark, not only its final one-second phase window.
2. **Verify queue delay:** rerun the same viewport and world; compare full-benchmark average and maximum. If the delay remains high, add targeted WPF dispatcher callback tracing before changing thread priorities.
3. **Editing test:** place and break a short row of blocks during a benchmark so editing, chunk mesh and queue measurements populate.
4. **Normal gameplay capture:** record renderer callback behavior after the world settles without the forced-composition benchmark.
5. **VSync comparison:** repeat with VSync off and FPS Unlimited, with all other settings unchanged.

Do not disable greedy meshing, hidden-face culling, or ambient occlusion globally based only on these synthetic tests. Do not change block placement or renderer architecture until the missing workloads are measured.

## Run 03 — 19 December 2026, 17:50:14 UTC

| Field | Value |
|---|---|
| App version | 1.5.63 |
| Operating system | Windows 11 build 22631 (reported as Microsoft Windows 10.0.22631) |
| CPU / GPU | Intel Core i5-1155G7, 8 logical processors / Intel Iris Xe Graphics |
| Graphics API | OpenGL |
| Viewport / refresh | 1536 × 793 / 60 Hz |
| World / render distance | 1,424 blocks, 71 populated chunks / 384 blocks |
| VSync / cap / render scale | On / 60 FPS / 100% |
| Test | Complete: 9 render stages, 8 CPU tests, 8 resource samples |

### Main results

| Measurement | Result |
|---|---:|
| Rolling FPS / last callback interval | 22 FPS / 8.33 ms |
| Current scene frame average / P95 | 5.3 / 9.2 ms |
| All-passes frame average / P95 | 3.9 / 6.4 ms |
| Grid frame average / P95 | 3.6 / 6.3 ms |
| Block/chunk frame average / P95 | 3.6 / 8.4 ms |
| All-passes renderer CPU / GPU | 0.20 / 1.77 ms |
| Grid renderer CPU / GPU | 0.10 / 1.24 ms |
| WPF callback average / samples | 0.22 ms / 108 |
| Dispatcher queue wait / samples | 171.78 ms / 1 |
| Process CPU average / peak | 7.7% / 9.0% |
| System CPU average / peak | 11.6% / 22.0% |
| Working set peak / private bytes peak | 360.2 / 221.8 MB |
| Managed heap peak | 12.6 MB |
| Process GPU engine peak | 70% |
| Dedicated VRAM / shared GPU memory peak | Unavailable / 4.4 GB |
| System RAM load maximum | 44% |
| Audio active voices / maximum voices | 0 / 24 |
| Audio callback average / maximum | 0.009 / 2.390 ms |

### Isolated render stages

| Stage | Frames | CPU ms | GPU ms | Frame avg / P95 ms |
|---|---:|---:|---:|---:|
| Current scene | 409 | 0.26 | 2.60 | 5.3 / 9.2 |
| Sky | 208 | 0.04 | 0.15 | 3.6 / 7.8 |
| Void | 197 | 0.09 | 0.36 | 3.6 / 7.1 |
| Floor | 215 | 0.10 | 0.41 | 3.5 / 7.3 |
| Grid | 234 | 0.10 | 1.24 | 3.6 / 6.3 |
| Blocks/chunks | 197 | 0.16 | 0.41 | 3.6 / 8.4 |
| Particles | 208 | 0.04 | 0.20 | 3.6 / 7.2 |
| Editor overlays | 207 | 0.09 | 0.22 | 3.6 / 8.4 |
| All passes | 209 | 0.20 | 1.77 | 3.9 / 6.4 |

### Synthetic CPU tests

| Test | Average ms | Allocation | Vertices |
|---|---:|---:|---:|
| Current mesh settings | 1.45 | 869.5 KB | 5,940 |
| Greedy meshing off | 2.26 | 1.6 MB | 9,900 |
| Hidden-face culling off | 2.01 | 897.7 KB | 8,916 |
| Ambient occlusion off | 0.85 | 869.5 KB | 5,940 |
| Sunlight shading off | 1.11 | 869.5 KB | 5,940 |
| Grid detail 1 | 0.05 | 83.4 KB | 1,136 |
| Grid detail 2 | 0.18 | 165.9 KB | 2,268 |
| Grid detail 3 | 0.18 | 331.2 KB | 4,536 |

### Latest one-second workload window

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.16 ms | 51 |
| Camera update | 0.01 ms | 51 |
| Editing / particles | 0.00 ms | 0 / 0 |
| Chunk mesh build / queue wait | 0.00 ms | 0 / 0 |
| Chunk visibility / grid preparation | 0.00 ms | 0 / 0 |
| WPF callback | 0.22 ms | 108 |
| Dispatcher queue wait | 171.78 ms | 1 |
| Render snapshot preparation | 0.00 ms | 107 |

### Findings

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 | Forced-benchmark frame intervals improved substantially over Run 02. | Same 1536 × 793 viewport, 60 Hz refresh, VSync on, 60 FPS cap, 100% scale, 1,424 blocks and 71 chunks. All-pass average/P95 fell from 8.3/18.3 ms to 3.9/6.4 ms. | High for this benchmark comparison; does not establish normal gameplay presentation rate. |
| 2 | Earlier grid and block frame-tail spikes did not recur in this capture. | Grid P95 6.3 ms vs 33.0 ms; block/chunk P95 8.4 ms vs 34.3 ms in Run 02. | High for the two benchmark captures; cause of Run 02 spikes remains unproven. |
| 3 | Grid remains the largest isolated GPU pass. | Grid GPU time 1.24 ms, compared with 1.77 ms for all passes. | Medium; isolated stage timings do not add exactly to the all-pass total. |
| 4 | Ambient occlusion still adds synthetic mesh cost. | AO off reduced the current-settings mesh test from 1.45 ms to 0.85 ms, about 41%. | Medium; this is synthetic data, not a real world chunk rebuild. |
| 5 | Dispatcher queue wait needs another measurement. | One sample measured 171.78 ms. The report stores the latest one-second phase window, while the current probe fires once per second. | Low for any conclusion about sustained UI delay; one sample cannot establish a typical queue wait. |
| 6 | Real edit and chunk-build costs remain unmeasured. | Edit, mesh-build, queue-wait and visibility samples were zero in this phase window. | High. |

### Comparison with Run 02

- The two captures match the reported viewport, 60 Hz display refresh, VSync/cap, render scale, world block count, populated chunk count and render distance.
- Current scene average/P95 improved from 10.2/17.8 ms to 5.3/9.2 ms.
- All-pass average/P95 improved from 8.3/18.3 ms to 3.9/6.4 ms.
- Grid average/P95 improved from 9.6/33.0 ms to 3.6/6.3 ms.
- Block/chunk average/P95 improved from 8.4/34.3 ms to 3.6/8.4 ms.
- All-pass GPU time decreased from 2.55 ms to 1.77 ms; grid GPU time decreased from 1.86 ms to 1.24 ms.
- These are benchmark callback intervals. The benchmark forces viewport invalidation on WPF composition ticks, so this is not a direct normal-gameplay or physical display scan-out comparison.
- The 22 FPS rolling header and 8.33 ms last callback describe different sampling windows; they should not be treated as the same measurement.
- The dispatcher queue-wait sample count is one because the probe and phase window both run on a one-second interval. Its 171.78 ms value is a single observation, not an average across the full benchmark.
- The latest phase window includes camera and simulation activity, but no edit, chunk mesh, or chunk queue samples. The report cannot distinguish an idle edit system from an edit workload that was not recorded in this phase window.
- Memory remains around 360 MB working set. GPU process-engine peak reached 70%; dedicated VRAM was unavailable and shared GPU memory peaked at 4.4 GB.

### Step 1 next actions

1. **1.5.64 — improve queue sampling:** probe every 250 ms while retaining a single-pending-callback guard, producing up to four queue-delay samples per one-second phase window. Correct the report footer to describe the actual queue-wait measurement.
2. **Verify dispatcher queue wait:** run the same test and inspect the new sample count and average. Treat a high single sample separately from a consistently high average.
3. **Normal gameplay capture:** collect FPS and callback intervals outside the forced-render benchmark after the world settles.
4. **VSync comparison:** repeat with VSync off and FPS Unlimited, changing no other setting.
5. **Editing test:** during a benchmark, place and break a short row of blocks so edit, mesh-build and queue measurements are populated.

Do not disable greedy meshing or hidden-face culling based on these results. Do not change block placement, world data, or renderer architecture yet.


## 1.5.63 — Dispatcher queue probe update

- Replaced the WPF DispatcherTimer probe with a one-second background timer that posts one Input-priority callback at a time.
- The recorded value is elapsed time from posting the callback to its execution. This is WPF dispatcher queue wait, not physical display delay or total operating-system scheduling delay.
- The single-pending-callback guard prevents a backed-up dispatcher from accumulating an unbounded queue of diagnostic callbacks.
- This change does not alter rendering cadence, world data, chunk loading, or editing behavior.
- **Verification pending:** capture a new report after installing 1.5.63. Confirm the dispatcher queue-delay sample count is nonzero and record average/maximum values.


This file is the running, human-readable log for Step 1. Add new runs newest-first.
Raw timestamped JSON baselines remain under `%LOCALAPPDATA%\\VoxelForge` on the test PC.

## Run 02 — 19 December 2026, 17:30:48 UTC

| Field | Value |
|---|---|
| Reported app version | 1.5.60 (hardcoded label defect; this capture contains the 1.5.61 refresh, P95 and Input-probe fields) |
| Build check for 1.5.61 | Windows Release build and EXE publish passed |
| OS / CPU / GPU | Windows 11 build 22631 / Intel i5-1155G7, 8 logical processors / Intel Iris Xe |
| Viewport / refresh | 1536 × 793 / 60 Hz |
| World / render distance | 1,424 blocks, 71 chunks / 384 blocks |
| VSync / cap / scale | On / 60 FPS / 100% |
| Test | Complete: 9 render stages, 8 CPU tests, 9 resource samples |

### Main results

| Measurement | Result |
|---|---:|
| Rolling FPS / last callback interval | 27 FPS / 8.02 ms |
| Current scene frame average / P95 | 10.2 / 17.8 ms |
| All-passes frame average / P95 | 8.3 / 18.3 ms |
| Grid frame average / P95 | 9.6 / 33.0 ms |
| Blocks frame average / P95 | 8.4 / 34.3 ms |
| All-passes renderer CPU / GPU | 0.22 / 2.55 ms |
| Grid renderer CPU / GPU | 0.13 / 1.86 ms |
| WPF callback average / samples | 0.24 ms / 10 |
| Dispatcher lateness / samples | No sample / 0 |
| Process CPU average / peak | 9.0% / 12.7% |
| System CPU average / peak | 11.7% / 15.6% |
| Working set peak / private bytes peak | 365.5 / 226.2 MB |
| Managed heap peak | 11.9 MB |
| Shared GPU memory peak / dedicated VRAM | 4.5 GB / unavailable |
| Audio active voices / max callback | 0 / 3.391 ms |

### Isolated render stages

| Stage | Frames | CPU ms | GPU ms | Frame avg / P95 ms |
|---|---:|---:|---:|---:|
| Current scene | 70 | 0.28 | 2.92 | 10.2 / 17.8 |
| Sky | 116 | 0.06 | 0.28 | 6.4 / 16.9 |
| Void | 110 | 0.12 | 0.65 | 6.8 / 17.4 |
| Floor | 146 | 0.12 | 0.47 | 5.1 / 14.9 |
| Grid | 84 | 0.13 | 1.86 | 9.6 / 33.0 |
| Blocks/chunks | 88 | 0.17 | 0.52 | 8.4 / 34.3 |
| Particles | 127 | 0.04 | 0.25 | 6.0 / 16.8 |
| Editor overlays | 117 | 0.04 | 0.25 | 6.3 / 16.7 |
| All passes | 108 | 0.22 | 2.55 | 8.3 / 18.3 |

### Synthetic CPU tests

| Test | Average ms | Allocation | Vertices |
|---|---:|---:|---:|
| Current mesh settings | 4.50 | 869.5 KB | 5,940 |
| Greedy meshing off | 6.98 | 1.6 MB | 9,900 |
| Hidden-face culling off | 8.53 | 897.7 KB | 8,916 |
| Ambient occlusion off | 1.99 | 870.7 KB | 5,940 |
| Sunlight shading off | 4.70 | 870.6 KB | 5,940 |
| Grid detail 1 | 0.05 | 83.4 KB | 1,136 |
| Grid detail 2 | 0.11 | 165.9 KB | 2,268 |
| Grid detail 3 | 0.47 | 331.2 KB | 4,536 |

### Live workload samples

| Workload | Average | Samples |
|---|---:|---:|
| Simulation | 0.19 ms | 7 |
| Camera update | 0.01 ms | 4 |
| Editing / particles | 0.00 ms | 0 / 0 |
| Chunk mesh / queue / visibility | 0.00 ms | 0 / 0 / 0 |
| Grid preparation | 0.00 ms | 0 |
| WPF callback | 0.24 ms | 10 |
| Dispatcher lateness | Not measured | 0 |

### Findings

| Priority | Finding | Evidence | Confidence |
|---|---|---|---|
| 1 | Frame-interval spikes need investigation. | Grid P95 33.0 ms; block P95 34.3 ms; all-pass CPU/GPU 0.22/2.55 ms. | Medium; benchmark forces composition-driven rendering and does not measure monitor scan-out. |
| 2 | Dispatcher timing is inconclusive. | Input-priority probe collected zero samples. Zero means missing data, not zero delay. | High. |
| 3 | AO is a repeatable synthetic mesh cost. | AO off: 4.50 to 1.99 ms (about 56% lower); Run 01 showed the same direction. | Medium; actual world rebuilds are unmeasured. |
| 4 | Grid deserves a controlled follow-up. | Grid GPU 1.86 ms and P95 33.0 ms. | Medium-low; isolated stages do not prove grid causes the frame-tail spike. |
| 5 | Preserve greedy meshing and face culling. | Disabling either increases synthetic mesh time and vertex count. | High for this synthetic test. |
| 6 | Real editing and streaming costs remain unknown. | Edit, chunk build and queue samples are zero. | High. |

### Comparison with Run 01

- Both captures used VSync on and a 60 FPS cap, but viewport sizes differed: 1266 × 742 vs 1536 × 793. They are not a strict controlled comparison.
- Current-mesh synthetic time changed from 4.99 to 4.50 ms; AO-off changed from 1.72 to 1.99 ms. AO remains more expensive when enabled in both runs.
- All-pass GPU changed from 1.65 to 2.55 ms; grid GPU changed from 0.97 to 1.86 ms. Profile grid further, but do not rewrite it yet.
- Rolling FPS and last callback interval describe different time windows. The 27 FPS and 8.02 ms values are not contradictory measurements of the same interval.
- Dispatcher sample count is zero, so this run cannot confirm or exclude dispatcher stalls.
- Working set remains similar at about 360–366 MB. Intel Iris Xe is integrated graphics; unavailable dedicated VRAM is not a fault by itself. Shared GPU memory is driver-reported system memory usage, not dedicated VRAM.
- GitHub Actions passed the 1.5.61 Windows Release build and EXE publish.

### Step 1 next actions

1. **1.5.62 — reporting fix:** read the version from assembly metadata; label rolling FPS separately from the last renderer callback interval.
2. **Next capture:** use the same scene and viewport, run the diagnostic test, and check that the 1.5.63 dispatcher queue-delay sample count is populated.
3. **Ordinary gameplay comparison:** record FPS and last callback interval outside the forced-render benchmark after the world settles.
4. **VSync comparison:** repeat with VSync off and FPS Unlimited, changing no other setting.
5. **Frame-tail tracing:** if P95 spikes persist, time WPF queue wait, GLWpfControl callback start/end, and presentation separately before modifying scheduling.
6. **Editing test:** perform a short repeatable place/break sequence so edit, chunk mesh and queue-wait timings are captured.

Do not globally disable AO, greedy meshing, or face culling based only on synthetic tests. Do not change block placement or world architecture yet.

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
