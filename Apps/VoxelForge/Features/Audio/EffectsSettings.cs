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
    private void Effects_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _placeSounds = PlaceSoundsBox.IsChecked == true;
        _breakSounds = BreakSoundsBox.IsChecked == true;
        _particlesEnabled = ParticlesBox.IsChecked == true;
        if (!_particlesEnabled)
        {
            _particles.Clear();
            _particlePool.Clear();
            _particleTimer.Stop();
            _renderBackend.SetParticles(Array.Empty<ParticleInstance>());
            RequestViewportRender();
        }
        SaveUserSettings();
    }
    private void EffectsVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents) return;
        _effectsVolume = EffectsVolumeSlider.Value / 100.0;
        EffectsVolumeValue.Text = $"{Math.Round(_effectsVolume * 100):0}%";
        _positionalAudio?.SetMasterVolume((float)_effectsVolume);
        SaveUserSettings();
    }

}
