using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

public class LiquidRenderingTests
{
    private GameObject root;
    private BlockManager previousManager;
    private BlockManager manager;
    private VoxelWorld world;
    private BlockData water;
    private BlockData solid;
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static object Invoke(object target, string name, params object[] args) =>
        Array.Find(target.GetType().GetMethods(PrivateInstance),
            method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(target, args);

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Liquid rendering tests");
        root.SetActive(false);
        manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        water = ScriptableObject.CreateInstance<BlockData>();
        water.name = water.blockName = "Test water";
        water.isLiquid = true;
        solid = ScriptableObject.CreateInstance<BlockData>();
        solid.name = solid.blockName = "Test solid";
        var registry = new BlockData[256];
        registry[1] = water;
        registry[2] = solid;
        typeof(BlockManager).GetField("idToBlock", PrivateInstance).SetValue(manager, registry);
        var names = (Dictionary<string, byte>)typeof(BlockManager).GetField("nameToId", PrivateInstance).GetValue(manager);
        names.Add(water.name, 1);
        names.Add(solid.name, 2);
        world = root.AddComponent<VoxelWorld>();
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(water);
        Object.DestroyImmediate(solid);
        BlockManager.Instance = previousManager;
    }

    private Chunk CreateChunk(Vector3Int coord)
    {
        Invoke(world, "CreateChunkObject", coord);
        Chunk chunk = world.GetChunkByCoord(coord.x, coord.y, coord.z);
        Invoke(chunk, "Awake");
        return chunk;
    }

    private void PutWater(Chunk chunk, int x, int y, int z, byte level)
    {
        chunk.SetBlock(x, y, z, water);
        chunk.SetFluidLevel(x, y, z, level);
    }

    private static MeshData Liquid(Chunk chunk) =>
        (MeshData)typeof(Chunk).GetField("liquidMesh", PrivateInstance).GetValue(chunk);

    private static int Face(Chunk chunk, Vector3Int owner, Vector3Int direction)
    {
        MeshData data = Liquid(chunk);
        for (int i = 0; i < data.lightOwners.Count; i++)
            if (data.lightOwners[i] == owner && data.lightCells[i] - owner == direction) return i;
        return -1;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SideContainsOnlyVisibleHeightStripAndUsesEffectiveNeighborHeight(bool acrossBoundary)
    {
        Chunk left = CreateChunk(Vector3Int.zero);
        Chunk right = acrossBoundary ? CreateChunk(Vector3Int.right) : left;
        int x = acrossBoundary ? left.Size - 1 : 3;
        int nx = acrossBoundary ? 0 : x + 1;
        PutWater(left, x, 3, 3, 200);
        PutWater(right, nx, 3, 3, 80);
        left.RegenerateMesh();
        int face = Face(left, new Vector3Int(x, 3, 3), Vector3Int.right);
        Assert.That(face, Is.GreaterThanOrEqualTo(0));
        var vertices = Liquid(left).vertices;
        Assert.That(vertices[face * 4].y, Is.EqualTo(3f + 200f / 255f).Within(0.0001f));
        Assert.That(vertices[face * 4 + 2].y, Is.EqualTo(3f + 80f / 255f).Within(0.0001f));
        right.RegenerateMesh();
        Assert.That(Face(right, new Vector3Int(x + 1, 3, 3), Vector3Int.left), Is.EqualTo(-1));

        PutWater(right, nx, 4, 3, 40);
        left.RegenerateMesh();
        Assert.That(Face(left, new Vector3Int(x, 3, 3), Vector3Int.right), Is.EqualTo(-1));
    }

    [Test]
    public void VerticalNeighborsCullTouchingFacesAcrossChunkBoundary()
    {
        Chunk lower = CreateChunk(Vector3Int.zero);
        Chunk upper = CreateChunk(Vector3Int.up);
        int y = lower.Size - 1;
        PutWater(lower, 3, y, 3, 40);
        PutWater(upper, 3, 0, 3, 200);
        lower.RegenerateMesh();
        upper.RegenerateMesh();
        Assert.That(Face(lower, new Vector3Int(3, y, 3), Vector3Int.up), Is.EqualTo(-1));
        Assert.That(Face(upper, new Vector3Int(3, y + 1, 3), Vector3Int.down), Is.EqualTo(-1));
        Assert.That(Face(upper, new Vector3Int(3, y + 1, 3), Vector3Int.up), Is.GreaterThanOrEqualTo(0));
        lower.SetBlock(3, y, 3, null);
        upper.RegenerateMesh();
        Assert.That(Face(upper, new Vector3Int(3, y + 1, 3), Vector3Int.down), Is.GreaterThanOrEqualTo(0));
    }

    [Test]
    public void NegativeChunkBoundaryUsesActualNeighborLevel()
    {
        Chunk current = CreateChunk(Vector3Int.zero);
        Chunk neighbor = CreateChunk(Vector3Int.left);
        PutWater(current, 0, 3, 3, 190);
        PutWater(neighbor, neighbor.Size - 1, 3, 3, 60);
        current.RegenerateMesh();
        int face = Face(current, new Vector3Int(0, 3, 3), Vector3Int.left);
        Assert.That(face, Is.GreaterThanOrEqualTo(0));
        Assert.That(Liquid(current).vertices[face * 4 + 2].y, Is.EqualTo(3f + 60f / 255f).Within(0.0001f));
    }

    [Test]
    public void SmallConservedLiquidLevelsRemainVisible()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        PutWater(chunk, 3, 3, 3, 1);
        chunk.RegenerateMesh();
        int face = Face(chunk, new Vector3Int(3, 3, 3), Vector3Int.up);
        Assert.That(face, Is.GreaterThanOrEqualTo(0));
        Assert.That(Liquid(chunk).vertices[face * 4].y, Is.EqualTo(3f + 1f / 255f).Within(0.0001f));
    }

    [Test]
    public void LightingRefreshKeepsLiquidMaterialTransparent()
    {
        manager.worldMaterial = Resources.Load<Material>("TransparentGraoh");
        Assert.That(manager.worldMaterial, Is.Not.Null);
        Chunk chunk = CreateChunk(Vector3Int.zero);
        PutWater(chunk, 3, 3, 3, 200);
        chunk.RegenerateMesh();
        var renderer = chunk.transform.Find("LiquidLayer").GetComponent<MeshRenderer>();
        Material liquid = renderer.sharedMaterial;
        Assert.That(liquid.renderQueue, Is.EqualTo((int)UnityEngine.Rendering.RenderQueue.Transparent));
        Assert.That(liquid.GetFloat("_ZWrite"), Is.EqualTo(0f));
        Invoke(chunk, "RefreshTileLighting");
        Assert.That(renderer.sharedMaterial, Is.SameAs(liquid));
    }

    [Test]
    public void LiquidOnlyRemeshPreservesTerrainAndInvalidatesPendingLighting()
    {
        Chunk chunk = CreateChunk(Vector3Int.zero);
        chunk.SetBlock(1, 1, 1, solid);
        for (int x = 1; x < 7; x++)
        for (int z = 1; z < 7; z++)
            PutWater(chunk, x, 3, z, 200);
        chunk.RegenerateMesh();
        var terrain = chunk.GetComponent<MeshFilter>().sharedMesh;
        var collider = chunk.GetComponent<MeshCollider>();
        Vector3[] terrainVertices = terrain.vertices;
        var revision = typeof(Chunk).GetProperty("MeshRevision", PrivateInstance);
        int before = (int)revision.GetValue(chunk);
        var steps = (IEnumerable<int>)Invoke(chunk, "RefreshTileLightingSteps");
        var iterator = steps.GetEnumerator();
        Assert.That(iterator.MoveNext(), Is.True);
        chunk.SetFluidLevel(3, 3, 3, 100);
        Invoke(chunk, "RegenerateLiquidMesh");
        Assert.That((int)revision.GetValue(chunk), Is.EqualTo(before + 1));
        while (iterator.MoveNext()) { }
        iterator.Dispose();
        Assert.That(chunk.GetComponent<MeshFilter>().sharedMesh, Is.SameAs(terrain));
        Assert.That(collider.sharedMesh, Is.SameAs(terrain));
        Assert.That(terrain.vertices, Is.EqualTo(terrainVertices));
        int face = Face(chunk, new Vector3Int(3, 3, 3), Vector3Int.up);
        Assert.That(Liquid(chunk).vertices[face * 4].y, Is.EqualTo(3f + 100f / 255f).Within(0.0001f));
        for (int x = 1; x < 7; x++)
        for (int z = 1; z < 7; z++)
            chunk.SetBlock(x, 3, z, null);
        Invoke(chunk, "RegenerateLiquidMesh");
        Assert.That(chunk.transform.Find("LiquidLayer").GetComponent<MeshFilter>().sharedMesh.vertexCount, Is.Zero);
        Assert.That(collider.sharedMesh, Is.SameAs(terrain));
    }
}
