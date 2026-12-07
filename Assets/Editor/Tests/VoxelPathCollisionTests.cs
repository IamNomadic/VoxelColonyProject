using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

public class VoxelPathCollisionTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private GameObject root;
    private BlockManager previousManager;
    private BlockData water;
    private BlockData solid;
    private BlockData partial;
    private VoxelWorld world;
    private Chunk chunk;

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Voxel path collision tests");
        root.SetActive(false);
        var manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;

        water = ScriptableObject.CreateInstance<BlockData>();
        water.name = water.blockName = "Path test water";
        water.isLiquid = true;
        solid = ScriptableObject.CreateInstance<BlockData>();
        solid.name = solid.blockName = "Path test solid";
        partial = ScriptableObject.CreateInstance<BlockData>();
        partial.name = partial.blockName = "Path test partial";

        var registry = new BlockData[256];
        registry[1] = water;
        registry[2] = solid;
        registry[3] = partial;
        typeof(BlockManager).GetField("idToBlock", PrivateInstance).SetValue(manager, registry);
        var names = (Dictionary<string, byte>)typeof(BlockManager)
            .GetField("nameToId", PrivateInstance).GetValue(manager);
        names.Add(water.name, 1);
        names.Add(solid.name, 2);
        names.Add(partial.name, 3);

        world = root.AddComponent<VoxelWorld>();
        Invoke(world, "CreateChunkObject", Vector3Int.zero);
        chunk = world.GetChunkByCoord(0, 0, 0);
        Invoke(chunk, "Awake");
    }

    [TearDown]
    public void TearDown()
    {
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(water);
        Object.DestroyImmediate(solid);
        Object.DestroyImmediate(partial);
        BlockManager.Instance = previousManager;
    }

    [Test]
    public void WaterDoesNotCountAsGroundOrBlockPawnMovement()
    {
        chunk.SetBlock(3, 1, 3, water);
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.False);

        chunk.SetBlock(3, 1, 3, solid);
        chunk.SetBlock(3, 2, 3, water);
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.True);

        chunk.SetBlock(3, 2, 3, null);
        chunk.SetBlock(3, 3, 3, water);
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.True);
    }

    [Test]
    public void PartialBlockBoundsDeterminePawnClearanceAndSupport()
    {
        chunk.SetBlock(3, 1, 3, solid);
        partial.boundsMax = new Vector3(1f, 0.1f, 1f);
        chunk.SetBlock(3, 2, 3, partial);
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.True);

        partial.boundsMax = new Vector3(1f, 0.5f, 1f);
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.False);

        chunk.SetBlock(3, 2, 3, null);
        partial.boundsMin = new Vector3(0f, 0f, 0f);
        chunk.SetBlock(3, 1, 3, partial);
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.False);

        partial.boundsMin = new Vector3(0f, 0.5f, 0f);
        partial.boundsMax = Vector3.one;
        Assert.That(VoxelPathHelper.IsWalkable(world, new Vector3(3, 2, 3), false), Is.True);
    }

    private static object Invoke(object target, string name, params object[] args) =>
        Array.Find(target.GetType().GetMethods(PrivateInstance),
            method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(target, args);
}