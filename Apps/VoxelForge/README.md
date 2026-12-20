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

## 2. Where to make changes

- `UI` — windows, menus, and controls.
- `Features` — world, camera, blocks, tools, audio, and rendering.
- `Core` — shared engine systems.
- `Diagnostics` — tests and performance reports.

## 3. Update steps

1. Find the file for the feature.
2. Change one system at a time.
3. Run `Build-EXE.bat`.
4. Fix all build errors.
5. Open the app and test the change before starting another update.

## 4. Top fixes to work on

1. **Movement stutter** — make mouse turning and camera movement smooth.
2. **Chunk loading** — stop chunk loading and unloading from causing pauses.
3. **Chunk fades** — keep edge fades smooth without extra rendering work.
4. **Block editing** — make placing, breaking, and undo fast, with no flicker.
5. **Audio delay** — reduce sound lag and late playback.

## 5. Important rule

Make small, focused changes. Keep working features intact. Build and test after each change.
