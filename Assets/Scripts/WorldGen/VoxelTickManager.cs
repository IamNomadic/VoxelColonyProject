using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;

public class VoxelTickManager : MonoBehaviour
{
    public static VoxelTickManager Instance;

    public VoxelWorld world;

    [Header("Tick Settings")]
    [Tooltip("Number of random blocks ticked per active chunk every tick cycle. Higher = faster growth.")]
    public int randomTicksPerChunk = 3;
    [Tooltip("How often (in simulation seconds) the tick cycle runs.")]
    public float tickRate = 1.0f;
    [Min(0.1f)]
    [Tooltip("Approximate main-thread time available each frame for random block ticks.")]
    public float maxTickMsPerFrame = 2f;

    private float timer;
    private readonly List<Chunk> tickChunks = new List<Chunk>();
    private readonly System.Diagnostics.Stopwatch tickBudget = new System.Diagnostics.Stopwatch();
    private readonly HashSet<Vector3Int> leafVisited = new HashSet<Vector3Int>();
    private readonly Queue<(Vector3Int cell, int distance)> leafPending = new Queue<(Vector3Int cell, int distance)>();
    private int nextChunk;
    private static readonly ProfilerMarker TickMarker = new ProfilerMarker("VoxelTickManager.RandomTickSlice");
    private static readonly ProfilerMarker LeafDecayMarker = new ProfilerMarker("VoxelTickManager.LeafDecay");
    public int EligibleChunkCount { get; private set; }
    public int LastCycleSampleCount { get; private set; }
    private int cycleSampleCount;

    void Awake()
    {
        Instance = this;
    }

    void Start()
    {
        if (world == null) world = FindFirstObjectByType<VoxelWorld>();
    }

    void Update()
    {
        if (world == null || world.IsGenerating) return;
        if (world.IsPlayerSpawnPending)
        {
            tickChunks.Clear();
            nextChunk = 0;
            timer = 0f;
            return;
        }

        if (SimulationClock.Instance == null || BlockManager.Instance == null) return;
        float delta = SimulationClock.Instance.SimulationDeltaTime;
        if (delta <= 0f) return;
        timer += delta;
        if (tickChunks.Count == 0)
        {
            if (timer < tickRate) return;
            timer = 0f;
            foreach (var chunk in world.ActiveChunks)
                if (chunk != null && chunk.HasTickingBlocks && chunk.MeshRevision > 0) tickChunks.Add(chunk);
            EligibleChunkCount = tickChunks.Count;
            cycleSampleCount = 0;
        }

        using (TickMarker.Auto()) DoRandomTickSlice(BlockManager.Instance);
    }

    void DoRandomTickSlice(BlockManager manager)
    {
        tickBudget.Restart();
        float budget = Mathf.Max(0.1f, maxTickMsPerFrame);
        while (nextChunk < tickChunks.Count)
        {
            Chunk chunk = tickChunks[nextChunk++];
            if (chunk != null && chunk.HasTickingBlocks &&
                world.GetChunkByCoord(chunk.chunkCoord.x, chunk.chunkCoord.y, chunk.chunkCoord.z) == chunk)
            {
                for (int i = 0; i < randomTicksPerChunk; i++)
                {
                    cycleSampleCount++;
                    int x = Random.Range(0, chunk.Size);
                    int y = Random.Range(0, chunk.Size);
                    int z = Random.Range(0, chunk.Size);
                    byte id = chunk.GetBlockID(x, y, z);
                    if (id == 0) continue;

                    BlockData block = manager.GetBlockData(id);
                    if (block == null) continue;
                    if (block.isGrowable) AttemptGrowth(chunk, x, y, z, block);
                    if (block.grassDirt != null)
                        AttemptGrassTick(chunk.chunkCoord * chunk.Size + new Vector3Int(x, y, z), block);
                    if (block.isTreeLeaf && chunk.GetBlockOrigin(x, y, z) == BlockOrigin.Natural)
                    {
                        using (LeafDecayMarker.Auto())
                            AttemptLeafDecay(chunk.chunkCoord * chunk.Size + new Vector3Int(x, y, z));
                    }
                }
            }
            if (tickBudget.Elapsed.TotalMilliseconds >= budget) break;
        }

        if (nextChunk == tickChunks.Count)
        {
            LastCycleSampleCount = cycleSampleCount;
            tickChunks.Clear();
            nextChunk = 0;
        }
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    private static readonly Vector3Int[] LeafNeighbors =
    {
        Vector3Int.up, Vector3Int.down, Vector3Int.left, Vector3Int.right,
        Vector3Int.forward, Vector3Int.back
    };

    private bool TryGetGrassCover(Vector3Int cell, out bool covered)
    {
        covered = false;
        Vector3Int above = cell + Vector3Int.up;
        if (above.y >= Chunk.WORLD_HEIGHT) return true;
        if (!world.IsBlockPositionLoaded(above)) return false;
        BlockData block = world.GetBlock(above);
        covered = WorldTileLighting.BlocksLight(block) || (block != null && block.isLiquid);
        return true;
    }

    private void AttemptGrassTick(Vector3Int cell, BlockData grass)
    {
        if (!world.IsBlockPositionLoaded(cell) || world.GetBlock(cell) != grass ||
            !TryGetGrassCover(cell, out bool covered)) return;
        if (covered)
        {
            world.ModifyBlock(cell, grass.grassDirt, world.GetBlockOrigin(cell));
            return;
        }

        var target = cell + new Vector3Int(Random.Range(-1, 2), Random.Range(-1, 2), Random.Range(-1, 2));
        TrySpreadGrass(cell, target, grass);
    }

    private void TrySpreadGrass(Vector3Int source, Vector3Int target, BlockData grass)
    {
        if (!world.IsBlockPositionLoaded(source) || world.GetBlock(source) != grass ||
            !TryGetGrassCover(source, out bool sourceCovered) || sourceCovered ||
            !world.IsBlockPositionLoaded(target) || world.GetBlock(target) != grass.grassDirt ||
            !TryGetGrassCover(target, out bool targetCovered) || targetCovered) return;
        world.ModifyBlock(target, grass, world.GetBlockOrigin(target));
    }

    private void AttemptLeafDecay(Vector3Int start)
    {
        var leaf = world.GetBlock(start);
        if (leaf == null || !leaf.isTreeLeaf || world.GetBlockOrigin(start) != BlockOrigin.Natural) return;
        const int supportDistance = 6;
        leafVisited.Clear();
        leafPending.Clear();
        leafVisited.Add(start);
        leafPending.Enqueue((start, 0));
        bool incomplete = false;
        while (leafPending.Count > 0)
        {
            var entry = leafPending.Dequeue();
            if (entry.distance == supportDistance) continue;
            foreach (var direction in LeafNeighbors)
            {
                var next = entry.cell + direction;
                if (next.y < 0 || next.y >= Chunk.WORLD_HEIGHT || !leafVisited.Add(next)) continue;
                if (!world.IsBlockPositionLoaded(next))
                {
                    incomplete = true;
                    continue;
                }
                var block = world.GetBlock(next);
                if (block == null || !block.isTreePart) continue;
                if (!block.isTreeLeaf) return;
                leafPending.Enqueue((next, entry.distance + 1));
            }
        }
        if (!incomplete) world.ModifyBlock(start, null, BlockOrigin.Natural);
    }

    void AttemptGrowth(Chunk chunk, int lx, int ly, int lz, BlockData plant)
    {
        // Convert to absolute world coordinates
        int wx = chunk.chunkCoord.x * chunk.Size + lx;
        int wy = chunk.chunkCoord.y * chunk.Size + ly;
        int wz = chunk.chunkCoord.z * chunk.Size + lz;

        // Roll probability
        if (Random.value > plant.growthChance) return;

        if (plant.growsIntoBlock != null)
        {
            var cell = new Vector3Int(wx, wy, wz);
            if (!world.IsBlockPositionLoaded(cell + Vector3Int.down) ||
                (plant.growsOn != null && world.GetBlock(cell + Vector3Int.down) != plant.growsOn)) return;
            if (!world.TryModifyBlock(cell, plant.growsIntoBlock, out string error))
                Debug.LogWarning($"Crop growth failed: {error}", this);
            return;
        }

        // 1. Structure Growth (Sapling -> Tree)
        if (plant.growsIntoStructure != null)
        {
            if (plant.growsOn != null)
            {
                BlockData soil = world.GetBlock(new Vector3(wx, wy - 1, wz));
                if (soil != plant.growsOn) return;
            }

            world.TryGrowStructure(new Vector3Int(wx, wy, wz), plant.growsIntoStructure);
            return;
        }

        // 2. Stack Growth (Cactus, Sugarcane -> Vertical stacking)
        if (plant.maxGrowHeight > 0)
        {
            int currentY = wy;
            int plantHeight = 1;
            bool validSoil = false;

            while (currentY > 0)
            {
                BlockData below = world.GetBlock(new Vector3(wx, currentY - 1, wz));
                if (below == plant)
                {
                    plantHeight++;
                    currentY--;
                }
                else
                {
                    if (plant.growsOn != null) validSoil = (below == plant.growsOn);
                    else validSoil = true;
                    break;
                }
            }

            if (!validSoil) return;

            currentY = wy;
            while (currentY < Chunk.WORLD_HEIGHT - 1)
            {
                BlockData above = world.GetBlock(new Vector3(wx, currentY + 1, wz));
                if (above == plant)
                {
                    plantHeight++;
                    currentY++;
                }
                else
                {
                    break;
                }
            }

            if (plantHeight < plant.maxGrowHeight)
            {
                BlockData aboveFinal = world.GetBlock(new Vector3(wx, currentY + 1, wz));
                if (aboveFinal == null)
                {
                    world.ModifyBlock(new Vector3(wx, currentY + 1, wz), plant, BlockOrigin.Natural);
                }
            }
        }
    }
}