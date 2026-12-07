using UnityEngine;
using System.Collections.Generic;

public class LiquidSimulator : MonoBehaviour
{
    public static LiquidSimulator Instance;

    [Header("Settings")] public float flowSpeed = 15f;
    [Tooltip("Levels at or below this value do not spread sideways, but can still fall.")]
    public byte minLiquidLevel = 5;
    public byte dropletThreshold = 20;

    [Header("Testing")] [Tooltip("The block to use for flowing water (Must NOT be a Source!)")]
    public BlockData waterReference;

    [Header("Smart Flow")] [Range(0, 8)] public int scanRadius = 5;

    [Header("Fatigue")] public bool enableDropletEvaporation;
    public int maxMovesBeforeDeath = 25;

    [Min(1)] [Tooltip("Combined source and flow-node budget per simulation step, not a millisecond limit.")]
    public int maxUpdatesPerFrame = 2000;

    public bool isRunningUpdate = false;

    // --- CLASSES ---
    private struct LiquidNode
    {
        public Chunk c;
        public int x, y, z;
        public int moves;
    }

    private struct SourceNode
    {
        public Chunk c;
        public int x, y, z;
    }

    // --- LISTS ---
    private readonly Queue<LiquidNode> activeNodes = new Queue<LiquidNode>();

    private readonly HashSet<(Chunk chunk, int x, int y, int z)> activeUnique =
        new HashSet<(Chunk, int, int, int)>();

    private readonly HashSet<(Chunk chunk, int x, int y, int z)> sourceUnique =
        new HashSet<(Chunk, int, int, int)>();

    private readonly HashSet<Chunk> dirtyChunks = new HashSet<Chunk>();
    private readonly List<SourceNode> waterSources = new List<SourceNode>();
    private readonly (Chunk chunk, int x, int y, int z, byte level, int amount)[] transferTargets =
        new (Chunk, int, int, int, byte, int)[4];
    private readonly bool[] scanVisited = new bool[17 * 17];
    private readonly (int x, int z, int distance, int firstDirection)[] scanQueue =
        new (int, int, int, int)[17 * 17];
    private int sourceIndex;
    private bool sourceTurn;
    private bool sourceConfigurationErrorReported;

    private static readonly Unity.Profiling.ProfilerMarker StepMarker =
        new Unity.Profiling.ProfilerMarker("LiquidSimulator.Step");

    private float timer;
    private VoxelWorld world;

    private static readonly Vector3Int[] neighborOffsets = new Vector3Int[]
    {
        new Vector3Int(1, 0, 0), new Vector3Int(-1, 0, 0),
        new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1)
    };

    private static readonly Vector3Int[] MeshNeighbors =
    {
        Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down,
        Vector3Int.forward, Vector3Int.back
    };

    private void MarkMeshDirty(Chunk chunk, int x, int y, int z)
    {
        dirtyChunks.Add(chunk);
        foreach (Vector3Int direction in MeshNeighbors)
        {
            if ((direction.x > 0 && x != chunk.Size - 1) || (direction.x < 0 && x != 0) ||
                (direction.y > 0 && y != chunk.Size - 1) || (direction.y < 0 && y != 0) ||
                (direction.z > 0 && z != chunk.Size - 1) || (direction.z < 0 && z != 0)) continue;
            Vector3Int coordinate = chunk.chunkCoord + direction;
            Chunk neighbor = world.GetChunkByCoord(coordinate.x, coordinate.y, coordinate.z);
            if (neighbor != null) dirtyChunks.Add(neighbor);
        }

        if (y != 0) return;
        if (x == 0) AddDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.left);
        else if (x == chunk.Size - 1) AddDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.right);
        if (z == 0) AddDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.back);
        else if (z == chunk.Size - 1) AddDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.forward);
    }

    private void AddDiagonalMeshNeighbor(Chunk chunk, Vector3Int direction)
    {
        Vector3Int coord = chunk.chunkCoord + direction;
        Chunk neighbor = world.GetChunkByCoord(coord.x, coord.y, coord.z);
        if (neighbor != null) dirtyChunks.Add(neighbor);
    }

    private void Awake()
    {
        Instance = this;
    }

    private void Start()
    {
        world = FindFirstObjectByType<VoxelWorld>();
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    private void Update()
    {
        if (world == null || world.IsGenerating || world.IsPlayerSpawnPending ||
            GameModeController.IsWorldPauseOpen || SimulationClock.Instance == null || flowSpeed <= 0f) return;
        float delta = SimulationClock.Instance.SimulationDeltaTime;
        if (delta <= 0f) return;
        float interval = 1f / flowSpeed;
        timer = Mathf.Min(timer + delta, interval * 2f);
        if (timer >= interval)
        {
            isRunningUpdate = true;
            try
            {
                using (StepMarker.Auto()) SimulateStep();
            }
            finally
            {
                isRunningUpdate = false;
            }

            timer -= interval;
        }
    }

    // --- SOURCE API ---
    public void ResetWorldState()
    {
        activeNodes.Clear();
        activeUnique.Clear();
        dirtyChunks.Clear();
        waterSources.Clear();
        sourceUnique.Clear();
        timer = 0f;
        sourceIndex = 0;
        sourceTurn = false;
        sourceConfigurationErrorReported = false;
    }

    public void RegisterLoadedChunk(Chunk chunk)
    {
        if (world == null) world = chunk.world;
        int size = chunk.Size;
        for (int y = 0; y < size; y++)
        for (int z = 0; z < size; z++)
        for (int x = 0; x < size; x++)
        {
            BlockData block = chunk.GetBlock(x, y, z);
            if (block != null && block.isWaterSource) AddSource(chunk, x, y, z);
            if (block != null && block.isLiquid && chunk.GetFluidLevel(x, y, z) > 0)
            {
                AddToInbox(chunk, x, y, z, 0);
                QueueLoadedLiquidDiagonalMeshes(chunk, x, y, z);
            }
        }

        foreach (Vector3Int direction in MeshNeighbors)
        {
            Vector3Int coord = chunk.chunkCoord + direction;
            Chunk neighbor = world != null ? world.GetChunkByCoord(coord.x, coord.y, coord.z) : null;
            if (neighbor == null) continue;
            for (int a = 0; a < size; a++)
            for (int b = 0; b < size; b++)
            {
                int nx = direction.x != 0 ? (direction.x > 0 ? 0 : size - 1) : a;
                int ny = direction.y != 0 ? (direction.y > 0 ? 0 : size - 1) : (direction.x != 0 ? a : b);
                int nz = direction.z != 0 ? (direction.z > 0 ? 0 : size - 1) : b;
                BlockData block = neighbor.GetBlock(nx, ny, nz);
                if (block != null && block.isLiquid && neighbor.GetFluidLevel(nx, ny, nz) > 0)
                    AddToInbox(neighbor, nx, ny, nz, 0);
            }
        }
    }

    public void UnregisterChunk(Chunk chunk)
    {
        int size = chunk.Size;
        for (int z = 0; z < size; z++)
        for (int x = 0; x < size; x++)
        {
            if (x != 0 && x != size - 1 && z != 0 && z != size - 1) continue;
            BlockData block = chunk.GetBlock(x, 0, z);
            if (block != null && block.isLiquid) QueueLoadedLiquidDiagonalMeshes(chunk, x, 0, z);
        }

        int count = activeNodes.Count;
        while (count-- > 0)
        {
            LiquidNode node = activeNodes.Dequeue();
            if (node.c == chunk) activeUnique.Remove((node.c, node.x, node.y, node.z));
            else activeNodes.Enqueue(node);
        }

        for (int i = waterSources.Count - 1; i >= 0; i--)
        {
            SourceNode source = waterSources[i];
            if (source.c == chunk) RemoveSource(chunk, source.x, source.y, source.z);
        }
        dirtyChunks.Remove(chunk);
    }

    private void QueueLoadedLiquidDiagonalMeshes(Chunk chunk, int x, int y, int z)
    {
        if (world == null || y != 0) return;
        if (x == 0) QueueDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.left);
        else if (x == chunk.Size - 1) QueueDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.right);
        if (z == 0) QueueDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.back);
        else if (z == chunk.Size - 1) QueueDiagonalMeshNeighbor(chunk, Vector3Int.down + Vector3Int.forward);
    }

    private void QueueDiagonalMeshNeighbor(Chunk chunk, Vector3Int direction)
    {
        Vector3Int coord = chunk.chunkCoord + direction;
        Chunk neighbor = world.GetChunkByCoord(coord.x, coord.y, coord.z);
        if (neighbor != null) world.QueueSimulationMesh(neighbor);
    }

    public void AddSource(Chunk c, int x, int y, int z)
    {
        if (c == null || !sourceUnique.Add((c, x, y, z))) return;
        waterSources.Add(new SourceNode { c = c, x = x, y = y, z = z });
    }

    public void RemoveSource(Chunk c, int x, int y, int z)
    {
        var key = (c, x, y, z);
        if (!sourceUnique.Remove(key)) return;

        for (int i = 0; i < waterSources.Count; i++)
        {
            SourceNode source = waterSources[i];
            if (source.c != c || source.x != x || source.y != y || source.z != z) continue;

            waterSources.RemoveAt(i);
            if (i < sourceIndex) sourceIndex--;
            if (sourceIndex >= waterSources.Count) sourceIndex = 0;
            return;
        }
    }

    private void ProcessSources(int limit)
    {
        if (limit <= 0 || waterSources.Count == 0) return;
        if (waterReference == null || !waterReference.isLiquid || waterReference.isWaterSource ||
            BlockManager.Instance == null || BlockManager.Instance.GetBlockId(waterReference) == 0)
        {
            if (!sourceConfigurationErrorReported)
            {
                Debug.LogError("Water sources require waterReference to be a registered liquid block that is not a source.", this);
                sourceConfigurationErrorReported = true;
            }
            return;
        }
        sourceConfigurationErrorReported = false;
        int remaining = Mathf.Min(limit, waterSources.Count);
        while (remaining-- > 0 && waterSources.Count > 0)
        {
            if (sourceIndex >= waterSources.Count) sourceIndex = 0;
            var s = waterSources[sourceIndex];
            if (s.c == null)
            {
                sourceUnique.Remove((s.c, s.x, s.y, s.z));
                waterSources.RemoveAt(sourceIndex);
                if (sourceIndex >= waterSources.Count) sourceIndex = 0;
                continue;
            }

            sourceIndex++;

            if (FillFromSource(s.c, s.x, s.y - 1, s.z)) continue;
            foreach (Vector3Int direction in neighborOffsets)
                FillFromSource(s.c, s.x + direction.x, s.y, s.z + direction.z);
        }
    }

    private bool FillFromSource(Chunk sourceChunk, int x, int y, int z)
    {
        if (!GetNeighborBlock(sourceChunk, x, y, z, out Chunk target, out int tx, out int ty, out int tz))
            return false;
        BlockData block = target.GetBlock(tx, ty, tz);
        if (block != null && (!block.isLiquid || block.isWaterSource)) return false;
        if (block != null && target.GetFluidLevel(tx, ty, tz) == 255) return false;
        if (block == null) target.SetBlock(tx, ty, tz, waterReference, true);
        target.SetFluidLevel(tx, ty, tz, 255);
        WakeUpArea(target, tx, ty, tz);
        MarkMeshDirty(target, tx, ty, tz);
        return true;
    }

    public void WakeUpArea(Chunk chunk, int x, int y, int z)
    {
        // Safety: If generating, do not process wake ups
        if (world != null && world.IsGenerating) return;

        short bodyID = chunk.GetBodyID(x, y, z);
        if (bodyID != -1) chunk.SetBodyID(x, y, z, -1);
        AddToInbox(chunk, x, y, z, 0);
        WakeNeighborsInternalInInbox(chunk, x, y, z);
    }

    public void WakeForTerrainChange(Chunk chunk, int x, int y, int z)
    {
        if (world != null && world.IsGenerating) return;
        WakeUpArea(chunk, x, y, z);
        int radius = Mathf.Clamp(scanRadius, 0, 8);
        for (int dx = -radius; dx <= radius; dx++)
        for (int dz = -radius; dz <= radius; dz++)
        {
            if (Mathf.Abs(dx) + Mathf.Abs(dz) > radius) continue;
            for (int dy = 0; dy <= 1; dy++)
            {
                if (!GetNeighborBlock(chunk, x + dx, y + dy, z + dz, out Chunk target,
                        out int tx, out int ty, out int tz)) continue;
                BlockData block = target.GetBlock(tx, ty, tz);
                if (block != null && block.isLiquid && target.GetFluidLevel(tx, ty, tz) > 0)
                    AddToInbox(target, tx, ty, tz, 0);
            }
        }
    }

    private void WakeNeighborsInternalInInbox(Chunk c, int x, int y, int z)
    {
        AddToInbox(c, x + 1, y, z, 0);
        AddToInbox(c, x - 1, y, z, 0);
        AddToInbox(c, x, y + 1, z, 0);
        AddToInbox(c, x, y - 1, z, 0);
        AddToInbox(c, x, y, z + 1, 0);
        AddToInbox(c, x, y, z - 1, 0);
    }

    public void AddToSimulation(Chunk c, int x, int y, int z)
    {
        AddToInbox(c, x, y, z, 0);
    }

    private void AddToInbox(Chunk c, int x, int y, int z, int moves)
    {
        if (GetNeighborBlock(c, x, y, z, out Chunk targetC, out int tx, out int ty, out int tz))
        {
            short bID = targetC.GetBodyID(tx, ty, tz);
            if (bID != -1) targetC.SetBodyID(tx, ty, tz, -1);

            if (activeUnique.Add((targetC, tx, ty, tz)))
            {
                activeNodes.Enqueue(new LiquidNode { c = targetC, x = tx, y = ty, z = tz, moves = moves });
            }
        }
    }

    private void SimulateStep()
    {
        dirtyChunks.Clear();
        int budget = Mathf.Max(1, maxUpdatesPerFrame);
        sourceTurn = !sourceTurn;
        int sourceBudget = waterSources.Count == 0
            ? 0
            : Mathf.Min(waterSources.Count, budget == 1 ? (sourceTurn ? 1 : 0) : budget / 2);
        ProcessSources(sourceBudget);
        int remaining = Mathf.Min(activeNodes.Count, budget - sourceBudget);
        while (remaining-- > 0)
        {
            var node = activeNodes.Dequeue();
            activeUnique.Remove((node.c, node.x, node.y, node.z));
            if (node.c == null) continue;

            if (Flow(node.c, node.x, node.y, node.z, node.moves)) MarkMeshDirty(node.c, node.x, node.y, node.z);
        }

        foreach (var c in dirtyChunks)
            if (c != null)
                world.QueueSimulationMesh(c);
    }

    private bool Flow(Chunk chunk, int x, int y, int z, int currentMoves)
    {
        byte myLevel = chunk.GetFluidLevel(x, y, z);
        BlockData block = chunk.GetBlock(x, y, z);
        if (block == null || !block.isLiquid || block.isWaterSource || myLevel <= 0) return false;

        bool changed = false;
        bool stillActive = false;

        // 0. EVAPORATION
        if (enableDropletEvaporation && myLevel < dropletThreshold && currentMoves > maxMovesBeforeDeath)
        {
            chunk.SetBlock(x, y, z, null, true);
            chunk.SetFluidLevel(x, y, z, 0);
            WakeNeighborsInternal(chunk, x, y, z);
            return true;
        }

        // 1. GRAVITY
        {
            if (GetNeighborBlock(chunk, x, y - 1, z, out Chunk belowC, out int bx, out int by, out int bz))
            {
                BlockData below = belowC.GetBlock(bx, by, bz);
                byte levelBelow = (below == null) ? (byte)0 : belowC.GetFluidLevel(bx, by, bz);
                int spaceBelow = (below == null || (below.isLiquid && !below.isWaterSource)) ? (255 - levelBelow) : 0;
                if (below != null && !below.isLiquid) spaceBelow = 0;

                if (spaceBelow > 0)
                {
                    byte moveAmount = (byte)Mathf.Min(myLevel, spaceBelow);
                    if (moveAmount > 0)
                    {
                        if (below == null) belowC.SetBlock(bx, by, bz, waterReference ?? block, true);

                        belowC.SetFluidLevel(bx, by, bz, (byte)(levelBelow + moveAmount));
                        myLevel -= moveAmount;
                        chunk.SetFluidLevel(x, y, z, myLevel);

                        AddToInbox(belowC, bx, by, bz, 0);
                        MarkMeshDirty(belowC, bx, by, bz);

                        WakeNeighborsInternal(chunk, x, y, z);
                        changed = true;
                        stillActive = true;

                        if (myLevel == 0)
                        {
                            chunk.SetBlock(x, y, z, null, true);
                            return true;
                        }
                    }
                }
            }
        }

        // 2. SIDEWAYS
        if (myLevel > 0)
        {
            int prioritizedIndex = -1;
            if (scanRadius > 0) prioritizedIndex = ScanForElevationDrop(chunk, x, y, z);

            Vector3Int smartVector = Vector3Int.zero;
            if (prioritizedIndex != -1)
            {
                if (prioritizedIndex == 0) smartVector = new Vector3Int(1, 0, 0);
                if (prioritizedIndex == 1) smartVector = new Vector3Int(-1, 0, 0);
                if (prioritizedIndex == 2) smartVector = new Vector3Int(0, 0, 1);
                if (prioritizedIndex == 3) smartVector = new Vector3Int(0, 0, -1);
            }

            // Plan transfers against one snapshot of the neighbors before publishing changes.
            int targetCount = 0;
            int plannedLevel = myLevel;
            int start = (int)((uint)(x + z + y + chunk.chunkCoord.x + chunk.chunkCoord.z) % 4);
            for (int direction = prioritizedIndex != -1 ? -1 : 0; direction < neighborOffsets.Length; direction++)
            {
                Vector3Int offset = direction == -1 ? smartVector : neighborOffsets[(start + direction) % 4];
                if (direction >= 0 && offset == smartVector) continue;
                if (plannedLevel == 0 || (direction >= 0 && plannedLevel <= minLiquidLevel)) break;

                if (GetNeighborBlock(chunk, x + offset.x, y, z + offset.z, out Chunk nChunk, out int nX, out int nY,
                        out int nZ))
                {
                    BlockData nBlock = nChunk.GetBlock(nX, nY, nZ);

                    if (nBlock == null || (nBlock.isLiquid && !nBlock.isWaterSource))
                    {
                        byte nLevel = (nBlock == null) ? (byte)0 : nChunk.GetFluidLevel(nX, nY, nZ);
                        bool towardDrop = direction == -1;
                        if ((towardDrop && nLevel < 255) || (!towardDrop && plannedLevel > nLevel + 1))
                        {
                            int flowAmt = towardDrop
                                ? Mathf.Min(plannedLevel, 255 - nLevel)
                                : (plannedLevel - nLevel) / 2;
                            transferTargets[targetCount++] = (nChunk, nX, nY, nZ, nLevel, flowAmt);
                            plannedLevel -= flowAmt;
                        }
                    }
                }
            }

            for (int i = 0; i < targetCount; i++)
            {
                var target = transferTargets[i];
                transferTargets[i] = default;
                if (target.chunk.GetBlock(target.x, target.y, target.z) == null)
                    target.chunk.SetBlock(target.x, target.y, target.z, waterReference ?? block, true);
                target.chunk.SetFluidLevel(target.x, target.y, target.z, (byte)(target.level + target.amount));
                AddToInbox(target.chunk, target.x, target.y, target.z, currentMoves + 1);
                MarkMeshDirty(target.chunk, target.x, target.y, target.z);
            }
            if (targetCount > 0)
            {
                myLevel = (byte)plannedLevel;
                chunk.SetFluidLevel(x, y, z, myLevel);
                WakeNeighborsInternal(chunk, x, y, z);
                changed = true;
                stillActive = true;
            }
        }

        if (chunk.GetFluidLevel(x, y, z) == 0)
        {
            chunk.SetBlock(x, y, z, null, true);
            chunk.SetFluidLevel(x, y, z, 0);
            WakeNeighborsInternal(chunk, x, y, z);
            changed = true;
            stillActive = false;
        }

        if (stillActive || changed) AddToInbox(chunk, x, y, z, currentMoves);
        return changed;
    }

    private void WakeNeighborsInternal(Chunk c, int x, int y, int z)
    {
        WakeNeighborsInternalInInbox(c, x, y, z);
    }

    private int ScanForElevationDrop(Chunk originChunk, int startX, int startY, int startZ)
    {
        int radius = Mathf.Clamp(scanRadius, 0, 8);
        if (radius == 0 || originChunk.chunkCoord.y * originChunk.Size + startY <= 0) return -1;
        System.Array.Clear(scanVisited, 0, scanVisited.Length);
        const int stride = 17;
        int head = 0, tail = 0;
        scanVisited[8 + 8 * stride] = true;
        scanQueue[tail++] = (0, 0, 0, -1);
        while (head < tail)
        {
            var current = scanQueue[head++];
            if (current.distance >= radius) continue;
            for (int direction = 0; direction < neighborOffsets.Length; direction++)
            {
                Vector3Int offset = neighborOffsets[direction];
                int x = current.x + offset.x, z = current.z + offset.z;
                int index = x + 8 + (z + 8) * stride;
                if (scanVisited[index]) continue;
                scanVisited[index] = true;
                if (!GetNeighborBlock(originChunk, startX + x, startY, startZ + z, out Chunk sameChunk,
                        out int sx, out int sy, out int sz)) continue;
                BlockData atHeight = sameChunk.GetBlock(sx, sy, sz);
                if (atHeight != null && (!atHeight.isLiquid || atHeight.isWaterSource)) continue;

                int firstDirection = current.firstDirection < 0 ? direction : current.firstDirection;
                if (GetNeighborBlock(originChunk, startX + x, startY - 1, startZ + z, out Chunk belowChunk,
                        out int bx, out int by, out int bz))
                {
                    BlockData below = belowChunk.GetBlock(bx, by, bz);
                    if (below == null || (below.isLiquid && !below.isWaterSource &&
                                          belowChunk.GetFluidLevel(bx, by, bz) < 255))
                        return firstDirection;
                }
                scanQueue[tail++] = (x, z, current.distance + 1, firstDirection);
            }
        }
        return -1;
    }

    private bool GetNeighborBlock(Chunk currentChunk, int x, int y, int z, out Chunk targetChunk, out int targetX,
        out int targetY, out int targetZ)
    {
        targetChunk = currentChunk;
        targetX = x;
        targetY = y;
        targetZ = z;
        if (currentChunk == null) return false;
        int size = currentChunk.Size;
        int worldY = currentChunk.chunkCoord.y * size + y;
        if (worldY < 0 || worldY >= Chunk.WORLD_HEIGHT) return false;
        if (x >= 0 && x < size && y >= 0 && y < size && z >= 0 && z < size) return true;

        Vector3Int currentCoord = currentChunk.chunkCoord;
        int dx = Mathf.FloorToInt((float)x / size);
        int dy = Mathf.FloorToInt((float)y / size);
        int dz = Mathf.FloorToInt((float)z / size);
        targetX = x - dx * size;
        targetY = y - dy * size;
        targetZ = z - dz * size;

        if (world != null)
        {
            targetChunk = world.GetChunkByCoord(currentCoord.x + dx, currentCoord.y + dy, currentCoord.z + dz);
            return targetChunk != null;
        }

        return false;
    }
}