# VoxelForge audio asset setup

The audio runtime can read the original WAV effects and six music stems from one embedded archive.

1. Download the supplied `VoxelForge_AudioAssets_ReadyToExtract.zip` package.
2. Copy the ZIP file itself into `Apps/VoxelForge/Assets/`.
3. Rename it to `VoxelForge_AudioAssets.zip`.
4. Build using `Apps/VoxelForge/Build-EXE.bat`.

Do not extract this archive for the new loader. It reads the WAV files from the ZIP and embeds the ZIP in the executable. The project intentionally keeps the archive optional so CI and source-only builds can still compile; when the archive is absent, startup diagnostics show that audio assets are incomplete rather than pretending audio is available.

The archive must contain:
- `Apps/VoxelForge/Assets/SFX/*.wav` (76 effects)
- `Apps/VoxelForge/Assets/Music/*.wav` (six stems)
