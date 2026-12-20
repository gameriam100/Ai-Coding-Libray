# VoxelForge

**Version:** 1.5.74  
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

## 2. Runtime Data Storage

- [ ] **Run-Length Encoding (RLE):** Store runtime chunk data as `(voxel_type, run_length)` pairs to reduce RAM use, improve cache efficiency, and write data directly to disk or network without extra compression.
- [ ] **Tall chunk columns (32x256x32):** Reduce chunk-scanner overhead and reuse cached 2D heightmap and biome values across the full column.
- [ ] **Fast Y-writes and surface detection:** Store large solid or air spans as single RLE entries. Detect block transitions for spawns and caves without scanning every block.

## 3. Where to make changes

- `UI` — windows, menus, and controls.
- `Features` — world, camera, blocks, tools, audio, and rendering.
- `Core` — shared engine systems.
- `Diagnostics` — tests and performance reports.

## 4. Update steps

1. Find the file for the feature.
2. Change one system at a time.
3. Run `Build-EXE.bat`.
4. Fix all build errors.
5. Open the app and test the change before starting another update.

## 5. Top fixes to work on

1. **Movement stutter** — make mouse turning and camera movement smooth.
2. **Chunk loading** — stop chunk loading and unloading from causing pauses.
3. **Chunk fades** — keep edge fades smooth without extra rendering work.
4. **Block editing** — make placing, breaking, and undo fast, with no flicker.
5. **Audio delay** — reduce sound lag and late playback.
6. **Runtime data storage** — implement RLE, tall chunk columns, and fast Y-writes.

## 6. Important rule

Make small, focused changes. Keep working features intact. Build and test after each change.
