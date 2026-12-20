# VoxelForge

**Version:** 1.5.79  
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

## 2. Runtime Data Storage — 5 Steps

1. [x] **RLE storage core:** Added compact voxel runs to `Core/World/RleVoxelStorage.cs`, using 32×256×32 storage sections.
2. [x] **Connect world storage:** The world now uses an RLE-backed dictionary.
3. [x] **Update editing and saves:** Multi-block edits use grouped RLE writes. Undo/redo uses compact RLE snapshots. Project and structure loading uses batch writes, and manual project saves use a temporary file before replacing the old save.
4. [x] **Optimize vertical work:** Fill and Clear use direct vertical RLE spans. Surface transitions are read from run boundaries, and each X/Z column can cache its height and biome ID across vertical sections.
5. [x] **Test and switch over:** The world and undo snapshots use RLE-backed storage. Added deterministic storage regression tests, adapter/snapshot checks, and vertical-fill memory benchmarks. The in-app benchmark continues to measure live edits, rendering, RAM, and audio.

Note: Biome IDs can be cached when supplied by a world-generation system. VoxelForge does not currently generate biomes.

## 3. Run storage tests

Run the standalone RLE tests with the .NET 10 SDK:

`dotnet run --project Apps/VoxelForge/Tests/RleStorage.Tests.csproj -c Release`

This test project compiles the same `RleVoxelStorage.cs` source used by VoxelForge and requires no WPF or NuGet packages. It checks randomized writes, batch edits, vertical spans, negative coordinates, section boundaries, height caching, transitions, cloning, and clearing. The VoxelForge Performance benchmark also checks the RLE dictionary adapter and measures the live editor, rendering, process memory, and audio. Run that benchmark on the target PC before comparing performance.

## 4. Where to make changes

- `UI` — windows, menus, and controls.
- `Features` — world, camera, blocks, tools, audio, and rendering.
- `Core` — shared engine systems.
- `Diagnostics` — tests and performance reports.

## 5. Update steps

1. Find the file for the feature.
2. Change one system at a time.
3. Run `Build-EXE.bat`.
4. Fix all build errors.
5. Open the app and test the change before starting another update.

## 6. Top fixes to work on

1. **Movement stutter** — make mouse turning and camera movement smooth.
2. **Chunk loading** — stop chunk loading and unloading from causing pauses.
3. **Chunk fades** — keep edge fades smooth without extra rendering work.
4. **Block editing** — make placing, breaking, and undo fast, with no flicker.
5. **Audio delay** — reduce sound lag and late playback.
6. **Runtime data storage** — run the RLE tests and compare benchmark results on the target PC.

## 7. Important rule

Make small, focused changes. Keep working features intact. Build and test after each change.
