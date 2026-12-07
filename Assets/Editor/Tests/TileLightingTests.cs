using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public class TileLightingTests
{
    private GameObject root;
    private VoxelWorld world;
    private BlockManager manager;
    private BlockManager previousManager;
    private BlockData source;
    private BlockData solid;
    private BlockData glass;
    private readonly List<BlockData> testBlocks = new List<BlockData>();

    private static void Invoke(object target, string method, params object[] arguments) =>
        System.Array.Find(target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic),
            candidate => candidate.Name == method && candidate.GetParameters().Length == arguments.Length)
            .Invoke(target, arguments);

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Tile lighting tests");
        root.SetActive(false);
        manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        source = CreateBlock("Test source");
        source.lightIntensity = 5;
        solid = CreateBlock("Test wall");
        glass = CreateBlock("Test glass");
        glass.isTransparent = true;
        var registry = new BlockData[256];
        registry[1] = source;
        registry[2] = solid;
        registry[3] = glass;
        typeof(BlockManager).GetField("idToBlock", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(manager, registry);
        var names = (Dictionary<string, byte>)typeof(BlockManager)
            .GetField("nameToId", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manager);
        names.Add(source.name, 1);
        names.Add(solid.name, 2);
        names.Add(glass.name, 3);
        world = root.AddComponent<VoxelWorld>();
        world.sunlightLevel = world.moonlightLevel = 0;
        world.skyLightRange = 16;
        Invoke(world, "CreateChunkObject", Vector3Int.zero);
        Invoke(world, "CreateChunkObject", Vector3Int.right);
    }

    private BlockData CreateBlock(string name)
    {
        var block = ScriptableObject.CreateInstance<BlockData>();
        block.name = block.blockName = name;
        testBlocks.Add(block);
        return block;
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(root);
        foreach (BlockData block in testBlocks) Object.DestroyImmediate(block);
        testBlocks.Clear();
        BlockManager.Instance = previousManager;
    }

    private void Put(Vector3Int cell, BlockData block) =>
        Assert.That(world.TryModifyBlock(cell, block, out string error), Is.True, error);

    private object Field(string name) => typeof(VoxelWorld)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(world);

    [Test]
    public void PlayerAuraTracksMovementAndClearsWhenDisabled()
    {
        var player = new GameObject("Aura player");
        player.SetActive(false);
        try
        {
            var movement = player.AddComponent<PlayerMovement>();
            Invoke(movement, "Awake");
            movement.auraRange = 5f;
            movement.auraBrightness = 0.35f;
            player.transform.position = new Vector3(3f, 4f, 5f);
            Invoke(movement, "UpdateAura");
            var aura = player.GetComponentInChildren<Light>(true);
            Assert.That(aura, Is.Not.Null);
            Assert.That(aura.type, Is.EqualTo(LightType.Point));
            Assert.That(aura.range, Is.EqualTo(5f));
            Assert.That(aura.intensity, Is.EqualTo(0.35f));
            Assert.That(Shader.GetGlobalVector("_PlayerAura"), Is.EqualTo(new Vector4(3f, 5.6f, 5f, 5f)));
            player.transform.position = new Vector3(-2f, 1f, 0f);
            Invoke(movement, "UpdateAura");
            Assert.That(Shader.GetGlobalVector("_PlayerAura"), Is.EqualTo(new Vector4(-2f, 2.6f, 0f, 5f)));
            Invoke(movement, "OnDisable");
            Assert.That(aura.enabled, Is.False);
            Assert.That(Shader.GetGlobalFloat("_PlayerAuraBrightness"), Is.Zero);
        }
        finally { Object.DestroyImmediate(player); }
    }

    [Test]
    public void LightingNeutralChangesDoNotScheduleRebuild()
    {
        var cell = new Vector3Int(3, 3, 3);
        world.GetTileBrightness(cell);
        Put(cell, glass);
        Assert.That(Field("tileLightingDirty"), Is.False);
        Put(cell, null);
        Assert.That(Field("tileLightingDirty"), Is.False);
        Put(cell, solid);
        world.GetTileBrightness(cell);
        source.lightIntensity = 0;
        Put(cell, source);
        Assert.That(Field("tileLightingDirty"), Is.False);
    }

    [Test]
    public void LocalChangesDoNotRebuildDistantChunksAndUnchangedLightDoesNotUpload()
    {
        Invoke(world, "CreateChunkObject", new Vector3Int(50, 0, 0));
        var cell = new Vector3Int(3, 3, 3);
        world.GetTileBrightness(cell);
        Put(cell, glass);
        Invoke(world, "InvalidateTileLighting", cell);
        world.GetTileBrightness(cell);
        var lighting = Field("tileLighting");
        Assert.That(lighting.GetType().GetProperty("LastProcessedChunkCount",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(lighting), Is.EqualTo(2));
        Assert.That(lighting.GetType().GetProperty("LastChangedChunkCount",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(lighting), Is.EqualTo(0));
    }

    [Test]
    public void FrameBudgetSlicesLargeLightingUpdateAndPreservesEditsDuringWork()
    {
        for (int x = 0; x < 8; x++)
        for (int z = 0; z < 8; z++)
            Invoke(world, "CreateChunkObject", new Vector3Int(x, 0, z));
        var cell = new Vector3Int(3, 3, 3);
        // Warm the budgeted path, then measure subsequent slices rather than JIT compilation.
        Invoke(world, "ProcessTileLighting");
        Assert.That(Field("tileLightingWork"), Is.Not.Null);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Invoke(world, "ProcessTileLighting");
        timer.Stop();
        Assert.That(timer.Elapsed.TotalMilliseconds, Is.LessThan(20));
        Assert.That(Field("tileLightingWork"), Is.Not.Null);
        Put(cell, source);
        Assert.That(world.GetTileBrightness(cell + Vector3Int.right), Is.EqualTo(5f / 6f).Within(0.0001f));
        Assert.That(Field("tileLightingDirty"), Is.False);
        Assert.That(Field("tileLightingWork"), Is.Null);
    }

    [TestCase(8)]
    [TestCase(16)]
    [TestCase(32)]
    public void BudgetedUpdatesSupportChunkSizesAndNegativeCoordinates(int size)
    {
        typeof(VoxelWorld).GetField("runtimeChunkSize", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(world, size);
        // Existing setup chunks are replaced with appropriately sized storage.
        foreach (Chunk chunk in world.ActiveChunks)
            Invoke(chunk, "InitializeStorage", size);
        Invoke(world, "CreateChunkObject", Vector3Int.left);
        var cell = new Vector3Int(-2, 3, 3);
        Put(cell, source);
        Assert.That(world.GetTileBrightness(cell + Vector3Int.right * 3),
            Is.EqualTo(0.5f).Within(0.0001f));
        Put(cell, null);
        Assert.That(world.GetTileBrightness(cell + Vector3Int.right * 3), Is.Zero);
    }

    [Test]
    public void RegionalRebuildMatchesFullRebuildWithSkyAndSources()
    {
        for (int x = 2; x < 12; x++) Invoke(world, "CreateChunkObject", new Vector3Int(x, 0, 0));
        world.sunlightLevel = world.moonlightLevel = 32;
        for (int x = 0; x < 96; x++)
        for (int z = 0; z < 8; z++)
            Put(new Vector3Int(x, 5, z), solid);
        Put(new Vector3Int(20, 2, 3), source);
        Put(new Vector3Int(60, 2, 3), source);
        world.GetTileBrightness(new Vector3Int(1, 2, 3));
        Put(new Vector3Int(20, 2, 3), null);
        Put(new Vector3Int(24, 5, 3), null);
        var regional = new float[96];
        for (int x = 0; x < regional.Length; x++)
            regional[x] = world.GetTileBrightness(new Vector3Int(x, 2, 3));
        Invoke(world, "InvalidateTileLighting");
        for (int x = 0; x < regional.Length; x++)
            Assert.That(world.GetTileBrightness(new Vector3Int(x, 2, 3)),
                Is.EqualTo(regional[x]).Within(0.0001f), $"Tile {x}");
    }

    [Test]
    public void IntensityIsExactBlockStepRadiusAcrossChunks()
    {
        var origin = new Vector3Int(6, 3, 3);
        Put(origin, source);
        for (int distance = 0; distance <= 6; distance++)
            Assert.That(world.GetTileBrightness(origin + Vector3Int.right * distance),
                Is.EqualTo(distance <= 5 ? (6f - distance) / 6f : 0f).Within(0.0001f));
        Assert.That(world.GetTileBrightness(origin + new Vector3Int(3, 0, 3)), Is.Zero);
    }

    [Test]
    public void OpaqueWallsBlockLightAndGlassTransmitsIt()
    {
        source.lightIntensity = 2;
        var origin = new Vector3Int(3, 3, 3);
        Put(origin, source);
        Put(origin + Vector3Int.right, solid);
        Assert.That(world.GetTileBrightness(origin + Vector3Int.right * 2), Is.Zero);
        Put(origin + Vector3Int.right, glass);
        Assert.That(world.GetTileBrightness(origin + Vector3Int.right * 2), Is.EqualTo(1f / 3f).Within(0.0001f));
    }

    [Test]
    public void RemovingAndReloadingSourceRecalculatesLight()
    {
        var origin = new Vector3Int(3, 3, 3);
        Put(origin, source);
        Chunk chunk = world.GetChunkByCoord(0, 0, 0);
        var saved = chunk.GetSaveData();
        Assert.That(world.GetTileBrightness(origin + Vector3Int.right), Is.GreaterThan(0f));
        Put(origin, null);
        Assert.That(world.GetTileBrightness(origin + Vector3Int.right), Is.Zero);
        chunk.LoadSaveData(saved);
        Assert.That(world.GetTileBrightness(origin + Vector3Int.right), Is.EqualTo(5f / 6f).Within(0.0001f));
    }

    [Test]
    public void OverlappingLightsTakeMaximumRatherThanAdding()
    {
        Put(new Vector3Int(2, 3, 3), source);
        Put(new Vector3Int(4, 3, 3), source);
        Assert.That(world.GetTileBrightness(new Vector3Int(3, 3, 3)), Is.EqualTo(5f / 6f).Within(0.0001f));
    }

    [Test]
    public void RoofShadesSunAndMoonAndRemovalRestoresSky()
    {
        world.sunlightLevel = 32;
        world.moonlightLevel = 4;
        var dayNight = typeof(VoxelWorld).GetField("dayNight", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(world);
        var hour = dayNight.GetType().GetField("startHour", BindingFlags.Instance | BindingFlags.NonPublic);
        hour.SetValue(dayNight, 12f);
        var cell = new Vector3Int(3, 3, 3);
        Assert.That(world.GetTileBrightness(cell), Is.EqualTo(1f));
        Put(cell + Vector3Int.up, solid);
        Assert.That(world.GetTileBrightness(cell), Is.GreaterThan(0f).And.LessThan(1f));
        Put(cell + Vector3Int.up, null);
        hour.SetValue(dayNight, 0f);
        Assert.That(world.GetTileBrightness(cell), Is.EqualTo(4f / 32f));
    }

    [Test]
    public void MeshLightUpdatesPreserveGeometryColliderAndTint()
    {
        var cell = new Vector3Int(3, 3, 3);
        solid.blockColor = Color.red;
        Put(cell, solid);
        Chunk chunk = world.GetChunkByCoord(0, 0, 0);
        Invoke(chunk, "Awake");
        chunk.RegenerateMesh();
        Mesh mesh = chunk.GetComponent<MeshFilter>().sharedMesh;
        var vertices = mesh.vertices;
        var colors = mesh.colors;
        Mesh collider = chunk.GetComponent<MeshCollider>().sharedMesh;
        Put(cell + Vector3Int.right * 2, source);
        world.GetTileBrightness(cell);
        Assert.That(mesh.vertices, Is.EqualTo(vertices));
        Assert.That(mesh.colors, Is.EqualTo(colors));
        Assert.That(chunk.GetComponent<MeshCollider>().sharedMesh, Is.SameAs(collider));
        var lighting = new List<Vector2>();
        mesh.GetUVs(1, lighting);
        Assert.That(lighting.Count, Is.EqualTo(mesh.vertexCount));
        Assert.That(lighting.Exists(value => value.x > 0f), Is.True);
        Assert.That(lighting.Exists(value => value != lighting[0]), Is.True);
    }

    private static List<Vector2> LightUvs(Mesh mesh)
    {
        var values = new List<Vector2>();
        mesh.GetUVs(1, values);
        return values;
    }

    [Test]
    public void DeferredGeometryUploadPreservesLightingByVertexAndKeepsAtlasUvs()
    {
        world.sunlightLevel = world.moonlightLevel = 8;
        var first = new Vector3Int(1, 2, 2);
        var remaining = new Vector3Int(5, 2, 2);
        Put(first, solid);
        Put(remaining, solid);
        Chunk chunk = world.GetChunkByCoord(0, 0, 0);
        Invoke(chunk, "Awake");
        world.GetTileBrightness(first);
        chunk.RegenerateMesh();
        var data = (MeshData)typeof(Chunk).GetField("terrainMesh",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(chunk);
        var completed = new Dictionary<(Vector3, Vector3Int), Vector2>();
        Mesh mesh = chunk.GetComponent<MeshFilter>().sharedMesh;
        var oldLight = LightUvs(mesh);
        for (int face = 0; face < data.lightCells.Count; face++)
        for (int v = 0; v < 4; v++)
            completed[(data.vertices[face * 4 + v], data.lightCells[face] - data.lightOwners[face])] =
                oldLight[face * 4 + v];

        data.Clear();
        foreach (Vector3 direction in new[] { Vector3.up, Vector3.down, Vector3.left,
            Vector3.right, Vector3.forward, Vector3.back })
        {
            Invoke(chunk, "AddFace", data, (Vector3)remaining, direction, solid, Vector3.zero, Vector3.one);
            Invoke(chunk, "AddFace", data, new Vector3(3, 2, 2), direction, solid, Vector3.zero, Vector3.one);
        }
        Invoke(chunk, "ApplyMeshLayer", chunk.GetComponent<MeshFilter>(), chunk.GetComponent<MeshCollider>(), data);
        Assert.That(mesh.uv, Is.EqualTo(data.uvs));
        var light = LightUvs(mesh);
        Assert.That(light.Count, Is.EqualTo(mesh.vertexCount));
        for (int face = 0; face < data.lightCells.Count; face++)
        for (int v = 0; v < 4; v++)
        {
            completed.TryGetValue((data.vertices[face * 4 + v],
                data.lightCells[face] - data.lightOwners[face]), out Vector2 expected);
            Assert.That(light[face * 4 + v], Is.EqualTo(expected));
        }
        Assert.That(light.Exists(value => value != Vector2.zero), Is.True);
        Assert.That(light.Exists(value => value == Vector2.zero), Is.True);
    }

    [Test]
    public void PartialLightingUpdateCannotMutatePublishedDataOrOverwriteRemeshedUvs()
    {
        for (int x = 1; x < 7; x += 2)
        for (int z = 1; z < 7; z += 2) Put(new Vector3Int(x, 2, z), solid);
        Chunk chunk = world.GetChunkByCoord(0, 0, 0);
        Invoke(chunk, "Awake");
        chunk.RegenerateMesh();
        var data = (MeshData)typeof(Chunk).GetField("terrainMesh",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(chunk);
        Mesh mesh = chunk.GetComponent<MeshFilter>().sharedMesh;
        var oldLight = LightUvs(mesh);
        var update = ((IEnumerable<int>)typeof(Chunk).GetMethod("RefreshTileLightingSteps",
            BindingFlags.Instance | BindingFlags.NonPublic, null, System.Type.EmptyTypes, null)
            .Invoke(chunk, null)).GetEnumerator();
        Assert.That(update.MoveNext(), Is.True);
        Assert.That(data.lighting, Is.EqualTo(oldLight));
        Assert.That(LightUvs(mesh), Is.EqualTo(oldLight));
        Put(new Vector3Int(1, 2, 1), null);
        chunk.RegenerateMesh();
        var remeshedLight = LightUvs(mesh);
        var atlas = mesh.uv;
        while (update.MoveNext()) { }
        update.Dispose();
        Assert.That(LightUvs(mesh), Is.EqualTo(remeshedLight));
        Assert.That(mesh.uv, Is.EqualTo(atlas));
        Assert.That(remeshedLight.Count, Is.EqualTo(mesh.vertexCount));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BothOpaqueAndTransparentLeavesProducePartialCanopyShade(bool transparent)
    {
        world.sunlightLevel = world.moonlightLevel = 32;
        glass.isTreeLeaf = true;
        glass.isTransparent = transparent;
        var cell = new Vector3Int(3, 2, 3);
        for (int x = 0; x < 8; x++)
        for (int z = 0; z < 8; z++)
        {
            Put(new Vector3Int(x, 4, z), glass);
            Put(new Vector3Int(x, 5, z), glass);
        }
        float shade = world.GetTileBrightness(cell);
        Assert.That(shade, Is.GreaterThan(0.5f).And.LessThan(1f));
        Assert.That(world.GetTileBrightness(new Vector3Int(3, 6, 3)), Is.EqualTo(1f));
    }

    [Test]
    public void SkyLightFallsOffIntoShadeAndSealedRoomsStayDark()
    {
        world.sunlightLevel = world.moonlightLevel = 32;
        for (int x = 0; x < 8; x++)
        for (int z = 0; z < 8; z++)
            Put(new Vector3Int(x, 5, z), solid);
        float edge = world.GetTileBrightness(new Vector3Int(7, 3, 3));
        float inside = world.GetTileBrightness(new Vector3Int(3, 3, 3));
        Assert.That(edge, Is.GreaterThan(inside));
        Assert.That(inside, Is.GreaterThan(0f).And.LessThan(1f));
        var center = new Vector3Int(3, 2, 3);
        foreach (Vector3Int direction in new[] { Vector3Int.up, Vector3Int.down, Vector3Int.left,
            Vector3Int.right, new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1) })
            Put(center + direction, solid);
        Assert.That(world.GetTileBrightness(center), Is.Zero);
    }

    [Test]
    public void CanopyRemovalAndReloadInvalidatesSkyGradientAcrossChunkBoundary()
    {
        world.sunlightLevel = world.moonlightLevel = 32;
        glass.isTreeLeaf = true;
        var leaf = new Vector3Int(8, 5, 3);
        Put(leaf, glass);
        var cell = leaf + Vector3Int.down;
        float shade = world.GetTileBrightness(cell);
        Assert.That(shade, Is.LessThan(1f));
        Chunk chunk = world.GetChunkByCoord(1, 0, 0);
        var saved = chunk.GetSaveData();
        Put(leaf, null);
        Assert.That(world.GetTileBrightness(cell), Is.EqualTo(1f));
        chunk.LoadSaveData(saved);
        Assert.That(world.GetTileBrightness(cell), Is.EqualTo(shade).Within(0.0001f));
    }

    [Test]
    public void TileMaterialPreservesVoxelGraphAtlasAndCutout()
    {
        var original = Resources.Load<Material>("TransparentGraoh");
        Assert.That(original, Is.Not.Null);
        manager.worldMaterial = manager.transparentMaterial = original;
        var cell = new Vector3Int(3, 3, 3);
        Put(cell, glass);
        Chunk chunk = world.GetChunkByCoord(0, 0, 0);
        Invoke(chunk, "Awake");
        chunk.RegenerateMesh();
        var renderer = chunk.transform.Find("TransparentLayer").GetComponent<MeshRenderer>();
        Material tile = renderer.sharedMaterial;
        Assert.That(tile.shader, Is.SameAs(Resources.Load<Shader>("TileLighting")));
        Assert.That(tile.GetTexture("_MainTex"), Is.SameAs(original.GetTexture(
            "_SampleTexture2D_fee840bc78f3444cb4670ec8b44afe41_Texture_1_Texture2D")));
        Assert.That(tile.GetTexture("_MainTex"), Is.Not.Null);
        Assert.That(tile.GetFloat("_AlphaClip"), Is.EqualTo(1f));
        Assert.That(tile.renderQueue, Is.EqualTo(2450));
        Assert.That(tile.FindPass("DepthOnly"), Is.GreaterThanOrEqualTo(0));
        Invoke(chunk, "Start");
        Assert.That(chunk.GetComponent<MeshRenderer>().sharedMaterial.shader, Is.SameAs(tile.shader));
    }
}
