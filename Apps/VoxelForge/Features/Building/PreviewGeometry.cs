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
    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Above this many lines and faces the triangles are built once: building them again for
    /// every camera move would stall, and the width cap still holds.
    /// </summary>
    private const int LargePreview = 6000;

    /// <summary><paramref name="built"/> are triangles already made for <paramref name="builtFor"/>.</summary>
    private void SetPreviewGeometry(PreviewEdge[] edges, PreviewQuad[]? faces = null,
        float[]? built = null, PreviewView builtFor = default)
    {
        _previewEdges = edges;
        _previewFaces = faces ?? [];
        _previewSourceChanged = built is null;
        if (built is not null)
        {
            _previewBuilt = built;
            _previewBuiltView = builtFor;
            _previewBuiltAim = null;
        }
        if (edges.Length == 0 && _previewFaces.Length == 0)
        {
            _previewCells.Clear();
            _previewMicroCells.Clear();
        }
        PublishPreviewGeometry();
    }

    /// <summary>Builds the triangles for the current camera: bar widths depend on it.</summary>
    private void PublishPreviewGeometry()
    {
        PreviewView view = CurrentPreviewView();
        bool large = _previewEdges.Length + _previewFaces.Length > LargePreview;
        if (_previewSourceChanged || !large && (view != _previewBuiltView || _previewAim != _previewBuiltAim))
        {
            _previewSourceChanged = false;
            _previewBuiltView = view;
            _previewBuiltAim = _previewAim;
            PreviewEdge[] edges = _previewEdges;
            if (_previewAim is AimFace aim)
            {
                double halfWidth = view.UnitsPerPixel * Math.Max(1.0, RendererViewportWidthDip) / 2;
                double halfHeight = halfWidth * RendererViewportHeightDip / Math.Max(1.0, RendererViewportWidthDip);
                PreviewEdge[] frame = PreviewMesh.CloseFaceFrame(view, halfWidth, halfHeight,
                    aim.Cell, aim.Axis, aim.Sign, aim.X, aim.Y, aim.Z, PreviewLineColor(PreviewValidColor));
                if (frame.Length > 0) edges = [.. edges, .. frame];
            }
            _previewBuilt = edges.Length == 0 && _previewFaces.Length == 0
                ? Array.Empty<float>() : PreviewMesh.Build(edges, _previewFaces, view);
        }
        // Nothing is drawn right at the eye; the player can walk up to a preview.
        float[] vertices = _isInteractive && _previewBuilt.Length > 0
            ? PreviewNearFilter.Apply(_previewBuilt, _cameraEye.X, _cameraEye.Y, _cameraEye.Z, PreviewEyeClearance)
            : _previewBuilt;
        // Preview meshes are rebuilt only when the actual vertex geometry changes.
        // This avoids re-uploading identical overlay buffers after unrelated edits.
        if (vertices.AsSpan().SequenceEqual(_lastPreviewGeometryVertices))
            return;

        _lastPreviewGeometryVertices = vertices;
        bool hasGeometry = vertices.Length > 0;
        if (!hasGeometry && !_previewGeometryActive)
            return;

        _previewGeometryActive = hasGeometry;
        _renderBackend.SetPreviewSurfaces(WithPlacementOutline(vertices));
        RequestViewportRender();
    }

    private PreviewView CurrentPreviewView()
    {
        double width = Math.Max(1.0, RendererViewportWidthDip);
        if (CurrentCamera is PerspectiveCamera perspective)
        {
            Vector3D forward = perspective.LookDirection;
            forward.Normalize();
            Point3D eye = perspective.Position;
            return new PreviewView(eye.X, eye.Y, eye.Z, forward.X, forward.Y, forward.Z,
                2.0 * Math.Tan(perspective.FieldOfView * Math.PI / 360.0) / width);
        }
        if (CurrentCamera is OrthographicCamera orthographic)
        {
            Vector3D forward = orthographic.LookDirection;
            forward.Normalize();
            Point3D eye = orthographic.Position;
            return new PreviewView(eye.X, eye.Y, eye.Z, forward.X, forward.Y, forward.Z, orthographic.Width / width, Parallel: true);
        }
        return new PreviewView(0, 0, 0, 0, 0, -1, 0.001);
    }

    private static PreviewColor PreviewLineColor(Color color) =>
        new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

    private void ClearPreviewGeometry()
    {
        _lastPreviewSignature = null;
        _previewAim = null;
        SetPreviewGeometry([]);
    }

    private void ModeLabelText(bool valid)
    {
        // The validity state is shown through the preview color; keep the coordinate pill minimal.
    }

    private bool InBounds(Cell cell) => _isBuildingCustomBlock
        ? cell.X >= 0 && cell.X < 16 && cell.Y >= 0 && cell.Y < 16 && cell.Z >= 0 && cell.Z < 16
        : Math.Abs((long)cell.X) <= MaxHorizontalBlockCoordinate &&
          cell.Y >= 0 && cell.Y < WorldHeight &&
          Math.Abs((long)cell.Z) <= MaxHorizontalBlockCoordinate;

    private bool IsPlayerIntersectingMicroCell(MicroCell cell) =>
        PlayerBody() is PlayerVolume body && body.TouchesMicro(cell.X, cell.Y, cell.Z);

    private bool IsPlayerIntersecting(Cell cell) => PlayerBody() is PlayerVolume body && body.Touches(cell);

    private bool IsFullBlockOccupied(Cell cell) =>
        InBounds(cell) && _collisionOccupancy.IsOccupied(cell);

    private bool CanPlaceCell(Cell cell) =>
        InBounds(cell) && !_collisionOccupancy.IsOccupied(cell) && !IsPlayerIntersecting(cell);
}
