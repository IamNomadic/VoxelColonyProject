using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

public class OreGenerationTests
{
    private GameObject root;
    private BlockManager previousManager;
    private VoxelWorld world;
    private VoxelBiomeSO biome;
    private BlockData coal;

    private static object Invoke(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, args);

    private void SetField(string name, object value) =>
        typeof(VoxelWorld).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(world, value);

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Ore generation tests");
        root.SetActive(false);
        var manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        Invoke(manager, "InitializeRegistry");
        coal = Resources.Load<BlockData>("Ores/Coal");
        Assert.That(manager.GetBlockId(coal), Is.Not.Zero);
        world = root.AddComponent<VoxelWorld>();
        biome = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        biome.baseHeight = 60;
        biome.baseHeightVariance = biome.terrainAmplitude = biome.terrainAmplitudeVariance = 0;
        biome.surfaceBlock = Resources.Load<BlockData>("Blocks/Grass");
        biome.subSurfaceBlock = Resources.Load<BlockData>("Blocks/Dirt");
        world.biomes = new[] { biome };
        world.bedrockBlock = Resources.Load<BlockData>("Blocks/BedRock");
        world.globalHeightOffset = world.globalAmplitude = 0;
        world.generateCaves = false;
        world.generateWaterPools = false;
        SetField("seedOffset", 12345);
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(biome);
        BlockManager.Instance = previousManager;
    }

    private Chunk Generate(Vector3Int coord)
    {
        Invoke(world, "CreateChunkObject", coord);
        Invoke(world, "GenerateChunkTerrainData", coord);
        return world.GetChunkByCoord(coord.x, coord.y, coord.z);
    }

    [Test]
    public void CoalGeneratesInRockAndRespectsDepthAndToggle()
    {
        int coalCount = 0;
        for (int cx = -2; cx <= 2; cx++)
        for (int cy = 0; cy < 8; cy++)
        {
            Chunk chunk = Generate(new Vector3Int(cx, cy, 0));
            for (int x = 0; x < chunk.Size; x++)
            for (int y = 0; y < chunk.Size; y++)
            for (int z = 0; z < chunk.Size; z++)
            {
                int worldY = cy * chunk.Size + y;
                BlockData block = chunk.GetBlock(x, y, z);
                if (block == coal)
                {
                    coalCount++;
                    Assert.That(worldY, Is.InRange(4, 56));
                    Assert.That(chunk.GetBlockOrigin(x, y, z), Is.EqualTo(BlockOrigin.Natural));
                }
                if (worldY == 60) Assert.That(block, Is.SameAs(biome.surfaceBlock));
                if (worldY > 56 && worldY < 60) Assert.That(block, Is.SameAs(biome.subSurfaceBlock));
                if (worldY > 60) Assert.That(block, Is.Null);
            }
        }
        Assert.That(coalCount, Is.GreaterThan(30));
        world.generateOres = false;
        Chunk disabled = Generate(new Vector3Int(3, 1, 0));
        for (int x = 0; x < disabled.Size; x++)
        for (int y = 0; y < disabled.Size; y++)
        for (int z = 0; z < disabled.Size; z++)
            Assert.That(disabled.GetBlock(x, y, z), Is.SameAs(world.bedrockBlock));
    }

    [Test]
    public void DepositsAreIndependentOfChunkSizeAndSavedEditsSurvive()
    {
        SetField("runtimeChunkSize", 16);
        Chunk large = Generate(new Vector3Int(-1, 1, 0));
        Chunk.ChunkSaveData saved = large.GetSaveData();
        large.SetBlock(0, 0, 0, null);
        Chunk.ChunkSaveData edited = large.GetSaveData();
        var expected = new Dictionary<Vector3Int, BlockData>();
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 16; y++)
        for (int z = 0; z < 16; z++)
            expected.Add(new Vector3Int(x - 16, y + 16, z), BlockManager.Instance.GetBlockData(
                saved.blocks[x + 16 * (z + 16 * y)]));

        SetField("runtimeChunkSize", 8);
        for (int cx = -2; cx <= -1; cx++)
        for (int cy = 2; cy <= 3; cy++)
        for (int cz = 0; cz <= 1; cz++)
        {
            Chunk small = Generate(new Vector3Int(cx, cy, cz));
            for (int x = 0; x < 8; x++)
            for (int y = 0; y < 8; y++)
            for (int z = 0; z < 8; z++)
                Assert.That(small.GetBlock(x, y, z),
                    Is.SameAs(expected[new Vector3Int(cx * 8 + x, cy * 8 + y, cz * 8 + z)]));
        }
        large.LoadSaveData(edited);
        Assert.That(large.GetBlock(0, 0, 0), Is.Null);
    }

    [Test]
    public void CavesTakePrecedenceOverOre()
    {
        world.generateCaves = true;
        world.generateCaverns = true;
        world.generateThinTunnels = false;
        world.caveThreshold = 0f;
        world.caveMinY = 4;
        world.caveSurfaceDepth = 4;
        Chunk chunk = Generate(new Vector3Int(0, 1, 0));
        for (int x = 0; x < chunk.Size; x++)
        for (int y = 0; y < chunk.Size; y++)
        for (int z = 0; z < chunk.Size; z++)
            Assert.That(chunk.GetBlock(x, y, z), Is.Null);
    }

    [Test]
    public void WorldSeedChangesDepositsAndSameSeedReproducesThem()
    {
        Chunk chunk = Generate(new Vector3Int(-2, 2, 0));
        byte[] first = chunk.GetSaveData().blocks;
        Invoke(world, "GenerateChunkTerrainData", chunk.chunkCoord);
        CollectionAssert.AreEqual(first, chunk.GetSaveData().blocks);
        SetField("seedOffset", 12346);
        Invoke(world, "GenerateChunkTerrainData", chunk.chunkCoord);
        CollectionAssert.AreNotEqual(first, chunk.GetSaveData().blocks);
    }
}
