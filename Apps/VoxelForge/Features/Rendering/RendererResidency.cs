using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace VoxelForge.Native;
internal sealed partial class VoxelOpenGlRenderer
{
    private void RebuildResidentEntriesFromChunks()
    {
        _residentChunks.Clear();
        foreach (var pair in _chunks)
        {
            int regionX = ChunkRegionMath.FloorDivTwo(pair.Key.X);
            int regionY = ChunkRegionMath.FloorDivTwo(pair.Key.Y);
            int regionZ = ChunkRegionMath.FloorDivTwo(pair.Key.Z);
            var region = new GraphicsRegionKey(regionX, regionY, regionZ);
            _residentChunks.Add(new RenderChunkEntry(region,
                Matrix4.CreateTranslation(regionX * (float)ChunkRegionSize,
                    regionY * (float)ChunkRegionSize, regionZ * (float)ChunkRegionSize),
                pair.Key.X, pair.Key.Y, pair.Key.Z, pair.Value));
        }
        _residentChunks.Sort(CompareResidentEntries);

        _residentRegions.Clear();
        for (int i = 0; i < _residentChunks.Count; i++)
        {
            RenderChunkEntry chunk = _residentChunks[i];
            if (_residentRegions.Count > 0 &&
                _residentRegions[^1].Region == chunk.Region)
            {
                RenderRegionEntry previous = _residentRegions[^1];
                _residentRegions[^1] = previous with { ChunkCount = previous.ChunkCount + 1 };
            }
            else
            {
                _residentRegions.Add(new RenderRegionEntry(chunk.Region, chunk.RegionModel, i, 1));
            }
        }
    }

    private void RebuildResidentRegionEntries()
    {
        _residentRegions.Clear();
        for (int i = 0; i < _residentChunks.Count; i++)
        {
            RenderChunkEntry chunk = _residentChunks[i];
            if (_residentRegions.Count > 0 && _residentRegions[^1].Region == chunk.Region)
            {
                RenderRegionEntry previous = _residentRegions[^1];
                _residentRegions[^1] = previous with { ChunkCount = previous.ChunkCount + 1 };
            }
            else
            {
                _residentRegions.Add(new RenderRegionEntry(chunk.Region, chunk.RegionModel, i, 1));
            }
        }
    }

    private void UpsertResidentChunkEntry((int X, int Y, int Z) key, ChunkGpuMesh mesh)
    {
        RemoveResidentChunkEntry(key);
        int regionX = ChunkRegionMath.FloorDivTwo(key.X);
        int regionY = ChunkRegionMath.FloorDivTwo(key.Y);
        int regionZ = ChunkRegionMath.FloorDivTwo(key.Z);
        var region = new GraphicsRegionKey(regionX, regionY, regionZ);
        var entry = new RenderChunkEntry(region,
            Matrix4.CreateTranslation(regionX * (float)ChunkRegionSize,
                regionY * (float)ChunkRegionSize, regionZ * (float)ChunkRegionSize),
            key.X, key.Y, key.Z, mesh);

        int low = 0, high = _residentChunks.Count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (CompareResidentEntries(_residentChunks[middle], entry) < 0) low = middle + 1;
            else high = middle;
        }
        _residentChunks.Insert(low, entry);
        InsertResidentRegionEntry(region, entry.RegionModel, low);
    }

    private void RemoveResidentChunkEntry((int X, int Y, int Z) key)
    {
        var region = new GraphicsRegionKey(ChunkRegionMath.FloorDivTwo(key.X), ChunkRegionMath.FloorDivTwo(key.Y), ChunkRegionMath.FloorDivTwo(key.Z));
        int low = 0, high = _residentChunks.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            RenderChunkEntry candidate = _residentChunks[middle];
            int comparison = CompareResidentKey(candidate, region, key.X, key.Y, key.Z);
            if (comparison == 0)
            {
                _residentChunks.RemoveAt(middle);
                RemoveResidentRegionEntry(region);
                return;
            }
            if (comparison < 0) low = middle + 1;
            else high = middle - 1;
        }
    }

    private void InsertResidentRegionEntry(GraphicsRegionKey region, Matrix4 regionModel, int chunkIndex)
    {
        int low = 0, high = _residentRegions.Count;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (CompareRegionKeys(_residentRegions[middle].Region, region) < 0) low = middle + 1;
            else high = middle;
        }

        if (low < _residentRegions.Count && _residentRegions[low].Region == region)
        {
            RenderRegionEntry existing = _residentRegions[low];
            _residentRegions[low] = existing with { ChunkCount = existing.ChunkCount + 1 };
        }
        else
        {
            _residentRegions.Insert(low, new RenderRegionEntry(region, regionModel, chunkIndex, 1));
        }

        for (int i = low + 1; i < _residentRegions.Count; i++)
        {
            RenderRegionEntry following = _residentRegions[i];
            _residentRegions[i] = following with { FirstChunkIndex = following.FirstChunkIndex + 1 };
        }
    }

    private void RemoveResidentRegionEntry(GraphicsRegionKey region)
    {
        int low = 0, high = _residentRegions.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int comparison = CompareRegionKeys(_residentRegions[middle].Region, region);
            if (comparison == 0)
            {
                RenderRegionEntry existing = _residentRegions[middle];
                if (existing.ChunkCount == 1)
                    _residentRegions.RemoveAt(middle);
                else
                    _residentRegions[middle] = existing with { ChunkCount = existing.ChunkCount - 1 };

                for (int i = middle + 1; i < _residentRegions.Count; i++)
                {
                    RenderRegionEntry following = _residentRegions[i];
                    _residentRegions[i] = following with { FirstChunkIndex = following.FirstChunkIndex - 1 };
                }
                return;
            }
            if (comparison < 0) low = middle + 1;
            else high = middle - 1;
        }
    }

    private static int CompareRegionKeys(GraphicsRegionKey left, GraphicsRegionKey right)
    {
        int c = left.X.CompareTo(right.X);
        if (c != 0) return c;
        c = left.Y.CompareTo(right.Y);
        return c != 0 ? c : left.Z.CompareTo(right.Z);
    }

    private static int CompareResidentEntries(RenderChunkEntry left, RenderChunkEntry right)
    {
        int c = left.Region.X.CompareTo(right.Region.X);
        if (c != 0) return c;
        c = left.Region.Y.CompareTo(right.Region.Y);
        if (c != 0) return c;
        c = left.Region.Z.CompareTo(right.Region.Z);
        if (c != 0) return c;
        c = left.ChunkX.CompareTo(right.ChunkX);
        if (c != 0) return c;
        c = left.ChunkY.CompareTo(right.ChunkY);
        return c != 0 ? c : left.ChunkZ.CompareTo(right.ChunkZ);
    }

    private static int CompareResidentKey(RenderChunkEntry entry, GraphicsRegionKey region,
        int chunkX, int chunkY, int chunkZ)
    {
        int c = entry.Region.X.CompareTo(region.X);
        if (c != 0) return c;
        c = entry.Region.Y.CompareTo(region.Y);
        if (c != 0) return c;
        c = entry.Region.Z.CompareTo(region.Z);
        if (c != 0) return c;
        c = entry.ChunkX.CompareTo(chunkX);
        if (c != 0) return c;
        c = entry.ChunkY.CompareTo(chunkY);
        return c != 0 ? c : entry.ChunkZ.CompareTo(chunkZ);
    }

    // Rebuild only the compact region ranges; both lists retain capacity after warm-up.

}
