using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

public class WaterPoolGenerationTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private GameObject root;
    private BlockManager previousManager;
    private VoxelWorld world;
    private VoxelBiomeSO biome;
    private BlockData water;

    private static object Invoke(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, PrivateInstance).Invoke(target, args);

    private void SetField(string name, object value) =>
        typeof(VoxelWorld).GetField(name, PrivateInstance).SetValue(world, value);

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Water pool tests");
        root.SetActive(false);
        var manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        Invoke(manager, "InitializeRegistry");
        water = Resources.Load<BlockData>("Blocks/Water");
        Assert.That(manager.GetBlockId(water), Is.Not.Zero);
        world = root.AddComponent<VoxelWorld>();
        biome = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        biome.baseHeight = 64;
        biome.baseHeightVariance = biome.terrainAmplitude = biome.terrainAmplitudeVariance = 0;
        biome.surfaceBlock = Resources.Load<BlockData>("Blocks/Grass");
        biome.subSurfaceBlock = Resources.Load<BlockData>("Blocks/Dirt");
        world.biomes = new[] { biome };
        world.bedrockBlock = Resources.Load<BlockData>("Blocks/BedRock");
        world.globalHeightOffset = world.globalAmplitude = 0;
        world.generateOres = false;
        world.generateCaves = false;
        SetField("seedOffset", 12345);
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(biome);
        BlockManager.Instance = previousManager;
    }

    private (int x, int z, int level) FindPool()
    {
        for (int cx = -2; cx <= 2; cx++)
        for (int cz = -2; cz <= 2; cz++)
        {
            var pools = (IList)Invoke(world, "GetWaterPools", cx * 48, cz * 48, 48, 0, 255);
            if (pools.Count == 0) continue;
            object pool = pools[0];
            Type type = pool.GetType();
            return ((int)type.GetField("x").GetValue(pool), (int)type.GetField("z").GetValue(pool),
                (int)type.GetField("level").GetValue(pool));
        }
        Assert.Fail("Expected a pool on flat terrain.");
        return default;
    }

    private Chunk Generate(Vector3Int coord)
    {
        Invoke(world, "CreateChunkObject", coord);
        Invoke(world, "GenerateChunkTerrainData", coord);
        return world.GetChunkByCoord(coord.x, coord.y, coord.z);
    }

    private BlockData GenerateBlock(int x, int y, int z, int size, out byte fluid)
    {
        int cx = Mathf.FloorToInt((float)x / size);
        int cy = Mathf.FloorToInt((float)y / size);
        int cz = Mathf.FloorToInt((float)z / size);
        Chunk chunk = world.GetChunkByCoord(cx, cy, cz) ?? Generate(new Vector3Int(cx, cy, cz));
        fluid = chunk.GetFluidLevel(x - cx * size, y - cy * size, z - cz * size);
        return chunk.GetBlock(x - cx * size, y - cy * size, z - cz * size);
    }

    [Test]
    public void PoolsAreFullContainedAndProtectedFromSurfaceCaves()
    {
        var pool = FindPool();
        world.generateCaves = true;
        world.generateCaverns = true;
        world.generateThinTunnels = false;
        world.caveThreshold = 0;
        world.caveMinY = world.caveSurfaceDepth = 0;
        int waterCount = 0;
        bool asymmetric = false, shallow = false;
        for (int dx = -6; dx <= 6; dx++)
        for (int dz = -6; dz <= 6; dz++)
        {
            int x = pool.x + dx, z = pool.z + dz;
            BlockData block = GenerateBlock(x, pool.level, z, 8, out byte fluid);
            bool isWater = block == water;
            bool oppositeIsWater = GenerateBlock(pool.x - dx, pool.level, pool.z - dz, 8, out _) == water;
            asymmetric |= isWater != oppositeIsWater;
            if (isWater)
            {
                waterCount++;
                Assert.That(fluid, Is.EqualTo(255));
                int depth = 1;
                while (GenerateBlock(x, pool.level - depth, z, 8, out _) == water) depth++;
                Assert.That(depth, Is.InRange(1, 3));
                shallow |= depth == 1;
                Assert.That(GenerateBlock(x, pool.level - depth, z, 8, out _), Is.Not.Null);
                for (int y = pool.level - depth + 1; y <= pool.level; y++)
                {
                    Assert.That(GenerateBlock(x, y, z, 8, out byte level), Is.SameAs(water));
                    Assert.That(level, Is.EqualTo(255));
                    foreach (Vector3Int direction in new[] { Vector3Int.left, Vector3Int.right,
                                 Vector3Int.forward, Vector3Int.back })
                        Assert.That(GenerateBlock(x + direction.x, y, z + direction.z, 8, out _), Is.Not.Null,
                            "Water must not drain sideways into caves.");
                }
            }
        }
        Assert.That(waterCount, Is.GreaterThanOrEqualTo(20));
        Assert.That(asymmetric, Is.True, "The shoreline should not be centrally symmetric.");
        Assert.That(shallow, Is.True, "The pool should have shallow edges.");
        Assert.That(GenerateBlock(pool.x, pool.level - 2, pool.z, 8, out _), Is.SameAs(water));
        Assert.That(GenerateBlock(pool.x, pool.level - 3, pool.z, 8, out _), Is.Not.Null);
    }

    [Test]
    public void PoolsAreIndependentOfChunkSizeAndSavedWaterPersists()
    {
        var pool = FindPool();
        SetField("runtimeChunkSize", 16);
        int cx = Mathf.FloorToInt((float)pool.x / 16);
        int cz = Mathf.FloorToInt((float)pool.z / 16);
        int upperY = pool.level / 16;
        Chunk large = Generate(new Vector3Int(cx, upperY, cz));
        Chunk.ChunkSaveData saved = large.GetSaveData();
        Chunk.ChunkSaveData lower = Generate(new Vector3Int(cx, upperY - 1, cz)).GetSaveData();
        SetField("runtimeChunkSize", 8);
        for (int x = 0; x < 16; x++)
        for (int z = 0; z < 16; z++)
        for (int y = pool.level - 3; y <= pool.level; y++)
        {
            BlockData actual = GenerateBlock(cx * 16 + x, y, cz * 16 + z, 8, out byte fluid);
            Chunk.ChunkSaveData expected = y / 16 == upperY ? saved : lower;
            int index = x + 16 * (z + 16 * (y % 16));
            Assert.That(actual, Is.SameAs(BlockManager.Instance.GetBlockData(expected.blocks[index])));
            Assert.That(fluid, Is.EqualTo(expected.fluidLevels[index]));
        }
        large.LoadSaveData(saved);
        Assert.That(large.GetBlock(pool.x - cx * 16, pool.level % 16, pool.z - cz * 16), Is.SameAs(water));
        Assert.That(large.GetFluidLevel(pool.x - cx * 16, pool.level % 16, pool.z - cz * 16), Is.EqualTo(255));
    }

    [Test]
    public void PoolsCanBeDisabledAndAreSeeded()
    {
        var first = FindPool();
        Assert.That(FindPool(), Is.EqualTo(first));
        SetField("seedOffset", 12346);
        Assert.That(FindPool(), Is.Not.EqualTo(first));
        world.generateWaterPools = false;
        var pools = (IList)Invoke(world, "GetWaterPools", -96, -96, 192, 0, 255);
        Assert.That(pools, Is.Empty);
    }
}
