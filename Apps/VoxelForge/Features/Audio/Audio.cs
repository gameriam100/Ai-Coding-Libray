using Microsoft.Win32;
using System.IO;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Interop;
using System.Windows.Threading;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void InitializePositionalAudio()
    {
        if (Interlocked.Exchange(ref _audioInitializationStarted, 1) != 0) return;
        _ = Task.Run(() =>
        {
            PositionalAudioEngine? audio = null;
            Exception? error = null;
            try { audio = new PositionalAudioEngine(); }
            catch (Exception ex) { error = ex; }

            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_renderShutdown.IsCancellationRequested || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                    {
                        audio?.Dispose();
                        return;
                    }

                    _positionalAudio = audio;
                    if (audio is not null)
                    {
                        audio.SetMasterVolume((float)_effectsVolume);
                        if (SoundBank.ClipCount != 76 || MusicDirector.LoadedStemCount != 6)
                        {
                            string warning = $"Audio incomplete: {SoundBank.ClipCount}/76 effects, {MusicDirector.LoadedStemCount}/6 music stems.";
                            System.Diagnostics.Trace.WriteLine(warning);
                            ShowStatus("Audio assets incomplete");
                        }
                        else
                        {
                            System.Diagnostics.Trace.WriteLine("VoxelForge audio initialized: 76 effects and 6 music stems loaded.");
                            ShowStatus("Audio ready");
                        }
                    }
                    else if (error is not null)
                    {
                        System.Diagnostics.Trace.WriteLine($"Audio unavailable: {error}");
                        ShowStatus("No sound output");
                    }
                }));
            }
            catch (InvalidOperationException)
            {
                audio?.Dispose();
            }
        });
    }

    private void EmitEditFeedback(
        IReadOnlyCollection<Cell> cells,
        bool placing,
        BlockDefinition? brokenBlock = null,
        IReadOnlyDictionary<Cell, BlockDefinition>? brokenBlocks = null)
    {
        if (cells.Count == 0) return;

        // Music reacts to building independently of whether the player has effects muted.
        _positionalAudio?.AddBuildActivity(cells.Count, placing);

        int particleLimit = Math.Min(16, cells.Count);
        int particleStride = Math.Max(1, (int)Math.Ceiling(cells.Count / (double)particleLimit));
        int index = 0;
        bool soundPlayed = false;

        foreach (Cell cell in cells)
        {
            BlockDefinition? block = null;
            if (placing)
                block = PlacementBlock;
            else if (brokenBlocks is not null && brokenBlocks.TryGetValue(cell, out var mappedBlock))
                block = mappedBlock;
            else if (brokenBlock is not null)
                block = brokenBlock;

            if (block is not null)
            {
                Point3D position = new(cell.X + 0.5, cell.Y + 0.5, cell.Z + 0.5);
                if (!soundPlayed)
                {
                    PlayPositionalBlockSound(block, placing, position);
                    soundPlayed = true;
                }
                if (index % particleStride == 0)
                    SpawnParticleBurst(cell, block, breaking: !placing);
            }
            index++;
        }
    }

    private void PlayPositionalBlockSound(BlockDefinition block, bool placing, Point3D worldPosition)
    {
        if (placing ? !_placeSounds : !_breakSounds) return;
        PositionalAudioEngine? audio = _positionalAudio;
        if (audio is null) return;

        Point3D listener = GetBuildPriorityCameraPosition();
        Vector3D toSound = worldPosition - listener;
        double distanceSquared = toSound.LengthSquared;
        if (!double.IsFinite(distanceSquared) || distanceSquared > MaximumSoundDistance * MaximumSoundDistance)
            return;

        double distance = Math.Sqrt(Math.Max(0, distanceSquared));
        Vector3D forward = CurrentCamera is ProjectionCamera camera
            ? camera.LookDirection
            : new Vector3D(0, 0, -1);
        Vector3D up = CurrentCamera is ProjectionCamera viewCamera
            ? viewCamera.UpDirection
            : new Vector3D(0, 1, 0);
        if (forward.LengthSquared < 1e-10) forward = new Vector3D(0, 0, -1);
        if (up.LengthSquared < 1e-10) up = new Vector3D(0, 1, 0);
        forward.Normalize();
        up.Normalize();
        Vector3D right = Vector3D.CrossProduct(forward, up);
        if (right.LengthSquared < 1e-10) right = new Vector3D(1, 0, 0);
        else right.Normalize();

        float pan = distance > 1e-6
            ? (float)Math.Clamp(Vector3D.DotProduct(toSound, right) / distance, -1.0, 1.0)
            : 0f;
        BlockSoundProfile profile = block.Category.ToLowerInvariant() switch
        {
            "wool" => BlockSoundProfile.Wool,
            "concrete" => BlockSoundProfile.Concrete,
            _ when block.Id.Contains("snow", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Snow,
            _ when block.Id.Contains("glass", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Glass,
            _ when block.Id.Contains("wood", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("plank", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Wood,
            _ when block.Id.Contains("metal", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("iron", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Metal,
            _ when block.Id.Contains("marble", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("slate", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Stone,
            _ when block.Id.Contains("grass", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("dirt", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Grass,
            _ when block.Id.Contains("stone", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("ore", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("andesite", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("diorite", StringComparison.OrdinalIgnoreCase) ||
                   block.Id.Contains("granite", StringComparison.OrdinalIgnoreCase) => BlockSoundProfile.Stone,
            _ => BlockSoundProfile.Earth
        };

        audio.Play(profile, placing, (float)distance, pan);
    }

}
