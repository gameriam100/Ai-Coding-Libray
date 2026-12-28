using VoxelForge.Engine.Streaming;
using VoxelForge.Engine.World;

namespace VoxelForge.Engine.Hosting;

internal sealed class ViewRegions(EngineContext context)
{
    private const int RegionBlocks = WorldRegionCoordinate.ChunksPerEdge * WorldCoordinates.ChunkEdge;

    private WorldRegionCoordinate _center;
    private WorldRegionCoordinate[] _inRange = [];

    internal IReadOnlyList<WorldRegionCoordinate> Wanted { get; private set; } = [];

    internal void Refresh()
    {
        var center = new WorldRegionCoordinate(
            (int)MathF.Floor(context.Viewer.X / RegionBlocks),
            (int)MathF.Floor(context.Viewer.Y / RegionBlocks),
            (int)MathF.Floor(context.Viewer.Z / RegionBlocks));
        if (_inRange.Length == 0 || center != _center)
        {
            _center = center;
            _inRange = Enumerate().OrderBy(context.DistanceToRegion).ToArray();
        }

        Wanted = _inRange.Concat(Wanted.Where(region =>
                context.Representations.GetState(region) != RegionRepresentationState.ModelOnly))
            .Distinct()
            .ToArray();
    }

    internal bool IsWithin(WorldRegionCoordinate region, int radiusChunks)
    {
        int radius = ToRegions(radiusChunks);
        long x = (long)region.X - _center.X;
        long z = (long)region.Z - _center.Z;
        return x * x + z * z <= (long)radius * radius &&
            Math.Abs((long)region.Y - _center.Y) <= ToRegions(context.Settings.VerticalRadiusChunks);
    }

    internal bool IsExpired(WorldRegionCoordinate region) =>
        context.Representations.GetState(region) == RegionRepresentationState.ModelOnly &&
        !IsWithin(region, context.Settings.HorizontalRadiusChunks + WorldRegionCoordinate.ChunksPerEdge);

    private static int ToRegions(int chunks) =>
        (chunks + WorldRegionCoordinate.ChunksPerEdge - 1) / WorldRegionCoordinate.ChunksPerEdge;

    private IEnumerable<WorldRegionCoordinate> Enumerate()
    {
        int horizontal = ToRegions(context.Settings.HorizontalRadiusChunks);
        int vertical = ToRegions(context.Settings.VerticalRadiusChunks);
        for (int y = -vertical; y <= vertical; y++)
        for (int z = -horizontal; z <= horizontal; z++)
        for (int x = -horizontal; x <= horizontal; x++)
        {
            var region = new WorldRegionCoordinate(_center.X + x, _center.Y + y, _center.Z + z);
            if (IsWithin(region, context.Settings.HorizontalRadiusChunks))
                yield return region;
        }
    }
}