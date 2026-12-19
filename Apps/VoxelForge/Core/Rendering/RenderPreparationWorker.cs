using System.Diagnostics;
using System.Threading;

namespace VoxelForge.Native;

internal sealed record GridGeometryResult(
    int Revision,
    float[] Vertices,
    int StaticVertexOffset,
    float[]? FloorVertices,
    float[]? VoidVertices,
    double BuildMilliseconds);

/// <summary>
/// Performs CPU-only render preparation away from the WPF/OpenGL callback.
/// This worker never touches WPF objects or OpenGL state. Its completed geometry
/// is consumed and uploaded by the thread that owns the active GL context.
/// </summary>
internal sealed class RenderPreparationWorker : IDisposable
{
    private readonly object _sync = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly PerformancePhaseCollector _phaseTimings;
    private GridRequest? _pending;
    private GridGeometryResult? _completed;
    private int _revision;
    private int _hasCompletedFlag;
    private bool _disposed;

    public event Action? WorkCompleted;

    public RenderPreparationWorker(PerformancePhaseCollector phaseTimings)
    {
        _phaseTimings = phaseTimings;
        _thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "VoxelForge render preparation",
            Priority = ThreadPriority.BelowNormal
        };
        _thread.Start();
    }

    public bool HasCompleted => Volatile.Read(ref _hasCompletedFlag) != 0;

    public void RequestGrid(float cameraX, float cameraZ,
        int requestedDetail, bool showGrid, double renderDistance, int regionChunkSpan,
        bool drawFloor, bool drawVoid)
    {
        lock (_sync)
        {
            if (_disposed) return;
            int revision = ++_revision;
            _completed = null;
            Volatile.Write(ref _hasCompletedFlag, 0);
            _pending = new GridRequest(
                revision,
                (int)MathF.Floor(cameraX / 16f),
                (int)MathF.Floor(cameraZ / 16f),
                Math.Clamp(requestedDetail, 0, 2),
                showGrid,
                Math.Clamp(renderDistance, 64.0, 992.0),
                Math.Clamp(regionChunkSpan, 1, 64),
                drawFloor,
                drawVoid);
        }
        _wake.Set();
    }

    public bool TryTakeCompleted(out GridGeometryResult result)
    {
        lock (_sync)
        {
            if (_completed is null)
            {
                result = null!;
                return false;
            }

            result = _completed;
            _completed = null;
            Volatile.Write(ref _hasCompletedFlag, 0);
            return true;
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            _wake.WaitOne();
            GridRequest? request;
            lock (_sync)
            {
                if (_disposed) return;
                request = _pending;
                _pending = null;
            }

            if (request is not GridRequest currentRequest) continue;
            GridGeometryResult result;
            try
            {
                result = BuildGrid(currentRequest);
                _phaseTimings.RecordGridPreparation(result.BuildMilliseconds);
            }
            catch
            {
                // A failed preparation must not terminate the worker or the editor.
                continue;
            }

            bool published = false;
            lock (_sync)
            {
                if (_disposed) return;
                if (currentRequest.Revision == _revision)
                {
                    _completed = result;
                    Volatile.Write(ref _hasCompletedFlag, 1);
                    published = true;
                }
            }

            if (published) WorkCompleted?.Invoke();
        }
    }

    internal static GridGeometryResult RunBenchmarkGrid(float anchorX, float anchorZ, double renderDistance, int detail)
    {
        var request = new GridRequest(0,
            (int)MathF.Floor(anchorX / 16f), (int)MathF.Floor(anchorZ / 16f),
            Math.Clamp(detail, 0, 2), true, Math.Clamp(renderDistance, 64.0, 992.0), 8, true, true);
        return BuildGrid(request);
    }

    private static GridGeometryResult BuildGrid(GridRequest request)
    {
        long start = Stopwatch.GetTimestamp();
        int gridStep = request.Detail switch { 0 => 4, 1 => 2, _ => 1 };
        float regionHalf = request.RegionChunkSpan * 8f;
        float centerX = request.AnchorChunkX * 16f + regionHalf;
        float centerZ = request.AnchorChunkZ * 16f + regionHalf;
        // The editor grid is only useful near the build focus. Capping its visible
        // range avoids rasterizing hundreds of long, faint lines on integrated GPUs,
        // while the floor/void horizon remains independently extended below.
        const double maximumGridDistance = 256.0;
        float gridRenderDistance = (float)Math.Min(request.RenderDistance, maximumGridDistance);
        // Include the full cached-region offset so moving within a cache region never
        // exposes a grid edge before the grid's own distance fade reaches zero.
        float radius = Math.Max(64f, gridRenderDistance + regionHalf + 24f);
        float minX = MathF.Floor((centerX - radius) / gridStep) * gridStep;
        float maxX = MathF.Ceiling((centerX + radius) / gridStep) * gridStep;
        float minZ = MathF.Floor((centerZ - radius) / gridStep) * gridStep;
        float maxZ = MathF.Ceiling((centerZ + radius) / gridStep) * gridStep;

        // The ground is a visual horizon plane. Extend it well beyond the camera's
        // far clip so the plane edge itself can never become a visible horizon line.
        // This is only six static vertices, so keep it comfortably beyond both
        // perspective and orthographic far planes. The plane edge must never be
        // the visible horizon; render distance limits chunks and grid separately.
        float groundRadius = Math.Max(65536f, (float)request.RenderDistance * 4f + regionHalf + 64f);
        float groundMinX = centerX - groundRadius;
        float groundMaxX = centerX + groundRadius;
        float groundMinZ = centerZ - groundRadius;
        float groundMaxZ = centerZ + groundRadius;
        float[]? floorVertices = null;
        if (request.DrawFloor)
        {
            const float floorY = -0.025f;
            floorVertices =
            [
                groundMinX, floorY, groundMinZ, groundMaxX, floorY, groundMinZ, groundMaxX, floorY, groundMaxZ,
                groundMinX, floorY, groundMinZ, groundMaxX, floorY, groundMaxZ, groundMinX, floorY, groundMaxZ
            ];
        }

        float[]? voidVertices = null;
        if (request.DrawVoid)
        {
            const float voidY = -10.12f;
            float voidRadius = groundRadius + 96f;
            float voidMinX = centerX - voidRadius, voidMaxX = centerX + voidRadius;
            float voidMinZ = centerZ - voidRadius, voidMaxZ = centerZ + voidRadius;
            voidVertices =
            [
                voidMinX, voidY, voidMinZ, voidMaxX, voidY, voidMinZ, voidMaxX, voidY, voidMaxZ,
                voidMinX, voidY, voidMinZ, voidMaxX, voidY, voidMaxZ, voidMinX, voidY, voidMaxZ
            ];
        }

        const float detailedGridRadius = 32f; // Two 16-block chunks around the build focus.
        float detailedMinX = MathF.Floor((centerX - detailedGridRadius) / gridStep) * gridStep;
        float detailedMaxX = MathF.Ceiling((centerX + detailedGridRadius) / gridStep) * gridStep;
        float detailedMinZ = MathF.Floor((centerZ - detailedGridRadius) / gridStep) * gridStep;
        float detailedMaxZ = MathF.Ceiling((centerZ + detailedGridRadius) / gridStep) * gridStep;
        int coarseStep = Math.Max(gridStep * 8, 8);
        var combined = new List<float>(Math.Max(512, (int)((radius * 2f / coarseStep + 1f) * 40f) +
            (int)((detailedGridRadius * 2f / gridStep + 1f) * 56f)));
        const float gridY = 0.002f;
        if (request.ShowGrid)
        {
            // Distant grid is deliberately sparse and subdued. Lines stop at the
            // detailed zone so it remains clean and readable around the player.
            int coarseMajorSpacing = coarseStep * 5;
            for (float x = minX; x <= maxX; x += coarseStep)
            {
                bool major = Math.Abs(x / coarseMajorSpacing - MathF.Round(x / coarseMajorSpacing)) < 0.0001f;
                float r = major ? 0.10f : 0.13f, g = major ? 0.22f : 0.31f, b = major ? 0.43f : 0.55f;
                float alpha = major ? 0.34f : 0.16f;
                if (Math.Abs(x - centerX) <= detailedGridRadius)
                {
                    AddColoredLine(combined, x, gridY, minZ, x, gridY, detailedMinZ, r, g, b, alpha);
                    AddColoredLine(combined, x, gridY, detailedMaxZ, x, gridY, maxZ, r, g, b, alpha);
                }
                else AddColoredLine(combined, x, gridY, minZ, x, gridY, maxZ, r, g, b, alpha);
            }
            for (float z = minZ; z <= maxZ; z += coarseStep)
            {
                bool major = Math.Abs(z / coarseMajorSpacing - MathF.Round(z / coarseMajorSpacing)) < 0.0001f;
                float r = major ? 0.10f : 0.13f, g = major ? 0.22f : 0.31f, b = major ? 0.43f : 0.55f;
                float alpha = major ? 0.34f : 0.16f;
                if (Math.Abs(z - centerZ) <= detailedGridRadius)
                {
                    AddColoredLine(combined, minX, gridY, z, detailedMinX, gridY, z, r, g, b, alpha);
                    AddColoredLine(combined, detailedMaxX, gridY, z, maxX, gridY, z, r, g, b, alpha);
                }
                else AddColoredLine(combined, minX, gridY, z, maxX, gridY, z, r, g, b, alpha);
            }

            float gridAlpha = request.Detail == 0 ? 0.28f : request.Detail == 1 ? 0.42f : 0.58f;
            int majorSpacing = 5 * gridStep;
            for (float x = detailedMinX; x <= detailedMaxX; x += gridStep)
            {
                AddColoredLine(combined, x, gridY, detailedMinZ, x, gridY, detailedMaxZ, 0.14f, 0.39f, 0.78f, gridAlpha);
                if (Math.Abs(x / majorSpacing - MathF.Round(x / majorSpacing)) < 0.0001f)
                    AddColoredLine(combined, x, gridY + 0.0015f, detailedMinZ, x, gridY + 0.0015f, detailedMaxZ, 0.10f, 0.22f, 0.48f, 0.82f);
            }
            for (float z = detailedMinZ; z <= detailedMaxZ; z += gridStep)
            {
                AddColoredLine(combined, detailedMinX, gridY, z, detailedMaxX, gridY, z, 0.14f, 0.39f, 0.78f, gridAlpha);
                if (Math.Abs(z / majorSpacing - MathF.Round(z / majorSpacing)) < 0.0001f)
                    AddColoredLine(combined, detailedMinX, gridY + 0.0015f, z, detailedMaxX, gridY + 0.0015f, z, 0.10f, 0.22f, 0.48f, 0.82f);
            }
        }

        // No finite perimeter/bounds are emitted: the patch is a moving cache for
        // an effectively infinite horizontal editor world, not a world boundary.
        return new GridGeometryResult(
            request.Revision,
            combined.ToArray(),
            0,
            floorVertices,
            voidVertices,
            (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
    }

    private static void AddColoredLine(List<float> target, float ax, float ay, float az, float bx, float by, float bz, float r, float g, float b, float a)
    {
        target.Add(ax); target.Add(ay); target.Add(az); target.Add(r); target.Add(g); target.Add(b); target.Add(a);
        target.Add(bx); target.Add(by); target.Add(bz); target.Add(r); target.Add(g); target.Add(b); target.Add(a);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _pending = null;
            _completed = null;
            Volatile.Write(ref _hasCompletedFlag, 0);
        }
        _wake.Set();
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            _thread.Join(1500);
        if (!_thread.IsAlive) _wake.Dispose();
    }

    private readonly record struct GridRequest(
        int Revision,
        int AnchorChunkX,
        int AnchorChunkZ,
        int Detail,
        bool ShowGrid,
        double RenderDistance,
        int RegionChunkSpan,
        bool DrawFloor,
        bool DrawVoid);
}
