using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class RuntimePerformanceTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private GameObject root;
    private BlockManager previousManager;
    private LiquidSimulator previousLiquid;
    private BlockManager manager;
    private VoxelWorld world;
    private LiquidSimulator liquid;
    private BlockData water;
    private BlockData solid;
    private BlockData source;

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        previousLiquid = LiquidSimulator.Instance;
        root = new GameObject("Performance regression world");
        root.SetActive(false);
        manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        water = ScriptableObject.CreateInstance<BlockData>();
        water.name = "RegressionWater";
        water.isLiquid = true;
        solid = ScriptableObject.CreateInstance<BlockData>();
        solid.name = "RegressionSolid";
        source = ScriptableObject.CreateInstance<BlockData>();
        source.name = "RegressionSource";
        source.isWaterSource = true;
        Set(manager, "idToBlock", new[] { null, water, solid, source });
        var ids = (Dictionary<string, byte>)Get(manager, "nameToId");
        ids.Add(water.name, 1);
        ids.Add(solid.name, 2);
        ids.Add(source.name, 3);
        world = root.AddComponent<VoxelWorld>();
        liquid = root.AddComponent<LiquidSimulator>();
        LiquidSimulator.Instance = liquid;
        Set(liquid, "world", world);
        liquid.waterReference = water;
    }

    [TearDown]
    public void TearDown()
    {
        foreach (Chunk chunk in root.GetComponentsInChildren<Chunk>(true)) Call(chunk, "OnDestroy");
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(water);
        Object.DestroyImmediate(solid);
        Object.DestroyImmediate(source);
        BlockManager.Instance = previousManager;
        LiquidSimulator.Instance = previousLiquid;
    }

    private Chunk CreateChunk(Vector3Int coordinate)
    {
        Call(world, "CreateChunkObject", coordinate);
        return world.GetChunkByCoord(coordinate.x, coordinate.y, coordinate.z);
    }

    private void Step()
    {
        liquid.isRunningUpdate = true;
        try
        {
            Call(liquid, "SimulateStep");
        }
        finally
        {
            liquid.isRunningUpdate = false;
        }
    }

    [Test]
    public void LiquidQueueDeduplicatesAndHonorsStepBudget()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        for (int x = 0; x < chunk.Size; x++)
        {
            liquid.AddToSimulation(chunk, x, 1, 1);
            liquid.AddToSimulation(chunk, x, 1, 1);
        }

        liquid.maxUpdatesPerFrame = 2;
        Step();
        Assert.That(((ICollection)Get(liquid, "activeNodes")).Count, Is.EqualTo(chunk.Size - 2));
        liquid.ResetWorldState();
        Assert.That(((ICollection)Get(liquid, "activeNodes")).Count, Is.Zero);
        liquid.AddToSimulation(chunk, 0, 1, 1);
        Assert.That(((ICollection)Get(liquid, "activeNodes")).Count, Is.EqualTo(1));
    }

    [Test]
    public void SourcesRotateUnderSingleUpdateBudgetAndQueueRatherThanBuildMeshes()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(1, 2, 1, source);
        chunk.SetBlock(4, 2, 4, source);
        liquid.AddSource(chunk, 1, 2, 1);
        Assert.That(((ICollection)Get(liquid, "waterSources")).Count, Is.EqualTo(2));
        liquid.maxUpdatesPerFrame = 1;
        Step();
        Assert.That(chunk.GetFluidLevel(1, 1, 1), Is.EqualTo(255));
        Assert.That(chunk.GetFluidLevel(4, 1, 4), Is.Zero);
        Assert.That(world.PendingMeshCount, Is.EqualTo(1));
        Assert.That(Get(chunk, "<MeshRevision>k__BackingField"), Is.EqualTo(0));
        Step();
        Step();
        Assert.That(chunk.GetFluidLevel(4, 1, 4), Is.EqualTo(255));
    }

    [Test]
    public void RemovingSourcePreservesRoundRobinOrder()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(1, 3, 1, source);
        chunk.SetBlock(3, 3, 1, source);
        chunk.SetBlock(5, 3, 1, source);

        Call(liquid, "ProcessSources", 1);
        chunk.SetBlock(1, 3, 1, null);
        Call(liquid, "ProcessSources", 1);

        Assert.That(chunk.GetFluidLevel(3, 2, 1), Is.EqualTo(255));
        Assert.That(chunk.GetFluidLevel(5, 2, 1), Is.Zero);
    }

    [Test]
    public void SourceProducesContinuouslyAboveSolidGroundAndStopsWhenRemoved()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(3, 1, 3, solid);
        chunk.SetBlock(3, 2, 3, source);
        liquid.ResetWorldState();
        liquid.RegisterLoadedChunk(chunk);
        liquid.scanRadius = 0;
        for (int i = 0; i < 10; i++) Step();

        int volume = 0;
        for (int y = 0; y < chunk.Size; y++)
        for (int z = 0; z < chunk.Size; z++)
        for (int x = 0; x < chunk.Size; x++)
            if (chunk.GetBlock(x, y, z) == water) volume += chunk.GetFluidLevel(x, y, z);
        Assert.That(volume, Is.GreaterThan(255));
        Assert.That(chunk.GetBlock(3, 2, 3), Is.SameAs(source));
        chunk.SetBlock(3, 2, 3, null);
        Assert.That(((ICollection)Get(liquid, "waterSources")).Count, Is.Zero);
        Call(liquid, "ProcessSources", 1);
        Assert.That(chunk.GetBlock(3, 2, 3), Is.Null);
    }

    [Test]
    public void SourcePrefersDownwardOutputAndSpillsSidewaysWhenFull()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(3, 2, 3, source);
        liquid.ResetWorldState();
        liquid.RegisterLoadedChunk(chunk);
        Call(liquid, "ProcessSources", 1);
        Assert.That(chunk.GetFluidLevel(3, 1, 3), Is.EqualTo(255));
        Assert.That(chunk.GetBlock(4, 2, 3), Is.Null);
        Call(liquid, "ProcessSources", 1);
        Assert.That(chunk.GetFluidLevel(4, 2, 3), Is.EqualTo(255));
        Assert.That(chunk.GetFluidLevel(2, 2, 3), Is.EqualTo(255));
        Assert.That(chunk.GetBlock(3, 2, 3), Is.SameAs(source));
    }

    [Test]
    public void SourceProducesAcrossChunkBoundariesAndAfterRestore()
    {
        Chunk left = CreateChunk(Vector3Int.zero);
        Chunk right = CreateChunk(Vector3Int.right);
        int x = left.Size - 1;
        left.SetBlock(x, 1, 3, solid);
        left.SetBlock(x, 2, 3, source);
        Chunk.ChunkSaveData saved = left.GetSaveData();
        liquid.ResetWorldState();
        left.LoadSaveData(saved);
        liquid.RegisterLoadedChunk(left);
        Call(liquid, "ProcessSources", 1);
        Assert.That(right.GetBlock(0, 2, 3), Is.SameAs(water));
        Assert.That(right.GetFluidLevel(0, 2, 3), Is.EqualTo(255));
        Assert.That(left.GetBlock(x, 2, 3), Is.SameAs(source));
    }

    [Test]
    public void LiquidSourceCannotBeConsumedByFlowOrOtherSources()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        source.isLiquid = true;
        chunk.SetBlock(3, 2, 3, source);
        chunk.SetBlock(4, 2, 3, source);
        liquid.ResetWorldState();
        liquid.RegisterLoadedChunk(chunk);
        Call(liquid, "Flow", chunk, 3, 2, 3, 0);
        Call(liquid, "ProcessSources", 2);
        Assert.That(chunk.GetBlock(3, 2, 3), Is.SameAs(source));
        Assert.That(chunk.GetBlock(4, 2, 3), Is.SameAs(source));
        Assert.That(((ICollection)Get(liquid, "waterSources")).Count, Is.EqualTo(2));
    }

    [Test]
    public void InvalidSourceWaterConfigurationIsReportedWithoutCreatingWater()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(3, 2, 3, source);
        liquid.waterReference = null;
        LogAssert.Expect(LogType.Error,
            "Water sources require waterReference to be a registered liquid block that is not a source.");
        Call(liquid, "ProcessSources", 1);
        Call(liquid, "ProcessSources", 1);
        Assert.That(chunk.GetBlock(3, 1, 3), Is.Null);
    }

    [Test]
    public void GravityPreservesVolumeAndRemovesEmptiedBlock()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(2, 3, 2, water);
        chunk.SetFluidLevel(2, 3, 2, 100);
        liquid.ResetWorldState();
        liquid.AddToSimulation(chunk, 2, 3, 2);
        liquid.maxUpdatesPerFrame = 1;
        Step();
        Assert.That(chunk.GetBlock(2, 3, 2), Is.Null);
        Assert.That(chunk.GetFluidLevel(2, 3, 2), Is.Zero);
        Assert.That(chunk.GetBlock(2, 2, 2), Is.SameAs(water));
        Assert.That(chunk.GetFluidLevel(2, 2, 2), Is.EqualTo(100));
    }

    [Test]
    public void SidewaysWaterConservesVolumeAndSettlesWithoutOneUnitOscillation()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        foreach (Vector3Int cell in new[]
                 {
                     new Vector3Int(2, 0, 3), new Vector3Int(5, 0, 3),
                     new Vector3Int(3, 0, 2), new Vector3Int(3, 0, 4),
                     new Vector3Int(4, 0, 2), new Vector3Int(4, 0, 4)
                 })
            chunk.SetBlock(cell.x, cell.y, cell.z, solid);
        chunk.SetBlock(3, 0, 3, water);
        chunk.SetFluidLevel(3, 0, 3, 101);
        liquid.ResetWorldState();
        liquid.scanRadius = 0;
        liquid.minLiquidLevel = 0;
        liquid.AddToSimulation(chunk, 3, 0, 3);
        for (int i = 0; i < 10; i++) Step();

        int left = chunk.GetFluidLevel(3, 0, 3);
        int right = chunk.GetFluidLevel(4, 0, 3);
        Assert.That(left + right, Is.EqualTo(101));
        Assert.That(Mathf.Abs(left - right), Is.LessThanOrEqualTo(1));
        Assert.That(((ICollection)Get(liquid, "activeNodes")).Count, Is.Zero);
        for (int i = 0; i < 10; i++) Step();
        Assert.That(chunk.GetFluidLevel(3, 0, 3), Is.EqualTo(left));
        Assert.That(chunk.GetFluidLevel(4, 0, 3), Is.EqualTo(right));
    }

    [Test]
    public void WaterMovesThroughAnEqualLevelChannelTowardAReachableDrop()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        for (int x = 1; x <= 6; x++)
        {
            chunk.SetBlock(x, 1, 2, solid);
            chunk.SetBlock(x, 1, 4, solid);
            if (x != 6) chunk.SetBlock(x, 1, 3, solid);
        }
        chunk.SetBlock(1, 2, 3, solid);
        chunk.SetBlock(7, 2, 3, solid);
        chunk.SetBlock(5, 0, 3, solid);
        chunk.SetBlock(7, 0, 3, solid);
        chunk.SetBlock(6, 0, 2, solid);
        chunk.SetBlock(6, 0, 4, solid);
        for (int x = 2; x <= 5; x++)
        {
            chunk.SetBlock(x, 2, 2, solid);
            chunk.SetBlock(x, 2, 4, solid);
        }
        for (int x = 2; x <= 4; x++)
        {
            chunk.SetBlock(x, 2, 3, water);
            chunk.SetFluidLevel(x, 2, 3, 60);
        }
        liquid.ResetWorldState();
        liquid.scanRadius = 5;
        liquid.AddToSimulation(chunk, 2, 2, 3);
        liquid.AddToSimulation(chunk, 3, 2, 3);
        liquid.AddToSimulation(chunk, 4, 2, 3);
        for (int i = 0; i < 30; i++) Step();

        int volume = 0;
        for (int x = 2; x <= 6; x++) volume += chunk.GetFluidLevel(x, 2, 3);
        for (int y = 0; y <= 1; y++) volume += chunk.GetFluidLevel(6, y, 3);
        Assert.That(volume, Is.EqualTo(180));
        Assert.That(chunk.GetFluidLevel(6, 0, 3), Is.EqualTo(180));
    }

    [Test]
    public void ElevationScanRoutesAroundWallsAndIgnoresUnreachableDrops()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        for (int x = 0; x < chunk.Size; x++)
        for (int z = 0; z < chunk.Size; z++) chunk.SetBlock(x, 1, z, solid);
        chunk.SetBlock(4, 2, 3, solid);
        chunk.SetBlock(4, 1, 3, null);
        chunk.SetBlock(5, 1, 3, null);
        liquid.scanRadius = 4;

        int direction = (int)Call(liquid, "ScanForElevationDrop", chunk, 3, 2, 3);
        Assert.That(direction, Is.EqualTo(2).Or.EqualTo(3));
        liquid.scanRadius = 1;
        Assert.That(Call(liquid, "ScanForElevationDrop", chunk, 3, 2, 3), Is.EqualTo(-1));
    }

    [Test]
    public void ElevationScanFindsDropsAcrossChunkBoundaries()
    {
        Chunk left = CreateChunk(Vector3Int.zero);
        Chunk right = CreateChunk(Vector3Int.right);
        int x = left.Size - 1;
        left.SetBlock(x, 1, 3, solid);
        left.SetBlock(x - 1, 1, 3, solid);
        left.SetBlock(x, 1, 2, solid);
        left.SetBlock(x, 1, 4, solid);
        right.SetBlock(0, 1, 3, solid);
        left.SetBlock(x, 2, 3, water);
        liquid.ResetWorldState();
        liquid.scanRadius = 2;
        liquid.AddToSimulation(left, x, 2, 3);
        Step();
        Assert.That(right.GetFluidLevel(0, 2, 3), Is.EqualTo(255));
    }

    [Test]
    public void OpeningADropWakesDistantSettledWaterAndDrainsSmallAmounts()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        for (int x = 1; x <= 6; x++)
        {
            chunk.SetBlock(x, 1, 3, solid);
            chunk.SetBlock(x, 2, 2, solid);
            chunk.SetBlock(x, 2, 4, solid);
        }
        chunk.SetBlock(1, 2, 3, solid);
        chunk.SetBlock(6, 2, 3, solid);
        chunk.SetBlock(4, 0, 3, solid);
        chunk.SetBlock(5, 0, 2, solid);
        chunk.SetBlock(5, 0, 4, solid);
        chunk.SetBlock(6, 0, 3, solid);
        chunk.SetBlock(2, 2, 3, water);
        chunk.SetFluidLevel(2, 2, 3, 4);
        liquid.ResetWorldState();
        liquid.scanRadius = 4;
        chunk.SetBlock(5, 1, 3, null);
        for (int i = 0; i < 20; i++) Step();
        Assert.That(chunk.GetFluidLevel(5, 0, 3), Is.EqualTo(4));
    }

    [Test]
    public void SmallAmountsRemainUnlessEvaporationIsEnabled()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(2, 0, 2, water);
        chunk.SetFluidLevel(2, 0, 2, 4);
        liquid.ResetWorldState();
        liquid.AddToSimulation(chunk, 2, 0, 2);
        Step();
        Assert.That(chunk.GetBlock(2, 0, 2), Is.SameAs(water));
        Assert.That(chunk.GetFluidLevel(2, 0, 2), Is.EqualTo(4));
    }

    [Test]
    public void DropletEvaporationCanBeExplicitlyEnabled()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(2, 0, 2, water);
        chunk.SetFluidLevel(2, 0, 2, 4);
        liquid.ResetWorldState();
        liquid.enableDropletEvaporation = true;
        Call(liquid, "Flow", chunk, 2, 0, 2, liquid.maxMovesBeforeDeath + 1);
        Assert.That(chunk.GetBlock(2, 0, 2), Is.Null);
        Assert.That(chunk.GetFluidLevel(2, 0, 2), Is.Zero);
    }

    [TestCase(1, 0, 0)]
    [TestCase(-1, 0, 0)]
    [TestCase(0, 1, 0)]
    [TestCase(0, -1, 0)]
    [TestCase(0, 0, 1)]
    [TestCase(0, 0, -1)]
    public void LoadingAnEmptyChunkWakesAdjacentWaterOnEveryBoundary(int dx, int dy, int dz)
    {
        Vector3Int origin = Vector3Int.one;
        Chunk center = CreateChunk(origin);
        Chunk neighbor = CreateChunk(origin + new Vector3Int(dx, dy, dz));
        int x = dx == 0 ? 2 : dx > 0 ? 0 : neighbor.Size - 1;
        int y = dy == 0 ? 3 : dy > 0 ? 0 : neighbor.Size - 1;
        int z = dz == 0 ? 4 : dz > 0 ? 0 : neighbor.Size - 1;
        neighbor.SetBlock(x, y, z, water);
        liquid.ResetWorldState();

        liquid.RegisterLoadedChunk(center);
        var active = (HashSet<(Chunk, int, int, int)>)Get(liquid, "activeUnique");
        Assert.That(active.Contains((neighbor, x, y, z)), Is.True);
    }

    [Test]
    public void LoadingChunksReactivatesSavedWaterAndAdjacentBoundaryWater()
    {
        Chunk left = CreateChunk(Vector3Int.zero);
        Chunk right = CreateChunk(Vector3Int.right);
        left.SetBlock(left.Size - 1, 0, 1, water);
        left.SetFluidLevel(left.Size - 1, 0, 1, 100);
        right.SetBlock(1, 2, 1, water);
        right.SetFluidLevel(1, 2, 1, 50);
        Chunk.ChunkSaveData saved = right.GetSaveData();
        right.SetBlock(1, 2, 1, null);
        right.LoadSaveData(saved);
        liquid.ResetWorldState();

        liquid.RegisterLoadedChunk(right);
        liquid.scanRadius = 0;
        Step();
        Assert.That(right.GetFluidLevel(0, 0, 1), Is.GreaterThan(0));
        Assert.That(right.GetBlock(1, 2, 1), Is.Null);
    }

    [Test]
    public void UnloadingChunkRemovesItsPendingNodesAndSources()
    {
        Chunk left = CreateChunk(Vector3Int.zero);
        Chunk right = CreateChunk(Vector3Int.right);
        left.SetBlock(1, 3, 1, source);
        right.SetBlock(1, 3, 1, source);
        liquid.ResetWorldState();
        liquid.AddSource(left, 1, 3, 1);
        liquid.AddSource(right, 1, 3, 1);
        liquid.AddToSimulation(left, 1, 2, 1);
        liquid.AddToSimulation(right, 1, 2, 1);

        liquid.UnregisterChunk(left);
        Assert.That(((ICollection)Get(liquid, "waterSources")).Count, Is.EqualTo(1));
        Assert.That(((ICollection)Get(liquid, "activeNodes")).Count, Is.EqualTo(1));
        liquid.maxUpdatesPerFrame = 1;
        Step();
        Assert.That(left.GetBlock(1, 2, 1), Is.Null);
        Assert.That(right.GetBlock(1, 2, 1), Is.SameAs(water));
    }

    [Test]
    public void FullMeshRequestTakesPrecedenceOverLiquidOnlyRequest()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        Call(world, "QueueSimulationMesh", chunk);
        var liquidOnly = (HashSet<Vector3Int>)Get(world, "liquidOnlyMeshesQueued");
        Assert.That(liquidOnly.Count, Is.EqualTo(1));
        Call(world, "QueueChunkMesh", Vector3Int.zero);
        Assert.That(liquidOnly.Count, Is.Zero);
        Assert.That(world.PendingMeshCount, Is.EqualTo(1));
        Call(world, "QueueSimulationMesh", chunk);
        Assert.That(liquidOnly.Count, Is.Zero);
    }

    [Test]
    public void WaterAtLowerChunkEdgeInvalidatesDiagonalLiquidMesh()
    {
        Chunk chunk = CreateChunk(Vector3Int.one);
        CreateChunk(Vector3Int.one + Vector3Int.down);
        Chunk diagonal = CreateChunk(Vector3Int.one + Vector3Int.down + Vector3Int.left);
        chunk.SetBlock(0, 0, 2, water);
        liquid.ResetWorldState();
        liquid.AddToSimulation(chunk, 0, 0, 2);
        liquid.maxUpdatesPerFrame = 1;
        Step();

        var liquidOnly = (HashSet<Vector3Int>)Get(world, "liquidOnlyMeshesQueued");
        Assert.That(liquidOnly.Contains(diagonal.chunkCoord), Is.True);
    }

    [Test]
    public void StreamingWaterAtLowerChunkEdgeInvalidatesDiagonalLiquidMesh()
    {
        Chunk chunk = CreateChunk(Vector3Int.one);
        Chunk diagonal = CreateChunk(Vector3Int.one + Vector3Int.down + Vector3Int.left);
        chunk.SetBlock(0, 0, 2, water);
        liquid.ResetWorldState();
        liquid.RegisterLoadedChunk(chunk);
        var liquidOnly = (HashSet<Vector3Int>)Get(world, "liquidOnlyMeshesQueued");
        Assert.That(liquidOnly.Contains(diagonal.chunkCoord), Is.True);

        liquidOnly.Clear();
        ((HashSet<Vector3Int>)Get(world, "chunksMeshQueued")).Clear();
        ((List<Chunk>)Get(world, "meshingList")).Clear();
        liquid.UnregisterChunk(chunk);
        Assert.That(liquidOnly.Contains(diagonal.chunkCoord), Is.True);
    }

    [Test]
    public void PlacingAndRemovingWaterInvalidatesDiagonalLiquidMesh()
    {
        Chunk chunk = CreateChunk(Vector3Int.one);
        Chunk diagonal = CreateChunk(Vector3Int.one + Vector3Int.down + Vector3Int.left);
        Vector3 position = chunk.chunkCoord * chunk.Size + new Vector3Int(0, 0, 2);
        Assert.That(world.TryModifyBlock(position, water, out _), Is.True);
        var liquidOnly = (HashSet<Vector3Int>)Get(world, "liquidOnlyMeshesQueued");
        Assert.That(liquidOnly.Contains(diagonal.chunkCoord), Is.True);

        liquidOnly.Clear();
        ((HashSet<Vector3Int>)Get(world, "chunksMeshQueued")).Clear();
        ((List<Chunk>)Get(world, "meshingList")).Clear();
        Assert.That(world.TryModifyBlock(position, null, out _), Is.True);
        Assert.That(liquidOnly.Contains(diagonal.chunkCoord), Is.True);
    }

    [TestCase(2, 1)]
    [TestCase(7, 2)]
    public void LiquidRemeshesAdjacentChunksOnlyForBoundaryChanges(int x, int expected)
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        CreateChunk(Vector3Int.right);
        chunk.SetBlock(x, 3, 2, water);
        liquid.ResetWorldState();
        liquid.AddToSimulation(chunk, x, 3, 2);
        liquid.maxUpdatesPerFrame = 1;
        Step();
        Assert.That(world.PendingMeshCount, Is.EqualTo(expected));
    }

    [Test]
    public void NewLiquidMeshFacesUseCurrentLightingUntilLightingRefreshCompletes()
    {
        int topChunkY = Chunk.WORLD_HEIGHT / Chunk.CHUNK_SIZE - 1;
        Chunk chunk = CreateChunk(new Vector3Int(0, topChunkY, 0));
        Call(chunk, "Awake");
        chunk.SetBlock(1, chunk.Size - 1, 1, water);
        chunk.RegenerateMesh();

        MeshFilter liquidFilter = (MeshFilter)Get(chunk, "liquidFilter");
        var lighting = new List<Vector2>();
        liquidFilter.sharedMesh.GetUVs(1, lighting);

        Assert.That(lighting, Is.Not.Empty);
        for (int i = 0; i < lighting.Count; i++)
            Assert.That(lighting[i].y, Is.GreaterThan(0f));
    }

    [Test]
    public void LiquidTileMaterialUsesAlphaBlendingWithoutDepthWrites()
    {
        Shader shader = Resources.Load<Shader>("TileLighting");
        Assert.That(shader, Is.Not.Null);
        var sourceMaterial = new Material(shader);
        manager.worldMaterial = sourceMaterial;
        MeshRenderer renderer = root.AddComponent<MeshRenderer>();
        try
        {
            Call(world, "ApplyTileMaterial", renderer, false, true);

            Material liquidMaterial = renderer.sharedMaterial;
            Assert.That(liquidMaterial.GetFloat("_SrcBlend"),
                Is.EqualTo((float)UnityEngine.Rendering.BlendMode.SrcAlpha));
            Assert.That(liquidMaterial.GetFloat("_DstBlend"),
                Is.EqualTo((float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha));
            Assert.That(liquidMaterial.GetFloat("_ZWrite"), Is.Zero);
            Assert.That(liquidMaterial.renderQueue,
                Is.EqualTo((int)UnityEngine.Rendering.RenderQueue.Transparent));
            Assert.That(liquidMaterial.GetTag("RenderType", true), Is.EqualTo("Transparent"));

            Object.DestroyImmediate(liquidMaterial);
            ((IDictionary)Get(world, "tileMaterials")).Clear();
        }
        finally
        {
            Object.DestroyImmediate(sourceMaterial);
        }
    }

    [TestCase(-17, -3, 7)]
    [TestCase(-1, -1, 7)]
    [TestCase(16, 2, 0)]
    [TestCase(24, 3, 0)]
    public void LiquidLookupHandlesMultiChunkOffsets(int x, int chunkX, int localX)
    {
        Chunk origin = CreateChunk(Vector3Int.zero);
        Chunk target = CreateChunk(new Vector3Int(chunkX, 0, 0));
        object[] arguments = { origin, x, 1, 2, null, 0, 0, 0 };
        Assert.That(Call(liquid, "GetNeighborBlock", arguments), Is.True);
        Assert.That(arguments[4], Is.SameAs(target));
        Assert.That(arguments[5], Is.EqualTo(localX));
        Assert.That(arguments[6], Is.EqualTo(1));
        Assert.That(arguments[7], Is.EqualTo(2));
    }

    [Test]
    public void LiquidUpdatesHonorSimulationDeltaAndRetainTimerRemainder()
    {
        SimulationClock previous = SimulationClock.Instance;
        var clock = root.AddComponent<SimulationClock>();
        typeof(SimulationClock).GetProperty("Instance").SetValue(null, clock);
        try
        {
            liquid.flowSpeed = 10f;
            Set(clock, "<SimulationDeltaTime>k__BackingField", 0f);
            Call(liquid, "Update");
            Assert.That(Get(liquid, "timer"), Is.EqualTo(0f));
            Set(clock, "<SimulationDeltaTime>k__BackingField", 0.06f);
            Call(liquid, "Update");
            Call(liquid, "Update");
            Assert.That((float)Get(liquid, "timer"), Is.EqualTo(0.02f).Within(0.0001f));
            Assert.That(liquid.isRunningUpdate, Is.False);
        }
        finally
        {
            typeof(SimulationClock).GetProperty("Instance").SetValue(null, previous);
        }
    }

    [Test]
    public void TickEligibilityTracksMutationsAndRestoredStorage()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        source.isGrowable = true;
        chunk.SetBlock(1, 1, 1, solid);
        Assert.That(Get(chunk, "tickingBlockCount"), Is.Zero);
        chunk.SetBlock(2, 1, 1, source);
        Assert.That(Get(chunk, "tickingBlockCount"), Is.EqualTo(1));
        Chunk.ChunkSaveData snapshot = chunk.GetSaveData();
        chunk.SetBlock(2, 1, 1, null);
        Assert.That(Get(chunk, "tickingBlockCount"), Is.Zero);
        chunk.LoadSaveData(snapshot);
        Assert.That(Get(chunk, "tickingBlockCount"), Is.EqualTo(1));
        chunk.SetBlock(2, 1, 1, source);
        Assert.That(Get(chunk, "tickingBlockCount"), Is.EqualTo(1));
    }

    [TestCase(0, 1, 0)]
    [TestCase(0, -1, 0)]
    [TestCase(1, 0, 0)]
    [TestCase(-1, 0, 0)]
    [TestCase(0, 0, 1)]
    [TestCase(0, 0, -1)]
    public void InsetNeighborCannotOccludeDisconnectedFace(int x, int y, int z)
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        var direction = new Vector3Int(x, y, z);
        Vector3Int neighbor = new Vector3Int(3, 3, 3) + direction;
        chunk.SetBlock(neighbor.x, neighbor.y, neighbor.z, solid);
        solid.boundsMin = Vector3.zero;
        solid.boundsMax = Vector3.one;
        object[] args = { neighbor.x, neighbor.y, neighbor.z, Vector3.zero, Vector3.one, (Vector3)direction, water };
        water.isLiquid = false;
        Assert.That(Call(chunk, "ShouldDrawFace", args), Is.False);
        if (x + y + z > 0) solid.boundsMin = (Vector3)direction * 0.25f;
        else solid.boundsMax = Vector3.one + (Vector3)direction * 0.25f;
        Assert.That(Call(chunk, "ShouldDrawFace", args), Is.True);
    }

    [Test]
    public void ChunkOwnsGeneratedMeshesWithoutModifyingSharedInputs()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        var filter = chunk.GetComponent<MeshFilter>();
        var shared = new Mesh { vertices = new[] { Vector3.one } };
        try
        {
            filter.sharedMesh = shared;
            var data = new MeshData();
            data.vertices.AddRange(new[] { Vector3.zero, Vector3.right, Vector3.up });
            data.triangles.AddRange(new[] { 0, 1, 2 });
            Call(chunk, "ApplyMeshLayer", filter, null, data);
            Mesh owned = filter.sharedMesh;
            Assert.That(owned, Is.Not.SameAs(shared));
            Assert.That(shared.vertexCount, Is.EqualTo(1));
            Call(chunk, "OnDestroy");
            Assert.That(owned == null, Is.True);
            Assert.That(shared != null, Is.True);
        }
        finally
        {
            Object.DestroyImmediate(shared);
        }
    }

    [Test]
    public void HeldFaceUvsMatchWorldMappingForAsymmetricBounds()
    {
        solid.boundsMin = new Vector3(0.1f, 0.2f, 0.3f);
        solid.boundsMax = new Vector3(0.7f, 0.8f, 0.9f);
        var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
        var method = type.GetMethod("FaceUV", BindingFlags.Static | BindingFlags.NonPublic);
        Vector3 point = new Vector3(1f, 1f, 1f);
        var directions = new[] { Vector3.up, Vector3.down, Vector3.forward, Vector3.back, Vector3.right, Vector3.left };
        var expected = new[]
        {
            new Vector2(0.7f, 0.9f), new Vector2(0.7f, 0.1f),
            new Vector2(0.7f, 0.8f), new Vector2(0.3f, 0.8f),
            new Vector2(0.1f, 0.8f), new Vector2(0.9f, 0.8f)
        };
        for (int i = 0; i < directions.Length; i++)
        {
            var actual = (Vector2)method.Invoke(null, new object[] { solid, directions[i], point });
            Assert.That(Vector2.Distance(actual, expected[i]), Is.LessThan(0.00001f), directions[i].ToString());
        }
    }

    [Test]
    public void ToolMeshExtrudesOpaquePixelsAndOnlyTheirExposedEdges()
    {
        var atlas = new Texture2D(4, 4, TextureFormat.RGBA32, false);
        try
        {
            atlas.SetPixels(new Color[16]);
            atlas.SetPixel(2, 2, Color.red);
            atlas.SetPixel(3, 2, Color.green);
            atlas.Apply();
            solid.itemType = ItemType.Tool;
            solid.mainUV = Vector2.one;
            var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
            var build = type.GetMethod("BuildToolMesh", BindingFlags.Static | BindingFlags.NonPublic);
            var mesh = (MeshData)build.Invoke(null, new object[] { solid, atlas, 2 });

            Assert.That(mesh.vertices.Count, Is.EqualTo(40));
            Assert.That(mesh.triangles.Count, Is.EqualTo(60));
            Assert.That(mesh.vertices.Min(v => v.z), Is.EqualTo(-0.25f).Within(0.00001f));
            Assert.That(mesh.vertices.Max(v => v.z), Is.EqualTo(0.25f).Within(0.00001f));
            Vector3 firstNormal = Vector3
                .Cross(mesh.vertices[1] - mesh.vertices[0], mesh.vertices[2] - mesh.vertices[0]).normalized;
            Vector3 secondNormal = Vector3
                .Cross(mesh.vertices[5] - mesh.vertices[4], mesh.vertices[6] - mesh.vertices[4]).normalized;
            Assert.That(firstNormal, Is.EqualTo(Vector3.back));
            Assert.That(secondNormal, Is.EqualTo(Vector3.forward));
            for (int i = 0; i < mesh.uvs.Count; i += 4)
            {
                Vector2 uv = mesh.uvs[i];
                Assert.That(uv.y, Is.EqualTo(0.625f));
                Assert.That(uv.x == 0.625f || uv.x == 0.875f, Is.True);
                for (int j = 1; j < 4; j++) Assert.That(mesh.uvs[i + j], Is.EqualTo(uv));
            }
        }
        finally
        {
            Object.DestroyImmediate(atlas);
        }
    }

    [Test]
    public void ActualToolsUseDistinctNonemptyAtlasSprites()
    {
        var atlas = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Art/TextureAtlas.png");
        var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
        var build = type.GetMethod("BuildToolMesh", BindingFlags.Static | BindingFlags.NonPublic);
        var tiles = new HashSet<Vector2>();
        foreach (string name in new[] { "Pickaxe", "Axe", "Shovel" })
        {
            var tool = Resources.Load<BlockData>("Blocks/" + name);
            Assert.That(tool, Is.Not.Null);
            Assert.That(tiles.Add(tool.mainUV), Is.True, name + " reuses another tool's sprite");
            var mesh = (MeshData)build.Invoke(null, new object[] { tool, atlas, 8 });
            Assert.That(mesh, Is.Not.Null);
            Assert.That(mesh.vertices.Count, Is.GreaterThan(0), name);
        }
    }

    [Test]
    public void InventoryPreviewUsesWorldFacesAndVoxelGeometry()
    {
        solid.textureLayout = TextureLayout.Unique;
        solid.frontUV = new Vector2(2, 3);
        solid.boundsMin = new Vector3(0.25f, 0.125f, 0);
        solid.boundsMax = new Vector3(0.75f, 0.625f, 1);
        var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
        var build = type.GetMethod("BuildIconMesh", BindingFlags.Static | BindingFlags.NonPublic);
        var mesh = (MeshData)build.Invoke(null, new object[] { solid, 0.25f });
        Assert.That(mesh.vertices.Count, Is.EqualTo(24));
        Assert.That(mesh.uvs[16], Is.EqualTo(new Vector2(0.5625f, 0.90625f)));

        var model = ScriptableObject.CreateInstance<VoxelModelSO>();
        var json = new TextAsset(JsonUtility.ToJson(new MicroModelData
        {
            resolution = 2,
            voxels = new[]
            {
                new Color32(255, 0, 0, 255), default, default, default,
                new Color32(0, 255, 0, 255), default, default, new Color32(0, 0, 255, 255)
            }
        }));
        try
        {
            model.modelJson = json;
            solid.voxelModel = model;
            mesh = (MeshData)build.Invoke(null, new object[] { solid, 0.25f });
            Assert.That(mesh.vertices.Count, Is.EqualTo(64));
            Assert.That(mesh.colors, Does.Contain((Color)new Color32(255, 0, 0, 255)));
            Assert.That(mesh.colors, Does.Contain((Color)new Color32(0, 255, 0, 255)));
            Assert.That(mesh.colors, Does.Contain((Color)new Color32(0, 0, 255, 255)));
        }
        finally
        {
            type.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            Object.DestroyImmediate(model);
            Object.DestroyImmediate(json);
        }
    }

    [Test]
    public void InventoryPreviewRendersThreeTexturedFaces()
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
        Assert.That(shader, Is.Not.Null);
        var source = new Material(shader);
        var atlas = new Texture2D(2, 2, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        atlas.SetPixels(new[] { Color.red, Color.green, Color.blue, Color.white });
        atlas.Apply();
        source.mainTexture = atlas;
        solid.blockMaterial = source;
        solid.tintWithBlockColor = false;
        solid.textureLayout = TextureLayout.Unique;
        solid.topUV = new Vector2(0, 0);
        solid.rightUV = new Vector2(1, 0);
        solid.backUV = new Vector2(0, 1);
        manager.atlasGridSize = 2;
        var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
        RenderTexture icon = null;
        Texture2D pixels = null;
        RenderTexture previous = RenderTexture.active;
        try
        {
            icon = (RenderTexture)type.GetMethod("CreateIcon", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { solid });
            Assert.That(icon, Is.Not.Null);
            RenderTexture.active = icon;
            pixels = new Texture2D(icon.width, icon.height, TextureFormat.RGBA32, false);
            pixels.ReadPixels(new Rect(0, 0, icon.width, icon.height), 0, 0);
            pixels.Apply();
            int red = 0, green = 0, blue = 0, transparent = 0;
            foreach (Color color in pixels.GetPixels())
            {
                if (color.a < 0.1f) transparent++;
                else if (color.r > color.g * 2f && color.r > color.b * 2f) red++;
                else if (color.g > color.r * 2f && color.g > color.b * 2f) green++;
                else if (color.b > color.r * 2f && color.b > color.g * 2f) blue++;
            }

            Assert.That(red, Is.GreaterThan(30));
            Assert.That(green, Is.GreaterThan(30));
            Assert.That(blue, Is.GreaterThan(30));
            Assert.That(transparent, Is.GreaterThan(30));
        }
        finally
        {
            RenderTexture.active = previous;
            if (icon != null)
            {
                icon.Release();
                Object.DestroyImmediate(icon);
            }

            if (pixels != null) Object.DestroyImmediate(pixels);
            type.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            Object.DestroyImmediate(source);
            Object.DestroyImmediate(atlas);
        }
    }

    [Test]
    public void InventoryPreviewLightingKeepsFacesBright()
    {
        solid.blockColor = new Color(0.25f, 0.25f, 0.25f, 1f);
        solid.tintWithBlockColor = true;
        var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
        var icon = (RenderTexture)type.GetMethod("CreateIcon", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { solid });
        Assert.That(icon, Is.Not.Null);
        var previous = RenderTexture.active;
        var pixels = new Texture2D(icon.width, icon.height, TextureFormat.RGBA32, false);
        try
        {
            RenderTexture.active = icon;
            pixels.ReadPixels(new Rect(0, 0, icon.width, icon.height), 0, 0);
            pixels.Apply();
            float darkest = 1f;
            int visible = 0;
            foreach (Color color in pixels.GetPixels())
            {
                if (color.a < 0.99f) continue;
                darkest = Mathf.Min(darkest, color.r);
                visible++;
            }

            float minimum = QualitySettings.activeColorSpace == ColorSpace.Linear
                ? Mathf.LinearToGammaSpace(0.26f)
                : 0.26f;
            Assert.That(visible, Is.GreaterThan(30));
            Assert.That(darkest, Is.GreaterThan(minimum));
        }
        finally
        {
            RenderTexture.active = previous;
            icon.Release();
            Object.DestroyImmediate(icon);
            Object.DestroyImmediate(pixels);
            type.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        }
    }

    [Test]
    public void InventoryPreviewUsesActualVoxelGraphAtlas()
    {
        var grass = Resources.Load<BlockData>("Blocks/Grass");
        var stone = Resources.Load<BlockData>("Blocks/Stone");
        var transparent = Resources.Load<Material>("TransparentGraoh");
        var atlas = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Art/TextureAtlas.png");
        Assert.That(grass, Is.Not.Null);
        Assert.That(stone, Is.Not.Null);
        Assert.That(transparent, Is.Not.Null);
        Assert.That(atlas, Is.Not.Null);
        var type = typeof(BlockData).Assembly.GetType("ItemVisuals");
        var getTexture = type.GetMethod("GetBlockTexture", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(getTexture.Invoke(null, new object[] { grass.blockMaterial }), Is.SameAs(atlas));
        Assert.That(getTexture.Invoke(null, new object[] { transparent }), Is.SameAs(atlas));
        manager.worldMaterial = grass.blockMaterial;
        manager.atlasGridSize = 8;
        RenderTexture previous = RenderTexture.active;
        try
        {
            foreach (BlockData block in new[] { grass, stone })
            {
                var icon = (RenderTexture)type.GetMethod("CreateIcon", BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(null, new object[] { block });
                Assert.That(icon, Is.Not.Null, block.name);
                var pixels = new Texture2D(icon.width, icon.height, TextureFormat.RGBA32, false);
                try
                {
                    RenderTexture.active = icon;
                    pixels.ReadPixels(new Rect(0, 0, icon.width, icon.height), 0, 0);
                    pixels.Apply();
                    var colors = new HashSet<Color32>();
                    foreach (Color32 color in pixels.GetPixels32())
                        if (color.a > 0)
                            colors.Add(color);
                    Assert.That(colors.Count, Is.GreaterThan(10), block.name);
                }
                finally
                {
                    RenderTexture.active = previous;
                    icon.Release();
                    Object.DestroyImmediate(icon);
                    Object.DestroyImmediate(pixels);
                }
            }
        }
        finally
        {
            RenderTexture.active = previous;
            type.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        }
    }

    [Test]
    public void InvalidModelsAreRejectedAndSurfaceCacheInvalidates()
    {
        var model = ScriptableObject.CreateInstance<VoxelModelSO>();
        var json = new TextAsset(JsonUtility.ToJson(new MicroModelData
        {
            resolution = 2, voxels = new[]
            {
                new Color32(1, 2, 3, 255), default, default, default,
                default, default, default, default
            }
        }));
        try
        {
            Assert.That(model.TryGetResolution(out _, out string error), Is.False);
            Assert.That(error, Does.Contain("no JSON"));
            model.modelJson = json;
            Call(model, "OnValidate");
            Assert.That(model.TryGetResolution(out int resolution, out error), Is.True);
            Assert.That(resolution, Is.EqualTo(2));
            object faces = Call(model, "GetSurfaceFaces");
            Assert.That(((ICollection)faces).Count, Is.EqualTo(6));
            Assert.That(Call(model, "GetSurfaceFaces"), Is.SameAs(faces));
            Call(model, "OnValidate");
            Assert.That(Call(model, "GetSurfaceFaces"), Is.Not.SameAs(faces));
        }
        finally
        {
            Object.DestroyImmediate(model);
            Object.DestroyImmediate(json);
        }
    }

    [Test]
    public void DeclaredModelResolutionMismatchCannotFallBackToLegacyInference()
    {
        var model = ScriptableObject.CreateInstance<VoxelModelSO>();
        var json = new TextAsset(JsonUtility.ToJson(new MicroModelData
        {
            resolution = 16, voxels = new Color32[512]
        }));
        try
        {
            model.modelJson = json;
            Assert.That(model.TryGetResolution(out _, out string error), Is.False);
            Assert.That(error, Does.Contain("does not match"));
            Assert.That(model.TryGetResolution(out _, out string repeated), Is.False);
            Assert.That(repeated, Is.EqualTo(error));
        }
        finally
        {
            Object.DestroyImmediate(model);
            Object.DestroyImmediate(json);
        }
    }

    [Test]
    public void TerrainMutationRejectsUnavailableRegistryAndInvalidModelsBeforeWriting()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        var model = ScriptableObject.CreateInstance<VoxelModelSO>();
        try
        {
            BlockManager.Instance = null;
            Assert.That(world.TryModifyBlock(Vector3.zero, null, out string error), Is.False);
            Assert.That(error, Does.Contain("registry"));
            BlockManager.Instance = manager;
            source.voxelModel = model;
            Assert.That(world.TryModifyBlock(Vector3.zero, source, out error), Is.False);
            Assert.That(error, Does.Contain("no JSON"));
            Assert.That(chunk.GetBlockID(0, 0, 0), Is.Zero);
            Assert.That(world.PendingMeshCount, Is.Zero);
        }
        finally
        {
            BlockManager.Instance = manager;
            Object.DestroyImmediate(model);
        }
    }

    [Test]
    public void MeshQueueSortsOnEnqueueAndPlayerMovementWithoutRepeatedPriorityRebuilds()
    {
        var player = new GameObject("Queue priority player");
        player.transform.SetParent(root.transform);
        world.player = player.transform;
        Chunk near = CreateChunk(Vector3Int.zero);
        Chunk far = CreateChunk(new Vector3Int(2, 0, 0));
        Call(world, "QueueChunkMesh", near.chunkCoord);
        Call(world, "QueueChunkMesh", far.chunkCoord);
        Call(world, "SortMeshQueue");
        var queue = (List<Chunk>)Get(world, "meshingList");
        Assert.That(queue[queue.Count - 1], Is.SameAs(near));
        Assert.That(Get(world, "meshingListNeedsSort"), Is.False);
        player.transform.position = far.transform.position;
        Call(world, "SortMeshQueue");
        Assert.That(queue[queue.Count - 1], Is.SameAs(far));
        var spawn = (HashSet<Vector3Int>)Get(world, "spawnChunks");
        spawn.Add(near.chunkCoord);
        Set(world, "meshingListNeedsSort", true);
        Call(world, "SortMeshQueue");
        Assert.That(queue[queue.Count - 1], Is.SameAs(near));
    }

    private static object Call(object target, string name, params object[] arguments) =>
        target.GetType().GetMethod(name, PrivateInstance).Invoke(target, arguments);

    private static object Get(object target, string name) =>
        target.GetType().GetField(name, PrivateInstance).GetValue(target);

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, PrivateInstance).SetValue(target, value);
}