using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class LightingOptimizationTests : TileLightingTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private VoxelWorld World => (VoxelWorld)typeof(TileLightingTests).GetField("world", Private).GetValue(this);
    private BlockData Source => (BlockData)typeof(TileLightingTests).GetField("source", Private).GetValue(this);
    private BlockData Glass => (BlockData)typeof(TileLightingTests).GetField("glass", Private).GetValue(this);
    private BlockData Solid => (BlockData)typeof(TileLightingTests).GetField("solid", Private).GetValue(this);

    [Test]
    public void GroupedSourcesMatchIndependentFloodsWithMixedRangesAndWalls()
    {
        var emitters = new[] { new Vector3Int(2, 2, 2), new Vector3Int(6, 2, 5), new Vector3Int(12, 2, 2) };
        Glass.lightIntensity = 12;
        World.ModifyBlock(emitters[0], Source);
        World.ModifyBlock(emitters[1], Source);
        World.ModifyBlock(emitters[2], Glass);
        for (int y = 0; y < 7; y++)
        for (int z = 0; z < 8; z++)
            if (z != 4) World.ModifyBlock(new Vector3Int(8, y, z), Solid);
        var expected = new Dictionary<Vector3Int, float>();
        var directions = new[] { Vector3Int.up, Vector3Int.down, Vector3Int.left, Vector3Int.right,
            Vector3Int.forward, Vector3Int.back };
        for (int s = 0; s < emitters.Length; s++)
        {
            int radius = s == 2 ? 12 : 5;
            var queue = new Queue<(Vector3Int cell, int distance)>();
            var visited = new HashSet<Vector3Int> { emitters[s] };
            queue.Enqueue((emitters[s], 0));
            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                expected.TryGetValue(node.cell, out float previous);
                expected[node.cell] = Mathf.Max(previous, (radius + 1f - node.distance) / (radius + 1f));
                if (node.distance == radius) continue;
                foreach (var direction in directions)
                {
                    Vector3Int cell = node.cell + direction;
                    if (cell.x < 0 || cell.x >= 16 || cell.y < 0 || cell.y >= 8 || cell.z < 0 || cell.z >= 8 ||
                        !visited.Add(cell)) continue;
                    BlockData block = World.GetBlock(cell);
                    if (block == Source || block == Solid) continue;
                    queue.Enqueue((cell, node.distance + 1));
                }
            }
        }
        for (int x = 0; x < 16; x++)
        for (int y = 0; y < 8; y++)
        for (int z = 0; z < 8; z++)
        {
            var cell = new Vector3Int(x, y, z);
            expected.TryGetValue(cell, out float value);
            Assert.That(World.GetTileBrightness(cell), Is.EqualTo(value).Within(0.00001f), cell.ToString());
        }
    }

    [Test]
    public void WarmedLightingRefreshReusesVertexBuffersWithoutTouchingAtlasOrCollider()
    {
        for (int x = 1; x < 7; x += 2)
        for (int z = 1; z < 7; z += 2) World.ModifyBlock(new Vector3Int(x, 2, z), Solid);
        World.GetTileBrightness(Vector3Int.zero);
        Chunk chunk = World.GetChunkByCoord(0, 0, 0);
        typeof(Chunk).GetMethod("Awake", Private).Invoke(chunk, null);
        chunk.RegenerateMesh();
        var refresh = (Action)typeof(Chunk).GetMethod("RefreshTileLighting", Private)
            .CreateDelegate(typeof(Action), chunk);
        for (int i = 0; i < 6; i++) refresh();
        var mesh = chunk.GetComponent<MeshFilter>().sharedMesh;
        var collider = chunk.GetComponent<MeshCollider>().sharedMesh;
        var atlas = mesh.uv;
        object data = typeof(Chunk).GetField("terrainMesh", Private).GetValue(chunk);
        var values = data.GetType().GetField("lighting", BindingFlags.Instance | BindingFlags.Public);
        object publishedBuffer = values.GetValue(data);
        long calibrationStart = GC.GetAllocatedBytesForCurrentThread();
        var calibration = new byte[4096];
        long calibrationBytes = GC.GetAllocatedBytesForCurrentThread() - calibrationStart;
        GC.KeepAlive(calibration);
        long before = GC.GetAllocatedBytesForCurrentThread();
        refresh();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(values.GetValue(data), Is.Not.SameAs(publishedBuffer));
        refresh();
        Assert.That(values.GetValue(data), Is.SameAs(publishedBuffer), "Published/staging buffers must alternate.");
        if (calibrationBytes >= 4096)
        {
            TestContext.WriteLine($"Warmed lighting refresh: {mesh.vertexCount} vertices, {bytes} managed bytes.");
            Assert.That(bytes, Is.LessThan(8192), "Refresh must allocate iterator overhead, not per-vertex caches.");
        }
        else TestContext.WriteLine("Managed allocation counter unavailable; verified buffer ownership/reuse only.");
        Assert.That(mesh.uv, Is.EqualTo(atlas));
        Assert.That(chunk.GetComponent<MeshCollider>().sharedMesh, Is.SameAs(collider));
    }

    [Test]
    public void CancelledSolverReturnsBuffersAndCannotPublishStaleLight()
    {
        var cell = new Vector3Int(3, 3, 3);
        World.ModifyBlock(cell, Source);
        float published = World.GetTileBrightness(cell);
        object lighting = typeof(VoxelWorld).GetField("tileLighting", Private).GetValue(World);
        var rebuild = lighting.GetType().GetMethod("RebuildSteps", Private);
        var sample = (Func<Vector3Int, Vector2>)typeof(VoxelWorld).GetMethod("SampleTileLighting", Private)
            .CreateDelegate(typeof(Func<Vector3Int, Vector2>), World);
        World.ModifyBlock(cell, null);
        var work = ((IEnumerable<int>)rebuild.Invoke(lighting, new object[] { World, new HashSet<Chunk>() })).GetEnumerator();
        Assert.That(work.MoveNext(), Is.True);
        work.Dispose();
        Assert.That(sample(cell).x, Is.EqualTo(published));
        Assert.That((bool)lighting.GetType().GetField("rebuilding", Private).GetValue(lighting), Is.False);
        Assert.That(World.GetTileBrightness(cell), Is.Zero);
    }

    [Test]
    public void RemovingMaximumRangeSourceClearsItsPreviouslyPublishedFootprint()
    {
        var create = typeof(VoxelWorld).GetMethod("CreateChunkObject", Private);
        create.Invoke(World, new object[] { new Vector3Int(2, 0, 0) });
        create.Invoke(World, new object[] { new Vector3Int(3, 0, 0) });
        Source.lightIntensity = 32;
        var emitter = new Vector3Int(1, 2, 2);
        var distant = new Vector3Int(25, 2, 2);
        World.ModifyBlock(emitter, Source);
        Assert.That(World.GetTileBrightness(distant), Is.GreaterThan(0));
        World.ModifyBlock(emitter, null);
        Assert.That(World.GetTileBrightness(distant), Is.Zero);
    }

    [Test]
    public void InputRevisionChangeDiscardsWholeRegionAndRestoresConsumedDirtyWork()
    {
        var first = new Vector3Int(1, 2, 2);
        var second = new Vector3Int(12, 2, 2);
        World.ModifyBlock(first, Source);
        World.GetTileBrightness(first);
        object lighting = typeof(VoxelWorld).GetField("tileLighting", Private).GetValue(World);
        var sample = (Func<Vector3Int, Vector2>)typeof(VoxelWorld).GetMethod("SampleTileLighting", Private)
            .CreateDelegate(typeof(Func<Vector3Int, Vector2>), World);
        World.ModifyBlock(first, null);
        using (var work = ((IEnumerable<int>)lighting.GetType().GetMethod("RebuildSteps", Private)
                   .Invoke(lighting, new object[] { World, new HashSet<Chunk>() })).GetEnumerator())
        {
            Assert.That(work.MoveNext(), Is.True);
            World.ModifyBlock(second, Source);
            while (work.MoveNext()) { }
        }
        Assert.That(sample(first).x, Is.EqualTo(1));
        Assert.That(sample(second).x, Is.Zero);
        Assert.That(World.GetTileBrightness(first), Is.Zero);
        Assert.That(World.GetTileBrightness(second), Is.EqualTo(1));
        Assert.That((long)lighting.GetType().GetField("pooledBytes", Private).GetValue(lighting),
            Is.LessThanOrEqualTo(16 * 1024 * 1024));
    }

    [Test]
    public void PlayerLoadingWaitsForPublishedLightAndCompletedVertexUpload()
    {
        var player = new GameObject("Lighting loading player");
        try
        {
            var cell = new Vector3Int(3, 3, 3);
            World.ModifyBlock(cell, Source);
            World.player = player.transform;
            typeof(VoxelWorld).GetField("pendingColonyRestore", Private).SetValue(World, new ColonySave
            {
                hasPlayer = true, player = new ColonySave.PlayerState { position = new Vector3(4, 3, 3) }
            });
            typeof(VoxelWorld).GetField("spawnPending", Private).SetValue(World, true);
            var finish = typeof(VoxelWorld).GetMethod("TryFinishPlayerSpawn", Private);
            var chunk = World.GetChunkByCoord(0, 0, 0);
            typeof(Chunk).GetMethod("Awake", Private).Invoke(chunk, null);
            finish.Invoke(World, null);
            Assert.That(World.IsPlayerSpawnPending, Is.True);
            Assert.That(World.IsInitialLightingPending, Is.False, "Geometry must finish before lighting starts.");
            chunk.RegenerateMesh();
            ((HashSet<Vector3Int>)typeof(VoxelWorld).GetField("chunksMeshQueued", Private).GetValue(World))
                .Remove(Vector3Int.zero);
            finish.Invoke(World, null);
            Assert.That(World.IsPlayerSpawnPending, Is.True, "Geometry alone must not release the player.");
            Assert.That(World.IsInitialLightingPending, Is.True);
            var work = ((IEnumerable<int>)typeof(VoxelWorld).GetMethod("TileLightingSteps", Private)
                .Invoke(World, null)).GetEnumerator();
            try
            {
                Assert.That(work.MoveNext(), Is.True);
                typeof(VoxelWorld).GetField("tileLightingWork", Private).SetValue(World, work);
                finish.Invoke(World, null);
                Assert.That(World.IsPlayerSpawnPending, Is.True, "A partially computed light region is not ready.");
                while (work.MoveNext()) { }
            }
            finally
            {
                work.Dispose();
                typeof(VoxelWorld).GetField("tileLightingWork", Private).SetValue(World, null);
            }
            Assert.That(chunk.GetComponent<MeshFilter>().sharedMesh.uv2,
                Has.Some.Matches<Vector2>(light => light.x > 0f));
            finish.Invoke(World, null);
            Assert.That(World.IsPlayerSpawnPending, Is.False);
            Assert.That(player.transform.position, Is.EqualTo(new Vector3(4, 3, 3)));
        }
        finally { UnityEngine.Object.DestroyImmediate(player); }
    }

    [TestCase(8)]
    [TestCase(16)]
    [TestCase(32)]
    public void IndexedPropagationCrossesAllSixChunkBoundaries(int size)
    {
        typeof(VoxelWorld).GetField("runtimeChunkSize", Private).SetValue(World, size);
        foreach (Chunk chunk in World.ActiveChunks)
            typeof(Chunk).GetMethod("InitializeStorage", Private).Invoke(chunk, new object[] { size });
        var create = typeof(VoxelWorld).GetMethod("CreateChunkObject", Private);
        var center = new Vector3Int(-1, 1, -1);
        create.Invoke(World, new object[] { center });
        var directions = new[] { Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down,
            Vector3Int.forward, Vector3Int.back };
        foreach (var direction in directions) create.Invoke(World, new object[] { center + direction });
        foreach (var direction in directions)
        {
            var local = Vector3Int.one * (size / 2);
            for (int axis = 0; axis < 3; axis++)
                if (direction[axis] != 0) local[axis] = direction[axis] > 0 ? size - 1 : 0;
            Vector3Int source = center * size + local;
            World.ModifyBlock(source, Source);
            Assert.That(World.GetTileBrightness(source + direction * 2), Is.EqualTo(4f / 6f).Within(0.00001f),
                $"Direction {direction}, size {size}");
            World.ModifyBlock(source, null);
            Assert.That(World.GetTileBrightness(source + direction * 2), Is.Zero);
        }
    }

    [Test]
    public void InitialLightingFreezesBackgroundGenerationUntilItsUploadsFinish()
    {
        var player = new GameObject("Loading generation player");
        try
        {
            World.player = player.transform;
            typeof(VoxelWorld).GetField("pendingColonyRestore", Private).SetValue(World, new ColonySave
            {
                hasPlayer = true, player = new ColonySave.PlayerState { position = new Vector3(3, 3, 3) }
            });
            typeof(VoxelWorld).GetField("spawnPending", Private).SetValue(World, true);
            typeof(VoxelWorld).GetMethod("ProcessTileLighting", Private).Invoke(World, null);
            Assert.That(typeof(VoxelWorld).GetField("tileLightingWork", Private).GetValue(World), Is.Null);
            var chunk = World.GetChunkByCoord(0, 0, 0);
            typeof(Chunk).GetMethod("Awake", Private).Invoke(chunk, null);
            chunk.RegenerateMesh();
            var creation = (List<Vector3Int>)typeof(VoxelWorld).GetField("creationList", Private).GetValue(World);
            creation.Add(new Vector3Int(20, 0, 0));
            var background = (System.Collections.IEnumerator)typeof(VoxelWorld)
                .GetMethod("ProcessWorldQueues", Private).Invoke(World, null);
            try
            {
                Assert.That(background.MoveNext(), Is.True);
                Assert.That(creation, Has.Count.EqualTo(1), "Initial lighting must not compete with distant generation.");
                Assert.That(World.IsPlayerSpawnPending, Is.True);
                World.GetTileBrightness(Vector3Int.zero);
                Assert.That(background.MoveNext(), Is.True);
                Assert.That(World.IsPlayerSpawnPending, Is.False);
                Assert.That(creation, Has.Count.EqualTo(1), "Background generation resumes on a later frame.");
            }
            finally { (background as IDisposable)?.Dispose(); }
        }
        finally { UnityEngine.Object.DestroyImmediate(player); }
    }

    [Test]
    public void SavedSpawnQueuesBoundedLightingNeighbourhoodBeforeBackgroundTerrain()
    {
        typeof(VoxelWorld).GetField("pendingColonyRestore", Private).SetValue(World, new ColonySave
        {
            hasPlayer = true, player = new ColonySave.PlayerState { position = new Vector3(-3, 35, 12) }
        });
        typeof(VoxelWorld).GetField("spawnPending", Private).SetValue(World, true);
        typeof(VoxelWorld).GetMethod("RefreshSpawnChunks", Private).Invoke(World, null);
        var required = (HashSet<Vector3Int>)typeof(VoxelWorld).GetField("spawnChunks", Private).GetValue(World);
        int radius = Mathf.CeilToInt(16f / World.ChunkSize);
        var center = new Vector3Int(-1, 35 / World.ChunkSize, 12 / World.ChunkSize);
        Assert.That(required.Count, Is.EqualTo((radius * 2 + 1) * (radius * 2 + 1) * 3));
        Assert.That(required.Contains(center + new Vector3Int(-radius, -1, radius)), Is.True);
        Assert.That(required.Contains(center + new Vector3Int(radius, 1, -radius)), Is.True);
        Assert.That(required.Contains(center + Vector3Int.right * (radius + 1)), Is.False);
    }

    [Test]
    public void SkyColumnScannerMatchesIndependentVerticalTransmission()
    {
        var create = typeof(VoxelWorld).GetMethod("CreateChunkObject", Private);
        create.Invoke(World, new object[] { Vector3Int.up });
        Glass.isTreeLeaf = true;
        World.ModifyBlock(new Vector3Int(3, 11, 3), Glass);
        World.ModifyBlock(new Vector3Int(3, 9, 3), Glass);
        World.ModifyBlock(new Vector3Int(3, 4, 3), Solid);
        var levels = new float[Chunk.WORLD_HEIGHT];
        var scan = (IEnumerable<int>)typeof(VoxelWorld).GetMethod("FillLightingSkyColumnSteps", Private)
            .Invoke(World, new object[] { 3, 3, levels });
        int slices = 0;
        foreach (int step in scan) slices++;
        Assert.That(slices, Is.GreaterThan(0));
        float transmission = 1f;
        for (int y = Chunk.WORLD_HEIGHT - 1; y >= 0; y--)
        {
            if (y == 11 || y == 9) transmission *= 0.8f;
            if (y == 4) transmission = 0f;
            Assert.That(levels[y], Is.EqualTo(transmission).Within(0.00001f), $"Height {y}");
        }
    }

    [Test]
    public void SkylightReachesConfiguredDarkestBrightnessAtTenSteps()
    {
        World.skyLightRange = 10;
        World.sunlightLevel = World.moonlightLevel = 32;
        for (int x = 1; x < 16; x++)
        for (int z = 0; z < 8; z++)
            World.ModifyBlock(new Vector3Int(x, 4, z), Solid);
        for (int distance = 0; distance <= 12; distance++)
            Assert.That(World.GetTileBrightness(new Vector3Int(distance, 3, 3)),
                Is.EqualTo(Mathf.Max(0f, 1f - distance / 10f)).Within(0.00001f), $"Step {distance}");
        World.minimumTileBrightness = 0.2f;
        Assert.That(World.GetTileBrightness(new Vector3Int(10, 3, 3)), Is.EqualTo(0.2f).Within(0.00001f));
        Assert.That(World.GetTileBrightness(new Vector3Int(0, 3, 3)), Is.EqualTo(1f).Within(0.00001f));
        World.skyLightRange = 16;
        World.minimumTileBrightness = 0f;
        Assert.That(World.GetTileBrightness(new Vector3Int(10, 3, 3)), Is.EqualTo(6f / 16f).Within(0.00001f),
            "Changing the inspector range must rebuild cached propagation.");
    }

    [Test]
    public void LeafTransmissionSettingsInvalidateCachedSkyWithoutChangingSourceRange()
    {
        World.sunlightLevel = World.moonlightLevel = 32;
        Glass.isTreeLeaf = true;
        for (int x = 0; x < 16; x++)
        for (int z = 0; z < 8; z++)
        {
            World.ModifyBlock(new Vector3Int(x, 5, z), Glass);
            World.ModifyBlock(new Vector3Int(x, 6, z), Glass);
        }
        Assert.That(World.GetTileBrightness(new Vector3Int(6, 3, 3)), Is.EqualTo(0.64f).Within(0.00001f));
        World.leafSkyTransmission = 0.5f;
        Assert.That(World.GetTileBrightness(new Vector3Int(6, 3, 3)), Is.EqualTo(0.25f).Within(0.00001f));
        World.sunlightLevel = World.moonlightLevel = 0;
        World.ModifyBlock(new Vector3Int(3, 2, 3), Source);
        Assert.That(World.GetTileBrightness(new Vector3Int(8, 2, 3)), Is.EqualTo(1f / 6f).Within(0.00001f));
        Assert.That(World.GetTileBrightness(new Vector3Int(9, 2, 3)), Is.Zero);
    }

    [Test]
    public void InspectorBrightnessControlsMatchShaderAndDoNotQueueRelighting()
    {
        World.GetTileBrightness(Vector3Int.zero);
        World.minimumTileBrightness = 0.2f;
        World.lightingContrast = 2f;
        World.blockLightBrightness = 0.5f;
        var evaluate = (Func<Vector2, float>)typeof(VoxelWorld).GetMethod("EvaluateTileBrightness", Private)
            .CreateDelegate(typeof(Func<Vector2, float>), World);
        Assert.That(evaluate(Vector2.zero), Is.EqualTo(0.2f).Within(0.00001f));
        Assert.That(evaluate(new Vector2(1, 0)), Is.EqualTo(0.4f).Within(0.00001f));
        Assert.That(typeof(VoxelWorld).GetField("tileLightingDirty", Private).GetValue(World), Is.False);
        var material = new Material(Resources.Load<Shader>("TileLighting"));
        try
        {
            typeof(VoxelWorld).GetMethod("ApplyLightingSettings", Private).Invoke(World, new object[] { material });
            Assert.That(material.GetFloat("_TileMinimumBrightness"), Is.EqualTo(0.2f));
            Assert.That(material.GetFloat("_TileLightingContrast"), Is.EqualTo(2f));
            Assert.That(material.GetFloat("_TileBlockBrightness"), Is.EqualTo(0.5f));
        }
        finally { UnityEngine.Object.DestroyImmediate(material); }
    }
}
