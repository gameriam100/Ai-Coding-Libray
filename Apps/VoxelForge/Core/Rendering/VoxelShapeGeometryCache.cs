using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

/// <summary>
/// Bounded, thread-safe cache for immutable CPU geometry derived from a baked voxel
/// shape and its material-layer mapping. Cached arrays are read-only after publication.
/// </summary>
internal sealed class VoxelShapeGeometryCache
{
    private const long MaximumBytes = 8L * 1024 * 1024;
    private readonly object _sync = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _entries = new();
    private readonly Dictionary<CacheKey, Lazy<PackedVoxelVertex[]>> _inFlight = new();
    private readonly LinkedList<CacheEntry> _mostRecent = new();
    private long _cachedBytes;

    public static VoxelShapeGeometryCache Shared { get; } = new();

    public long CachedBytes { get { lock (_sync) return _cachedBytes; } }
    public int Count { get { lock (_sync) return _entries.Count; } }

    public PackedVoxelVertex[] GetOrAdd(
        BakedBlockShape shape, int[]? materialLayers, Func<PackedVoxelVertex[]> factory)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(factory);
        var key = new CacheKey(shape, materialLayers);
        Lazy<PackedVoxelVertex[]> pending;

        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var found))
            {
                _mostRecent.Remove(found);
                _mostRecent.AddFirst(found);
                return found.Value.Vertices;
            }

            // Coalesce concurrent misses for the same shape/material key. The Lazy
            // executes outside the cache lock, so unrelated geometry can build in
            // parallel while duplicate requests share one worker-side build.
            if (!_inFlight.TryGetValue(key, out pending!))
            {
                pending = new Lazy<PackedVoxelVertex[]>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
                _inFlight.Add(key, pending);
            }
        }

        PackedVoxelVertex[] created;
        try
        {
            created = pending.Value ?? throw new InvalidOperationException("Geometry factory returned null.");
        }
        catch
        {
            lock (_sync)
            {
                if (_inFlight.TryGetValue(key, out Lazy<PackedVoxelVertex[]>? current) &&
                    ReferenceEquals(current, pending))
                    _inFlight.Remove(key);
            }
            throw;
        }

        long bytes = (long)created.Length * PackedVoxelVertexBuilder.Stride;
        lock (_sync)
        {
            if (_inFlight.TryGetValue(key, out Lazy<PackedVoxelVertex[]>? current) &&
                ReferenceEquals(current, pending))
                _inFlight.Remove(key);

            // A completed entry may have been published by another waiter before
            // this caller acquired the lock.
            if (_entries.TryGetValue(key, out var raced))
            {
                _mostRecent.Remove(raced);
                _mostRecent.AddFirst(raced);
                return raced.Value.Vertices;
            }

            if (bytes <= 0 || bytes > MaximumBytes) return created;

            while (_cachedBytes + bytes > MaximumBytes && _mostRecent.Last is { } oldest)
            {
                _mostRecent.RemoveLast();
                _entries.Remove(oldest.Value.Key);
                _cachedBytes -= oldest.Value.Bytes;
            }

            var entry = new CacheEntry(key, created, bytes);
            var node = _mostRecent.AddFirst(entry);
            _entries.Add(key, node);
            _cachedBytes += bytes;
            return created;
        }
    }

    private readonly struct CacheKey : IEquatable<CacheKey>
    {
        private readonly BakedBlockShape _shape;
        private readonly int[] _layers;

        public CacheKey(BakedBlockShape shape, int[]? layers)
        {
            _shape = shape;
            _layers = layers is null ? Array.Empty<int>() : (int[])layers.Clone();
        }

        public bool Equals(CacheKey other)
        {
            if (!ReferenceEquals(_shape, other._shape) || _layers.Length != other._layers.Length) return false;
            return _layers.AsSpan().SequenceEqual(other._layers);
        }

        public override bool Equals(object? obj) => obj is CacheKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_shape));
            foreach (int layer in _layers) hash.Add(layer);
            return hash.ToHashCode();
        }
    }

    private sealed record CacheEntry(CacheKey Key, PackedVoxelVertex[] Vertices, long Bytes);
}
