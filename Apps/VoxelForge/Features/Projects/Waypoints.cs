using Microsoft.Win32;
using System.Diagnostics;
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
    private void SaveWaypoint_Click(object sender, RoutedEventArgs e)
    {
        string name = string.IsNullOrWhiteSpace(WaypointNameBox.Text) ? $"View {_waypoints.Count + 1}" : WaypointNameBox.Text.Trim();
        var current = _isInteractive ? _cameraEye : GetOrbitCameraPosition();
        _waypoints.Add(new WaypointRecord { Name = name, X = current.X, Y = current.Y, Z = current.Z, Yaw = _yaw, Pitch = _pitch, Distance = _distance });
        PersistWaypoints();
        ShowStatus("Saved");
    }

    private Point3D GetOrbitCameraPosition()
    {
        double cp = Math.Cos(_pitch);
        return new Point3D(_focus.X + _distance * Math.Sin(_yaw) * cp, _focus.Y + _distance * Math.Sin(_pitch), _focus.Z + _distance * Math.Cos(_yaw) * cp);
    }

    private void GoWaypoint_Click(object sender, RoutedEventArgs e)
    {
        if (WaypointsListBox.SelectedItem is not WaypointRecord waypoint) return;
        _cameraEye = new Point3D(waypoint.X, waypoint.Y, waypoint.Z);
        ClampCameraToWorld();
        _hasInteractiveCameraPose = true;
        _yaw = waypoint.Yaw;
        _pitch = Math.Clamp(waypoint.Pitch, -1.48, 1.48);
        _distance = Math.Clamp(waypoint.Distance, 3.5, 500);
        if (!_isInteractive)
        {
            double cp = Math.Cos(_pitch);
            _focus = new Point3D(
                waypoint.X - _distance * Math.Sin(_yaw) * cp,
                waypoint.Y - _distance * Math.Sin(_pitch),
                waypoint.Z - _distance * Math.Cos(_yaw) * cp);
        }
        UpdateCamera();
        ShowStatus(waypoint.Name);
    }

    private void GoHome_Click(object sender, RoutedEventArgs e) => ResetCamera();

    private void DeleteWaypoint_Click(object sender, RoutedEventArgs e)
    {
        if (WaypointsListBox.SelectedItem is not WaypointRecord waypoint) return;
        if (!TouchDialog.Confirm(this, UiScale, $"Delete {waypoint.Name}?")) return;
        _waypoints.Remove(waypoint); PersistWaypoints();
    }

    private async Task LoadWaypointsAsync()
    {
        List<WaypointRecord> records = await Task.Run(() =>
        {
            var loaded = new List<WaypointRecord>();
            try
            {
                if (!File.Exists(WaypointsPath)) return loaded;
                var saved = JsonSerializer.Deserialize<List<WaypointRecord>>(File.ReadAllText(WaypointsPath), JsonOptions);
                if (saved is null) return loaded;
                foreach (WaypointRecord? item in saved.Take(100))
                {
                    if (item is null || !double.IsFinite(item.X) || !double.IsFinite(item.Y) || !double.IsFinite(item.Z)) continue;
                    item.Name = string.IsNullOrWhiteSpace(item.Name) ? "Waypoint" : item.Name.Trim();
                    item.X = Math.Clamp(item.X, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
                    item.Y = Math.Clamp(item.Y, 0, WorldHeight + 10);
                    item.Z = Math.Clamp(item.Z, -MaxHorizontalBlockCoordinate, MaxHorizontalBlockCoordinate);
                    item.Yaw = double.IsFinite(item.Yaw) ? item.Yaw : 0.78;
                    item.Pitch = double.IsFinite(item.Pitch) ? Math.Clamp(item.Pitch, -1.48, 1.48) : 0.48;
                    item.Distance = double.IsFinite(item.Distance) ? Math.Clamp(item.Distance, 3.5, 500) : 25;
                    loaded.Add(item);
                }
            }
            catch { loaded.Clear(); }
            return loaded;
        });

        if (_renderShutdown.IsCancellationRequested) return;
        _waypoints.Clear();
        foreach (WaypointRecord waypoint in records) _waypoints.Add(waypoint);
    }

    private void PersistWaypoints()
    {
        if (_exitPersistenceDisabled) return;
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(WaypointsPath, JsonSerializer.Serialize(_waypoints, JsonOptions));
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Viewpoints: {ex}"); ShowStatus("Save failed"); }
    }

}
