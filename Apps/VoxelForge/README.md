# VoxelForge

**Version:** 1.5.83  
**For:** Windows  
**Built with:** C#, .NET 10, WPF, and OpenGL

## 1. Build and run

1. Install the **.NET 10 SDK** for Windows.
2. Download or clone this repository.
3. Open the `Apps/VoxelForge` folder.
4. Double-click `Build-EXE.bat`.
5. When it finishes, VoxelForge starts automatically.

The app is saved here:

`Apps/VoxelForge/artifacts/VoxelForge-EXE/VoxelForge.exe`

Keep the local `bin` and `obj` folders. They help later builds run faster.

## 2. Minimum target: 32-bit Windows and 1 GB RAM

VoxelForge now publishes as a 32-bit x86 application (`win-x86`) so it can run on compatible 32-bit Windows installations and on 64-bit Windows. The runtime uses a 448 MiB managed-heap pressure threshold with memory-conserving garbage collection, a 288 MiB estimated GPU budget, at most two mesh workers, and adaptive chunk-loading limits. It checks available physical RAM as well as private process memory and estimated GPU allocations. Render distance and render resolution are reduced automatically when memory pressure rises; multisample anti-aliasing is disabled for this low-memory target.

The 1 GB figure is the minimum system-memory target, not a guarantee of smooth performance on every 1 GB PC. OpenGL driver memory and other Windows applications also use RAM. .NET 10 does not support Windows 7 or Windows 8.1; verify that the installed Windows edition is listed as supported by .NET 10 before building or running.

## 3. Chunk visibility and culling

The renderer's chunk candidate list is bounded to populated chunks around the camera and is rebuilt only when the world manifest, camera chunk, or render distance changes. Per-frame rendering skips chunks without a resident GPU mesh before running precise distance and frustum tests. The Performance report exposes candidate, resident, distance-rejected, frustum-rejected, and draw-submission counts. Block-face culling and greedy meshing remain mesh-build operations; OpenGL backface culling remains GPU-side.

## 4. Indexed chunk rendering

Each 16×16×16 render chunk now uploads one combined vertex buffer and one 32-bit index buffer. The existing greedy mesher and hidden-face culling still build exposed quads; the worker converts each six-vertex quad into four unique vertices plus six indices before GPU upload. UVs, normals, ambient occlusion, and sunlight values remain attached to their original corners. The Performance report includes resident mesh, vertex, index, and buffer-capacity counts.

## 5. Runtime Data Storage — 5 Steps

1. [x] **RLE storage core:** Added compact voxel runs to `Core/World/RleVoxelStorage.cs`, using 32×256×32 storage sections.
2. [x] **Connect world storage:** The world now uses an RLE-backed dictionary.
3. [x] **Update editing and saves:** Multi-block edits use grouped RLE writes. Undo/redo uses compact RLE snapshots. Project and structure loading uses batch writes, and manual project saves use a temporary file before replacing the old save.
4. [x] **Optimize vertical work:** Fill and Clear use direct vertical RLE spans. Surface transitions are read from run boundaries, and each X/Z column can cache its height and biome ID across vertical sections.
5. [ ] **Test and switch over:** RLE is connected to world storage and undo snapshots. Added deterministic regression tests and memory benchmarks; run the standalone tests and in-app Performance benchmark on Windows to complete validation.

Note: Biome IDs can be cached when supplied by a world-generation system. VoxelForge does not currently generate biomes.

## 6. Run storage and mesh tests

Run the standalone RLE tests with the .NET 10 SDK:

`dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release`

This test project compiles the same `RleVoxelStorage.cs` and `IndexedChunkMesh.cs` and `ChunkVisibilityCandidateFilter.cs` sources used by VoxelForge and requires no WPF or NuGet packages. It checks randomized RLE writes, batch edits, vertical spans, negative coordinates, section boundaries, height caching, transitions, cloning, clearing, indexed triangle equivalence, empty meshes, incomplete quads, and index values beyond the 16-bit range, and that the camera-radius candidate filter never omits chunks within the render-distance boundary. The VoxelForge Performance benchmark also checks the RLE dictionary adapter and measures the live editor, rendering, process memory, and audio. Run that benchmark on the target PC before comparing performance.

## 7. Where to make changes

- `UI` — windows, menus, and controls.
- `Features` — world, camera, blocks, tools, audio, and rendering.
- `Core` — shared engine systems.
- `Diagnostics` — tests and performance reports.

## 8. Update steps

1. Find the file for the feature.
2. Change one system at a time.
3. Run `Build-EXE.bat`.
4. Fix all build errors.
5. Open the app and test the change before starting another update.

## 9. Top fixes to work on

1. **Movement stutter** — make mouse turning and camera movement smooth.
2. **Chunk loading** — stop chunk loading and unloading from causing pauses.
3. **Chunk fades** — keep edge fades smooth without extra rendering work.
4. **Block editing** — make placing, breaking, and undo fast, with no flicker.
5. **Audio delay** — reduce sound lag and late playback.
6. **Runtime data storage** — run the RLE tests and compare benchmark results on the target PC.

## 10. Important rule

Make small, focused changes. Keep working features intact. Build and test after each change.
