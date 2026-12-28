# VoxelForge audio asset setup

1. Copy `VoxelForge_AudioAssets.zip` into `Apps/VoxelForge/Assets/`. Do not extract it.
2. Build using `Apps/VoxelForge/Build-EXE.bat`.

The archive holds:
- `Apps/VoxelForge/Assets/SFX/`: `ui_click`, `ui_scroll`, `place`, `break`
- `Apps/VoxelForge/Assets/Music/{calm,flow,drive}/`: six stems each (80, 96, 112 BPM)

To change the score, edit `Tools/Music/compose_music.py` and run it from `Apps/VoxelForge`.
