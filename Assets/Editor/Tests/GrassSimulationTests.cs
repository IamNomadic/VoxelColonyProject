using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public class GrassSimulationTests
{
    private GameObject root;
    private VoxelWorld world;
    private BlockManager manager;
    private BlockManager previousManager;
    private VoxelTickManager ticks;
    private BlockData grass;
    private BlockData dirt;

    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Grass test world");
        root.SetActive(false);
        manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        typeof(BlockManager).GetMethod("InitializeRegistry", PrivateInstance).Invoke(manager, null);
        world = root.AddComponent<VoxelWorld>();
        typeof(VoxelWorld).GetField("chunkDimensions", PrivateInstance)
            .SetValue(world, VoxelWorld.ChunkDimensions.Small);
        CreateChunk(Vector3Int.zero);
        ticks = root.AddComponent<VoxelTickManager>();
        ticks.world = world;
        grass = manager.FindByKey("Grass");
        dirt = manager.FindByKey("Dirt");
        Assert.That(grass.grassDirt, Is.SameAs(dirt));
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(root);
        BlockManager.Instance = previousManager;
    }

    private void CreateChunk(Vector3Int coord)
        => typeof(VoxelWorld).GetMethod("CreateChunkObject", PrivateInstance).Invoke(world, new object[] { coord });

    private void Put(Vector3Int cell, BlockData block, BlockOrigin origin = BlockOrigin.PlayerPlaced)
        => Assert.That(world.TryModifyBlock(cell, block, out string error, origin), Is.True, error);

    private void Tick(Vector3Int cell)
        => typeof(VoxelTickManager).GetMethod("AttemptGrassTick", PrivateInstance)
            .Invoke(ticks, new object[] { cell, grass });

    private void Spread(Vector3Int source, Vector3Int target)
        => typeof(VoxelTickManager).GetMethod("TrySpreadGrass", PrivateInstance)
            .Invoke(ticks, new object[] { source, target, grass });

    [TestCase("Stone", true)]
    [TestCase("Water", true)]
    [TestCase("OakLeaves", false)]
    [TestCase(null, false)]
    public void CoverDeterminesWhetherGrassTurnsToDirt(string coverKey, bool dies)
    {
        var cell = new Vector3Int(3, 2, 3);
        Put(cell, grass, BlockOrigin.PlayerPlaced);
        if (coverKey != null) Put(cell + Vector3Int.up, manager.FindByKey(coverKey));
        Tick(cell);
        Assert.That(world.GetBlock(cell), Is.SameAs(dies ? dirt : grass));
        Assert.That(world.GetBlockOrigin(cell), Is.EqualTo(BlockOrigin.PlayerPlaced));
    }

    [Test]
    public void GrassSpreadsAcrossChunkBoundariesAndPreservesDirtOrigin()
    {
        CreateChunk(Vector3Int.right);
        var source = new Vector3Int(world.ChunkSize - 1, 2, 3);
        var target = source + Vector3Int.right + Vector3Int.up;
        Put(source, grass);
        Put(target, dirt, BlockOrigin.Natural);
        Spread(source, target);
        Assert.That(world.GetBlock(target), Is.SameAs(grass));
        Assert.That(world.GetBlockOrigin(target), Is.EqualTo(BlockOrigin.Natural));
    }

    [Test]
    public void GrassDoesNotSpreadFromOrOntoCoveredSoilOrReplaceOtherBlocks()
    {
        var source = new Vector3Int(3, 2, 3);
        var target = source + Vector3Int.right;
        Put(source, grass);
        Put(target, dirt);
        Put(source + Vector3Int.up, manager.FindByKey("Stone"));
        Spread(source, target);
        Assert.That(world.GetBlock(target), Is.SameAs(dirt));
        Put(source + Vector3Int.up, null);
        Put(target + Vector3Int.up, manager.FindByKey("Stone"));
        Spread(source, target);
        Assert.That(world.GetBlock(target), Is.SameAs(dirt));
        Put(target + Vector3Int.up, null);
        Put(target, manager.FindByKey("Stone"));
        Spread(source, target);
        Assert.That(world.GetBlock(target), Is.SameAs(manager.FindByKey("Stone")));
    }

    [Test]
    public void UnloadedCoverAndTargetsAreNotTreatedAsAir()
    {
        var source = new Vector3Int(world.ChunkSize - 1, world.ChunkSize - 1, 3);
        Put(source, grass);
        Tick(source);
        Assert.That(world.GetBlock(source), Is.SameAs(grass));
        CreateChunk(Vector3Int.up);
        Spread(source, source + Vector3Int.right);
        Assert.That(world.IsBlockPositionLoaded(source + Vector3Int.right), Is.False);
        Assert.That(world.GetBlock(source), Is.SameAs(grass));
    }

    [Test]
    public void GrassMakesChunkTickableAndRestoresEligibilityFromSave()
    {
        var cell = new Vector3Int(3, 2, 3);
        var chunk = world.GetChunkByCoord(0, 0, 0);
        var eligible = typeof(Chunk).GetProperty("HasTickingBlocks", PrivateInstance);
        Assert.That(eligible.GetValue(chunk), Is.False);
        Put(cell, grass);
        Assert.That(eligible.GetValue(chunk), Is.True);
        var saved = chunk.GetSaveData();
        Put(cell, dirt);
        Assert.That(eligible.GetValue(chunk), Is.False);
        chunk.LoadSaveData(saved);
        Assert.That(eligible.GetValue(chunk), Is.True);
        Assert.That(world.GetBlock(cell), Is.SameAs(grass));
    }
}
