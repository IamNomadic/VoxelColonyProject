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
    private int nextChunk;
    private static readonly ProfilerMarker TickMarker = new ProfilerMarker("VoxelTickManager.RandomTickSlice");

    void Awake()
    {
        Instance = this;
    }

    void Start()
    {
        if (world == null) world = FindObjectOfType<VoxelWorld>();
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
                if (chunk != null && chunk.HasBlocks && chunk.MeshRevision > 0) tickChunks.Add(chunk);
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
            if (chunk != null && chunk.HasBlocks &&
                world.GetChunkByCoord(chunk.chunkCoord.x, chunk.chunkCoord.y, chunk.chunkCoord.z) == chunk)
            {
                for (int i = 0; i < randomTicksPerChunk; i++)
                {
                    int x = Random.Range(0, chunk.Size);
                    int y = Random.Range(0, chunk.Size);
                    int z = Random.Range(0, chunk.Size);
                    byte id = chunk.GetBlockID(x, y, z);
                    if (id == 0) continue;

                    BlockData block = manager.GetBlockData(id);
                    if (block != null && block.isGrowable) AttemptGrowth(chunk, x, y, z, block);
                }
            }
            if (tickBudget.Elapsed.TotalMilliseconds >= budget) break;
        }

        if (nextChunk == tickChunks.Count)
        {
            tickChunks.Clear();
            nextChunk = 0;
        }
    }

    void AttemptGrowth(Chunk chunk, int lx, int ly, int lz, BlockData plant)
    {
        // Convert to absolute world coordinates
        int wx = chunk.chunkCoord.x * chunk.Size + lx;
        int wy = chunk.chunkCoord.y * chunk.Size + ly;
        int wz = chunk.chunkCoord.z * chunk.Size + lz;

        // Roll probability
        if (Random.value > plant.growthChance) return;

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
                    world.ModifyBlock(new Vector3(wx, currentY + 1, wz), plant);
                }
            }
        }
    }
}