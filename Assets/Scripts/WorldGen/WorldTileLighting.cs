using System.Collections.Generic;
using UnityEngine;

internal sealed class WorldTileLighting
{
    internal const int MaxIntensity = 32;

    private sealed class LightChunk
    {
        internal readonly float[] sky, local;
        internal readonly byte[] opacity;
        internal readonly byte[] traversal;
        internal readonly LightChunk[] neighbours = new LightChunk[6];
        internal bool hasShade;

        internal LightChunk(int volume)
        {
            using var marker = AllocateMarker.Auto();
            VoxelPerformance.Count(VoxelWork.LightBufferAllocations);
            sky = new float[volume];
            local = new float[volume];
            opacity = new byte[volume];
            traversal = new byte[volume];
        }
    }

    private readonly Dictionary<Vector3Int, LightChunk> chunks = new Dictionary<Vector3Int, LightChunk>();
    private readonly Dictionary<Vector2Int, float[]> skyColumns = new Dictionary<Vector2Int, float[]>();
    private readonly HashSet<Vector2Int> dirtyColumns = new HashSet<Vector2Int>();
    private readonly Stack<LightChunk> pool = new Stack<LightChunk>();
    private readonly Stack<float[]> columnPool = new Stack<float[]>();
    private readonly List<Vector2Int> dirty = new List<Vector2Int>();
    private readonly Dictionary<Vector3Int, Chunk> active = new Dictionary<Vector3Int, Chunk>();
    private readonly HashSet<Vector2Int> cachedColumns = new HashSet<Vector2Int>();
    private readonly List<Chunk> activeSnapshot = new List<Chunk>();
    private readonly List<Vector2Int> expiredColumns = new List<Vector2Int>();
    private readonly List<Vector3Int> removed = new List<Vector3Int>();
    private readonly HashSet<Vector2Int> affected = new HashSet<Vector2Int>();
    private readonly HashSet<Vector3Int> targets = new HashSet<Vector3Int>();
    private readonly HashSet<Vector2Int> workColumns = new HashSet<Vector2Int>();
    private readonly Dictionary<Vector3Int, LightChunk> work = new Dictionary<Vector3Int, LightChunk>();
    private readonly List<KeyValuePair<Vector3Int, int>> sources = new List<KeyValuePair<Vector3Int, int>>();
    private readonly Queue<(LightChunk chunk, int index)> skyQueue = new Queue<(LightChunk, int)>();
    private readonly Queue<(LightChunk chunk, int index, int distance)> queue =
        new Queue<(LightChunk, int, int)>();
    private readonly List<Vector3Int> changedTargets = new List<Vector3Int>();
    private int revision;
    private int publishedSourceRange;
    private long pooledBytes;
    private bool rebuilding;
    private bool reset = true;

    private static readonly Unity.Profiling.ProfilerMarker AllocateMarker =
        new Unity.Profiling.ProfilerMarker("VoxelLighting.AllocateChunkBuffer");

    internal int LastProcessedChunkCount { get; private set; }
    internal int LastChangedChunkCount { get; private set; }

    private static readonly Vector3Int[] Directions =
    {
        Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down,
        new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1)
    };

    internal static bool BlocksLight(BlockData block) => block != null &&
                                                         !block.isTreeLeaf && !block.isTransparent && !block.isLiquid &&
                                                         block.voxelModel == null &&
                                                         block.boundsMin == Vector3.zero &&
                                                         block.boundsMax == Vector3.one;

    internal static byte Opacity(BlockData block) => BlocksLight(block) ? byte.MaxValue :
        block != null && block.isTreeLeaf ? (byte)1 : (byte)0;

    internal void Invalidate(Vector3Int coord)
    {
        revision++;
        dirtyColumns.Add(new Vector2Int(coord.x, coord.z));
    }

    internal void InvalidateRoof(Vector3Int cell)
    {
        var key = new Vector2Int(cell.x, cell.z);
        if (!skyColumns.TryGetValue(key, out float[] column)) return;
        skyColumns.Remove(key);
        ReturnColumn(column);
    }

    private void ReturnColumn(float[] column)
    {
        if (columnPool.Count < 4096) columnPool.Push(column);
    }

    private void ReturnBuffer(LightChunk buffer)
    {
        System.Array.Clear(buffer.neighbours, 0, buffer.neighbours.Length);
        long bytes = (long)buffer.sky.Length * 10;
        if (pooledBytes + bytes > 16 * 1024 * 1024) return;
        pool.Push(buffer);
        pooledBytes += bytes;
    }

    private LightChunk RentBuffer(int volume)
    {
        while (pool.Count > 0)
        {
            LightChunk buffer = pool.Pop();
            pooledBytes -= (long)buffer.sky.Length * 10;
            if (buffer.sky.Length == volume) return buffer;
        }

        return new LightChunk(volume);
    }

    internal void ClearRoofs()
    {
        revision++;
        foreach (float[] column in skyColumns.Values) ReturnColumn(column);
        skyColumns.Clear();
        foreach (LightChunk chunk in chunks.Values) ReturnBuffer(chunk);
        chunks.Clear();
        publishedSourceRange = 0;
        reset = true;
    }

    internal void InvalidateSettings()
    {
        revision++;
        foreach (float[] column in skyColumns.Values) ReturnColumn(column);
        skyColumns.Clear();
        reset = true;
    }

    private float DirectSky(VoxelWorld world, Vector3Int cell)
    {
        if (cell.y >= Chunk.WORLD_HEIGHT) return 1f;
        if (cell.y < 0) return 0f;
        var column = new Vector2Int(cell.x, cell.z);
        if (!skyColumns.TryGetValue(column, out float[] levels))
        {
            levels = columnPool.Count > 0 ? columnPool.Pop() : new float[Chunk.WORLD_HEIGHT];
            world.FillLightingSkyColumn(cell.x, cell.z, levels);
            skyColumns.Add(column, levels);
        }

        return levels[cell.y];
    }

    private static Vector3Int Coord(Vector3Int cell, int size) => new Vector3Int(
        Axis(cell.x, size), Axis(cell.y, size), Axis(cell.z, size));

    private static int Axis(int value, int size) => value / size - (value % size < 0 ? 1 : 0);

    private static int Index(Vector3Int cell, Vector3Int coord, int size)
    {
        Vector3Int local = cell - coord * size;
        return local.x + size * (local.z + size * local.y);
    }

    private static bool Find(Dictionary<Vector3Int, LightChunk> data, Vector3Int cell, int size,
        out LightChunk chunk, out int index)
    {
        Vector3Int coord = Coord(cell, size);
        index = Index(cell, coord, size);
        return data.TryGetValue(coord, out chunk);
    }

    private static bool Neighbour(LightChunk chunk, int index, int direction, int size,
        out LightChunk nextChunk, out int nextIndex)
    {
        int plane = size * size;
        int offset = direction < 2 ? 1 : direction < 4 ? plane : size;
        int axis = direction < 2 ? index % size : direction < 4 ? index / plane : index / size % size;
        bool positive = (direction & 1) == 0;
        bool boundary = positive ? axis == size - 1 : axis == 0;
        nextChunk = boundary ? chunk.neighbours[direction] : chunk;
        nextIndex = index + (positive ? 1 : -1) * offset * (boundary ? 1 - size : 1);
        return nextChunk != null;
    }

    // Build in private buffers; readers keep the previous completed lighting until publication.
    internal IEnumerable<int> RebuildSteps(VoxelWorld world, HashSet<Chunk> refresh)
    {
        int size = world.ChunkSize;
        int volume = size * size * size;
        if (rebuilding) throw new System.InvalidOperationException("Lighting rebuilds cannot overlap.");
        rebuilding = true;
        int inputRevision = revision;
        int skyRange = world.SkyPropagationRange;
        float skyAttenuation = 1f / skyRange;
        float leafTransmission = world.LeafSkyTransmission;
        bool committed = false;
        dirty.Clear();
        dirty.AddRange(dirtyColumns);
        dirtyColumns.Clear();
        bool all = reset;
        reset = false;
        try
        {
            active.Clear();
            cachedColumns.Clear();
            activeSnapshot.Clear();
            activeSnapshot.AddRange(world.ActiveChunks);
            int snapshotCount = 0;
            int sourceRange = 0;
            foreach (Chunk chunk in activeSnapshot)
            {
                if (chunk == null) continue;
                active.Add(chunk.chunkCoord, chunk);
                foreach (var source in chunk.LightSources)
                    sourceRange = Mathf.Max(sourceRange, Mathf.Clamp(source.Value, 0, MaxIntensity));
                for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++)
                    cachedColumns.Add(new Vector2Int(chunk.chunkCoord.x + x, chunk.chunkCoord.z + z));
                if (++snapshotCount % 32 == 0) yield return 0;
            }

            expiredColumns.Clear();
            foreach (Vector2Int column in skyColumns.Keys)
                if (!cachedColumns.Contains(new Vector2Int(Axis(column.x, size), Axis(column.y, size))))
                    expiredColumns.Add(column);
            foreach (Vector2Int column in expiredColumns)
            {
                ReturnColumn(skyColumns[column]);
                skyColumns.Remove(column);
            }

            yield return 0;
            removed.Clear();
            foreach (Vector3Int coord in chunks.Keys)
                if (!active.ContainsKey(coord))
                    removed.Add(coord);
            foreach (Vector3Int coord in removed)
            {
                ReturnBuffer(chunks[coord]);
                chunks.Remove(coord);
            }

            affected.Clear();
            // Include the previous range so removal of a long-range source clears its old footprint.
            int propagationRange = Mathf.Max(skyRange, Mathf.Max(sourceRange, publishedSourceRange));
            int reach = Mathf.CeilToInt((propagationRange + 1f) / size);
            foreach (Vector2Int column in dirty)
            {
                for (int x = -reach; x <= reach; x++)
                for (int z = -reach; z <= reach; z++)
                    affected.Add(column + new Vector2Int(x, z));
                yield return 0;
            }

            targets.Clear();
            workColumns.Clear();
            foreach (var entry in active)
            {
                var column = new Vector2Int(entry.Key.x, entry.Key.z);
                if (!all && chunks.ContainsKey(entry.Key) && !affected.Contains(column)) continue;
                targets.Add(entry.Key);
                // Include an uncommitted halo so paths up to the maximum source radius are complete.
                for (int x = -reach; x <= reach; x++)
                for (int z = -reach; z <= reach; z++)
                    workColumns.Add(column + new Vector2Int(x, z));
                yield return 0;
            }

            work.Clear();
            sources.Clear();
            int operations = 0;
            LastProcessedChunkCount = LastChangedChunkCount = 0;
            foreach (var entry in active)
            {
                if (!workColumns.Contains(new Vector2Int(entry.Key.x, entry.Key.z))) continue;
                LightChunk buffer = RentBuffer(volume);
                System.Array.Clear(buffer.local, 0, volume);
                System.Array.Clear(buffer.traversal, 0, volume);
                buffer.hasShade = false;
                work.Add(entry.Key, buffer);
                LastProcessedChunkCount++;
                VoxelPerformance.Count(VoxelWork.LightChunks);
                Vector3Int origin = entry.Key * size;
                // Fetch each sky column once, not once per voxel.
                for (int z = 0; z < size; z++)
                for (int x = 0; x < size; x++)
                {
                    if (revision != inputRevision) yield break;
                    var columnKey = new Vector2Int(origin.x + x, origin.z + z);
                    if (!skyColumns.TryGetValue(columnKey, out float[] column))
                    {
                        column = columnPool.Count > 0 ? columnPool.Pop() : new float[Chunk.WORLD_HEIGHT];
                        bool cached = false;
                        try
                        {
                            using (var scan = world.FillLightingSkyColumnSteps(columnKey.x, columnKey.y, column)
                                       .GetEnumerator())
                            {
                                while (true)
                                {
                                    bool more;
                                    using (SkyColumnMarker.Auto()) more = scan.MoveNext();
                                    if (!more) break;
                                    yield return 0;
                                }
                            }

                            if (revision != inputRevision) yield break;
                            skyColumns.Add(columnKey, column);
                            cached = true;
                        }
                        finally
                        {
                            if (!cached) ReturnColumn(column);
                        }
                    }

                    for (int y = 0; y < size; y++)
                    {
                        int index = x + size * (z + size * y);
                        int worldY = origin.y + y;
                        buffer.sky[index] = worldY >= Chunk.WORLD_HEIGHT ? 1f : worldY < 0 ? 0f : column[worldY];
                        buffer.opacity[index] =
                            entry.Value.HasBlocks ? Opacity(entry.Value.GetBlock(x, y, z)) : (byte)0;
                        if (buffer.sky[index] < 1f && buffer.opacity[index] != byte.MaxValue) buffer.hasShade = true;
                    }

                    if (++operations % 4 == 0) yield return 0;
                }

                foreach (var source in entry.Value.LightSources) sources.Add(source);
            }

            foreach (var entry in work)
            {
                for (int direction = 0; direction < Directions.Length; direction++)
                    work.TryGetValue(entry.Key + Directions[direction], out entry.Value.neighbours[direction]);
                yield return 0;
            }

            skyQueue.Clear();
            foreach (var entry in work)
            {
                if (!entry.Value.hasShade) continue;
                for (int y = 0; y < size; y++)
                for (int z = 0; z < size; z++)
                for (int x = 0; x < size; x++)
                {
                    int index = x + size * (z + size * y);
                    float level = entry.Value.sky[index];
                    if (level < 1f && entry.Value.opacity[index] != byte.MaxValue)
                    {
                        for (int direction = 0; direction < Directions.Length; direction++)
                        {
                            if (Neighbour(entry.Value, index, direction, size, out LightChunk neighbour, out int next) &&
                                neighbour.sky[next] - skyAttenuation > level && neighbour.traversal[next] == 0)
                            {
                                neighbour.traversal[next] = 1;
                                skyQueue.Enqueue((neighbour, next));
                            }
                        }
                    }

                    if (++operations % 128 == 0) yield return 0;
                }
            }

            while (skyQueue.Count > 0)
            {
                VoxelPerformance.Count(VoxelWork.SkyNodes);
                var node = skyQueue.Dequeue();
                LightChunk buffer = node.chunk;
                int index = node.index;
                buffer.traversal[index] = 0;
                float level = Mathf.Max(0f, buffer.sky[index] - skyAttenuation);
                if (level < 0.000001f) level = 0f;
                if (level <= 0f) continue;
                for (int direction = 0; direction < Directions.Length; direction++)
                {
                    if (!Neighbour(buffer, index, direction, size, out LightChunk neighbour, out int next) ||
                        neighbour.sky[next] >= level ||
                        neighbour.opacity[next] == byte.MaxValue) continue;
                    float transmitted = neighbour.opacity[next] == 1 ? level * leafTransmission : level;
                    if (transmitted <= neighbour.sky[next]) continue;
                    neighbour.sky[next] = transmitted;
                    if (neighbour.traversal[next] == 0)
                    {
                        neighbour.traversal[next] = 1;
                        skyQueue.Enqueue((neighbour, next));
                    }
                }

                if (++operations % 128 == 0) yield return 0;
            }

            queue.Clear();
            // Equal-range sources share a distance field; mixed ranges retain their own falloff curves.
            for (int radius = 1; radius <= MaxIntensity; radius++)
            {
                queue.Clear();
                bool hasSources = false;
                foreach (var source in sources)
                    if (Mathf.Clamp(source.Value, 0, MaxIntensity) == radius)
                    {
                        hasSources = true;
                        break;
                    }
                if (!hasSources) continue;
                foreach (var buffer in work.Values)
                {
                    System.Array.Clear(buffer.traversal, 0, volume);
                    yield return 0;
                }
                foreach (var source in sources)
                {
                    if (Mathf.Clamp(source.Value, 0, MaxIntensity) != radius ||
                        !Find(work, source.Key, size, out LightChunk buffer, out int index) ||
                        buffer.traversal[index] != 0) continue;
                    buffer.traversal[index] = 1;
                    queue.Enqueue((buffer, index, 0));
                }

                while (queue.Count > 0)
                {
                    VoxelPerformance.Count(VoxelWork.LocalNodes);
                    var node = queue.Dequeue();
                    LightChunk buffer = node.chunk;
                    int index = node.index;
                    buffer.local[index] = Mathf.Max(buffer.local[index],
                        (radius + 1f - node.distance) / (radius + 1f));
                    if (node.distance < radius)
                    {
                        for (int direction = 0; direction < Directions.Length; direction++)
                        {
                            if (!Neighbour(buffer, index, direction, size, out LightChunk neighbour, out int nextIndex) ||
                                neighbour.traversal[nextIndex] != 0 ||
                                neighbour.opacity[nextIndex] == byte.MaxValue) continue;
                            neighbour.traversal[nextIndex] = 1;
                            queue.Enqueue((neighbour, nextIndex, node.distance + 1));
                        }
                    }

                    if (++operations % 128 == 0) yield return 0;
                }
            }

            changedTargets.Clear();
            foreach (var entry in work)
            {
                if (!targets.Contains(entry.Key)) continue;
                bool changed = !chunks.TryGetValue(entry.Key, out LightChunk previous);
                if (!changed)
                {
                    for (int i = 0; i < volume; i++)
                        if (previous.sky[i] != entry.Value.sky[i] || previous.local[i] != entry.Value.local[i])
                        {
                            changed = true;
                            break;
                        }
                }

                if (changed) changedTargets.Add(entry.Key);
                yield return 0;
            }

            // No yield during publication: a stale or partially calculated region is never visible.
            if (revision != inputRevision) yield break;
            foreach (var entry in work)
            {
                if (!targets.Contains(entry.Key)) continue;
                if (chunks.TryGetValue(entry.Key, out LightChunk previous)) ReturnBuffer(previous);
                chunks[entry.Key] = entry.Value;
            }

            committed = true;
            publishedSourceRange = sourceRange;
            foreach (Vector3Int coord in changedTargets)
            {
                LastChangedChunkCount++;
                VoxelPerformance.Count(VoxelWork.ChangedLightChunks);
                // Vertex interpolation reads neighbouring tiles, including diagonal chunk neighbours.
                for (int y = -1; y <= 1; y++)
                for (int z = -1; z <= 1; z++)
                for (int x = -1; x <= 1; x++)
                    if (active.TryGetValue(coord + new Vector3Int(x, y, z), out Chunk neighbour))
                        refresh.Add(neighbour);
            }
        }
        finally
        {
            skyQueue.Clear();
            queue.Clear();
            foreach (var buffer in work.Values)
                System.Array.Clear(buffer.neighbours, 0, buffer.neighbours.Length);
            foreach (var entry in work)
                if (!chunks.TryGetValue(entry.Key, out LightChunk published) ||
                    !ReferenceEquals(published, entry.Value))
                    ReturnBuffer(entry.Value);
            work.Clear();
            active.Clear();
            activeSnapshot.Clear();
            if (!committed)
            {
                foreach (Vector2Int column in dirty) dirtyColumns.Add(column);
                reset |= all;
            }

            rebuilding = false;
        }
    }

    internal Vector2 Sample(VoxelWorld world, Vector3Int cell)
    {
        if (Find(chunks, cell, world.ChunkSize, out LightChunk chunk, out int index))
            return new Vector2(chunk.local[index], chunk.sky[index]);
        if (!Application.isPlaying) return new Vector2(0f, DirectSky(world, cell));
        if (cell.y >= Chunk.WORLD_HEIGHT) return new Vector2(0f, 1f);
        if (cell.y >= 0 && skyColumns.TryGetValue(new Vector2Int(cell.x, cell.z), out float[] column))
            return new Vector2(0f, column[cell.y]);
        // Unpublished tiles are unknown, not an excuse to run an unbudgeted sky scan.
        return Vector2.zero;
    }

    private static readonly Unity.Profiling.ProfilerMarker SkyColumnMarker =
        new Unity.Profiling.ProfilerMarker("VoxelLighting.BuildSkyColumn");
}