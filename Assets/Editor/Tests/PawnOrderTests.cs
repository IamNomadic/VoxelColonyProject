using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

public class PawnOrderTests
{
    [Test]
    public void TerrainMutationRejectsUnloadedAndUnregisteredBlocksWithoutChangingStorage()
    {
        var root = new GameObject("Mutation test");
        root.SetActive(false);
        var previousManager = BlockManager.Instance;
        var unknown = ScriptableObject.CreateInstance<BlockData>();
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            var world = root.AddComponent<VoxelWorld>();
            var stone = manager.FindByKey("Stone");
            Assert.That(world.TryModifyBlock(Vector3.zero, stone, out string error), Is.False);
            Assert.That(error, Does.Contain("unloaded"));
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            Assert.That(world.TryModifyBlock(Vector3.zero, unknown, out error), Is.False);
            Assert.That(error, Does.Contain("unregistered"));
            Assert.That(world.GetBlock(Vector3.zero), Is.Null);
            Assert.That(world.TryModifyBlock(Vector3.zero, stone, out error), Is.True);
            Assert.That(error, Is.Null);
            Assert.That(world.GetBlock(Vector3.zero), Is.SameAs(stone));
        }
        finally
        {
            Object.DestroyImmediate(unknown);
            Object.DestroyImmediate(root);
            BlockManager.Instance = previousManager;
        }
    }

    [TestCase(8)]
    [TestCase(16)]
    [TestCase(32)]
    public void MicroModelLoadsLegacyResolutionBeforeMeshing(int resolution)
    {
        var model = ScriptableObject.CreateInstance<VoxelModelSO>();
        var voxels = new Color32[resolution * resolution * resolution];
        voxels[voxels.Length - 1] = new Color32(100, 50, 25, 255);
        var json = new TextAsset(JsonUtility.ToJson(new MicroModelData { voxels = voxels }));
        try
        {
            model.modelJson = json;
            model.resolution = 1;
            Assert.That(model.Resolution, Is.EqualTo(resolution));
            Assert.That(model.GetVoxel(resolution - 1, resolution - 1, resolution - 1).a, Is.EqualTo(255));
            Assert.That(model.GetVoxel(resolution, 0, 0).a, Is.Zero);
        }
        finally
        {
            Object.DestroyImmediate(model);
            Object.DestroyImmediate(json);
        }
    }

    [Test]
    public void PlacementTargetsAdjacentCellForInsetMicroSurfacesAndFullBlocks()
    {
        var getPlacementCell = typeof(GameModeController).GetMethod("GetPlacementCell",
            BindingFlags.Static | BindingFlags.NonPublic);
        foreach (var cell in new[] { new Vector3Int(2, 2, 2), new Vector3Int(-2, 2, -2) })
        foreach (var normal in new[]
                 {
                     Vector3Int.up, Vector3Int.down, Vector3Int.left,
                     Vector3Int.right, Vector3Int.forward, Vector3Int.back
                 })
        foreach (float extent in new[] { 0.125f, 0.5f })
        {
            Vector3 point = (Vector3)cell + Vector3.one * 0.5f + (Vector3)normal * extent;
            Assert.That(getPlacementCell.Invoke(null, new object[] { point, (Vector3)normal }),
                Is.EqualTo(cell + normal));
        }
    }

    [TestCase("CraftingStation")]
    [TestCase("Test16XBlock")]
    [TestCase("Test32XBlock")]
    [TestCase("Torch")]
    public void MicroModelPlacementProducesVisibleMeshAndColliderOnFirstUse(string key)
    {
        var root = new GameObject("Micro model placement test");
        root.SetActive(false);
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            manager.atlasGridSize = 8;
            var block = manager.FindByKey(key);
            Assert.That(block, Is.Not.Null);
            Assert.That(block.CanPlace, Is.True);
            Assert.That(block.voxelModel, Is.Not.Null);
            SetField(block.voxelModel, "cachedVoxels", null);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var cell = new Vector3Int(2, 2, 2);
            world.ModifyBlock(cell, block);
            Assert.That(world.GetBlock(cell), Is.SameAs(block));
            var chunk = world.GetChunkByCoord(0, 0, 0);
            SetField(chunk, "terrainFilter", chunk.GetComponent<MeshFilter>());
            SetField(chunk, "terrainCollider", chunk.GetComponent<MeshCollider>());
            chunk.RegenerateMesh();
            var mesh = chunk.GetComponent<MeshFilter>().sharedMesh;
            Assert.That(mesh, Is.Not.Null);
            Assert.That(mesh.vertexCount, Is.GreaterThan(0));
            Assert.That(chunk.GetComponent<MeshCollider>().sharedMesh, Is.SameAs(mesh));
            Assert.That(mesh.bounds.min.x, Is.GreaterThanOrEqualTo(cell.x));
            Assert.That(mesh.bounds.max.x, Is.LessThanOrEqualTo(cell.x + 1));
            Assert.That(mesh.uv[0], Is.EqualTo((block.GetUV(Vector3.up) + Vector2.one * 0.5f) / manager.atlasGridSize));
            if (key == "CraftingStation") Assert.That(mesh.bounds.size.y, Is.GreaterThan(0.5f));
        }
        finally
        {
            foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true))
                if (filter.sharedMesh != null)
                    Object.DestroyImmediate(filter.sharedMesh);
            var manager = root.GetComponent<BlockManager>();
            if (manager != null)
                foreach (var color in manager.colorPalette)
                    Object.DestroyImmediate(color);
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
        }
    }

    private GameObject pawnObject;
    private Pawn pawn;
    private PawnJobTracker tracker;

    [TestCase(PawnZoneKind.Home, 0.20f, 0.90f, 0.35f)]
    [TestCase(PawnZoneKind.Allowed, 0.15f, 0.70f, 1f)]
    [TestCase(PawnZoneKind.Avoid, 1f, 0.75f, 0.16f)]
    [TestCase(PawnZoneKind.Forbidden, 1f, 0.24f, 0.25f)]
    [TestCase(PawnZoneKind.Hunting, 0.90f, 0.30f, 0.75f)]
    [TestCase(PawnZoneKind.ChopTrees, 0.65f, 0.40f, 0.16f)]
    public void NewZonesUseDistinctMatchingColorsAndQuarterOpacity(PawnZoneKind kind, float red, float green,
        float blue)
    {
        var zone = new PawnZone(kind, Vector3Int.zero, Vector3Int.one);
        Assert.That(zone.Tint, Is.EqualTo(new Color(red, green, blue, 0.095f)));
        Assert.That(zone.OutlineColor, Is.EqualTo(new Color(red, green, blue)));
        Assert.That(zone.ShowTint, Is.True);
        Assert.That(zone.TintEdgesOnly, Is.True);
        Assert.That(zone.ShowOutline, Is.False);
        var previewColor = typeof(Mode_Commander)
            .GetMethod("GetZoneColor", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { kind });
        Assert.That(previewColor, Is.EqualTo(zone.OutlineColor));
    }

    [Test]
    public void CraftingUsesNearbyInventoriesAndRestoresProgressWithoutReservingItems()
    {
        var root = new GameObject("Crafting terrain");
        root.SetActive(false);
        var donorObject = new GameObject("Crafting donor");
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        CraftingRecipe higherTierRecipe = null;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            var station = manager.FindByKey("CraftingStation");
            var recipe = CraftingRecipe.Resolve("StonePickaxe");
            Assert.That(station.craftingTier, Is.EqualTo(1));
            Assert.That(recipe.tier, Is.EqualTo(1));
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunk = root.AddComponent<Chunk>();
            typeof(Chunk).GetMethod("InitializeStorage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(chunk, new object[] { 8 });
            var blocks = (byte[])GetField(chunk, "blocks");
            for (int x = 1; x <= 7; x++) blocks[x + 8 * 2] = manager.GetBlockId(recipe.ingredients[1].item);
            blocks[2 + 8 * (2 + 8)] = manager.GetBlockId(station);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var stationPos = new Vector3Int(2, 1, 2);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(5, 1, 2));
            pawn.data = pawnData;
            var donor = donorObject.AddComponent<Pawn>();
            SetField(donor, "<World>k__BackingField", world);
            SetField(donor, "<LogicalGridPos>k__BackingField", new Vector3Int(7, 1, 3));
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(donor, null);
            for (int i = 0; i < pawn.inventory.Length; i++)
            {
                pawn.inventory[i] = new InventorySlot();
                donor.inventory[i] = new InventorySlot();
            }

            pawn.inventory[0] = new InventorySlot { block = recipe.ingredients[0].item, count = 2 };
            donor.inventory[0] = new InventorySlot { block = recipe.ingredients[1].item, count = 3 };
            var job = new Job(JobDef.Craft, stationPos);
            SetField(job, "Recipe", recipe);
            SetField(job, "CraftStation", station);
            tracker.QueueJob(job);
            tracker.ExecuteTracker(0.1f);
            Assert.That(pawn.IsMoving, Is.True);
            for (int i = 0; i < 8 && !tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).finished; i++)
            {
                SetField(pawn, "<IsMoving>k__BackingField", false);
                tracker.ExecuteTracker(0.1f);
            }

            Assert.That(tracker.CraftStatus(stationPos), Is.Null);
            Assert.That(tracker.IsCraftingAtStation, Is.False);
            Assert.That(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).finished, Is.True);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(2));
            Assert.That(donor.inventory[0].count, Is.EqualTo(3));

            SetField(donor, "<LogicalGridPos>k__BackingField", new Vector3Int(7, 1, 2));
            tracker.QueueJob(job);
            tracker.ExecuteTracker(1f);
            SetField(donor, "<LogicalGridPos>k__BackingField", new Vector3Int(7, 1, 3));
            tracker.ExecuteTracker(1f);
            Assert.That(tracker.CraftStatus(stationPos), Is.Null);
            Assert.That(tracker.IsCraftingAtStation, Is.False);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(2));
            Assert.That(donor.inventory[0].count, Is.EqualTo(3));
            SetField(donor, "<LogicalGridPos>k__BackingField", new Vector3Int(7, 1, 2));
            tracker.QueueJob(job);
            tracker.ExecuteTracker(2f);
            var saved = tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>());
            Assert.That(saved.progress, Is.EqualTo(2f));
            Assert.That(saved.craftWorking, Is.True);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(2));
            pawn.Possess();
            pawn.RequestStepAway(stationPos);
            Assert.That(pawn.IsPossessed, Is.False);
            Assert.That(GetField(pawn, "hasYieldRequest"), Is.False);

            saved = JsonUtility.FromJson<ColonySave.TrackerState>(JsonUtility.ToJson(saved));
            tracker.ClearJobs();
            tracker.RestoreState(saved, new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>());
            tracker.ExecuteTracker(3f);
            Assert.That(pawn.HasItem(recipe.ingredients[0].item), Is.False);
            Assert.That(donor.inventory[0].IsEmpty, Is.True);
            Assert.That(pawn.HasItem(recipe.output), Is.True);

            pawn.inventory[0] = new InventorySlot { block = recipe.ingredients[0].item, count = 2 };
            donor.inventory[0] = new InventorySlot { block = recipe.ingredients[1].item, count = 3 };
            tracker.QueueJob(job);
            tracker.ExecuteTracker(1f);
            Assert.That(tracker.CancelCraft(stationPos), Is.True);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(2));
            Assert.That(donor.inventory[0].count, Is.EqualTo(3));

            SetField(donor, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 2));
            var otherTracker = new PawnJobTracker(donor);
            SetField(donor, "<JobTracker>k__BackingField", otherTracker);
            var otherJob = new Job(JobDef.Craft, stationPos);
            SetField(otherJob, "Recipe", recipe);
            SetField(otherJob, "CraftStation", station);
            tracker.QueueJob(job);
            otherTracker.QueueJob(otherJob);
            tracker.ExecuteTracker(1f);
            otherTracker.ExecuteTracker(1f);
            Assert.That(otherTracker.CraftStatus(stationPos), Is.EqualTo("Waiting for another crafter"));
            Assert.That(otherTracker.IsCraftingAtStation, Is.True);
            Assert.That(tracker.CancelCraft(stationPos), Is.True);
            otherTracker.ExecuteTracker(recipe.craftSeconds);
            Assert.That(donor.HasItem(recipe.output), Is.True);
            Assert.That(pawn.HasItem(recipe.ingredients[0].item), Is.False);
            Assert.That(donor.HasItem(recipe.ingredients[1].item), Is.False);

            pawn.inventory[0] = new InventorySlot { block = recipe.ingredients[0].item, count = 2 };
            donor.inventory[0] = new InventorySlot { block = recipe.ingredients[1].item, count = 3 };
            higherTierRecipe = Object.Instantiate(recipe);
            higherTierRecipe.tier = 2;
            var tierJob = new Job(JobDef.Craft, stationPos);
            SetField(tierJob, "Recipe", higherTierRecipe);
            SetField(tierJob, "CraftStation", station);
            tracker.QueueJob(tierJob);
            tracker.ExecuteTracker(1f);
            Assert.That(tracker.CraftStatus(stationPos), Is.Null);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(2));
            Assert.That(donor.inventory[0].count, Is.EqualTo(3));

            tracker.QueueJob(job);
            blocks[2 + 8 * (2 + 8)] = 0;
            tracker.ExecuteTracker(1f);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(2));
            Assert.That(donor.inventory[0].count, Is.EqualTo(3));
        }
        finally
        {
            typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            var donor = donorObject.GetComponent<Pawn>();
            if (donor != null)
            {
                typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(donor, null);
                donor.JobTracker?.Dispose();
            }

            BlockManager.Instance = previousManager;
            if (higherTierRecipe != null) Object.DestroyImmediate(higherTierRecipe);
            Object.DestroyImmediate(pawnData);
            Object.DestroyImmediate(donorObject);
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void CraftingRecipeCombinesRepeatedIngredientsAndRejectsInvalidCounts()
    {
        var recipe = ScriptableObject.CreateInstance<CraftingRecipe>();
        var item = ScriptableObject.CreateInstance<BlockData>();
        try
        {
            recipe.output = item;
            recipe.ingredients = new[]
            {
                new CraftingRecipe.Ingredient { item = item, count = 2 },
                new CraftingRecipe.Ingredient { item = item, count = 3 }
            };
            Assert.That(recipe.IsValid(out _), Is.True);
            Assert.That(recipe.RequiredItems()[item], Is.EqualTo(5));
            recipe.ingredients[1].count = 0;
            Assert.That(recipe.IsValid(out _), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(recipe);
            Object.DestroyImmediate(item);
        }
    }

    [TestCase("OakPlanks", "OakWood")]
    [TestCase("SprucePlanks", "SpruceWood")]
    public void LogRecipesProduceTwoPlaceablePlanks(string recipeKey, string logKey)
    {
        var root = new GameObject("Plank recipe registry");
        root.SetActive(false);
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            var recipe = CraftingRecipe.Resolve(recipeKey);
            Assert.That(recipe.tier, Is.EqualTo(1));
            Assert.That(recipe.ingredients, Has.Length.EqualTo(1));
            Assert.That(recipe.ingredients[0].item, Is.SameAs(manager.FindByKey(logKey)));
            Assert.That(recipe.ingredients[0].count, Is.EqualTo(1));
            Assert.That(recipe.output, Is.SameAs(manager.FindByKey("Planks")));
            Assert.That(recipe.outputCount, Is.EqualTo(2));
            Assert.That(recipe.output.CanPlace, Is.True);
            Assert.That(recipe.output.isTreePart, Is.False);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
        }
    }

    [TestCase("CraftingTableOak", "OakWood")]
    [TestCase("CraftingTableSpruce", "SpruceWood")]
    public void TierZeroCraftingNeedsNoStationAndRestoresProgress(string recipeKey, string logKey)
    {
        var root = new GameObject("Hand crafting world");
        root.SetActive(false);
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", Vector3Int.one);
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            var recipe = CraftingRecipe.Resolve(recipeKey);
            Assert.That(recipe.tier, Is.Zero);
            Assert.That(recipe.output, Is.SameAs(manager.FindByKey("CraftingStation")));
            Assert.That(recipe.outputCount, Is.EqualTo(1));
            Assert.That(recipe.RequiredItems()[manager.FindByKey(logKey)], Is.EqualTo(3));
            Assert.That(recipe.RequiredItems()[manager.FindByKey("Stone")], Is.EqualTo(3));
            for (int i = 0; i < pawn.inventory.Length; i++) pawn.inventory[i] = new InventorySlot();
            pawn.inventory[0] = new InventorySlot { block = manager.FindByKey(logKey), count = 3 };
            pawn.inventory[1] = new InventorySlot { block = manager.FindByKey("Stone"), count = 3 };
            var job = new Job(JobDef.Craft, new Vector3Int(1000, 0, 1000));
            SetField(job, "Recipe", recipe);
            tracker.QueueJob(job);
            tracker.ExecuteTracker(2f);
            Assert.That(pawn.IsMoving, Is.False);
            Assert.That(tracker.CraftStatus(Vector3Int.zero, true), Does.StartWith("Crafting"));
            Assert.That(pawn.inventory[0].count, Is.EqualTo(3));
            var saved = JsonUtility.FromJson<ColonySave.TrackerState>(
                JsonUtility.ToJson(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>())));
            Assert.That(saved.progress, Is.EqualTo(2f));
            tracker.ClearJobs();
            tracker.RestoreState(saved, new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>());
            tracker.ExecuteTracker(recipe.craftSeconds - 2f);
            Assert.That(pawn.CountItem(recipe.output), Is.EqualTo(1));
            Assert.That(pawn.CountItem(manager.FindByKey(logKey)), Is.Zero);
            Assert.That(pawn.CountItem(manager.FindByKey("Stone")), Is.Zero);

            pawn.inventory[0] = new InventorySlot { block = manager.FindByKey(logKey), count = 3 };
            pawn.inventory[1] = new InventorySlot { block = manager.FindByKey("Stone"), count = 3 };
            tracker.QueueJob(job);
            tracker.ExecuteTracker(1f);
            Assert.That(tracker.CancelCraft(Vector3Int.zero, true), Is.True);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(3));
            Assert.That(pawn.inventory[1].count, Is.EqualTo(3));
        }
        finally
        {
            typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void PawnCraftsAndPlacesTorchThatLightsAndRestoresAcrossChunks()
    {
        var root = new GameObject("Torch crafting world");
        root.SetActive(false);
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            var recipe = CraftingRecipe.Resolve("Torch");
            var torch = manager.FindByKey("Torch");
            var coal = manager.FindByKey("Coal");
            var planks = manager.FindByKey("Planks");
            Assert.That(recipe.tier, Is.Zero);
            Assert.That(recipe.RequiredItems()[coal], Is.EqualTo(1));
            Assert.That(recipe.RequiredItems()[planks], Is.EqualTo(1));
            Assert.That(recipe.output, Is.SameAs(torch));
            Assert.That(recipe.outputCount, Is.EqualTo(4));
            Assert.That(torch.lightIntensity, Is.EqualTo(10));
            Assert.That(torch.CanPlace, Is.True);

            var world = root.AddComponent<VoxelWorld>();
            world.sunlightLevel = world.moonlightLevel = 0;
            var createChunk =
                typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            createChunk.Invoke(world, new object[] { Vector3Int.zero });
            createChunk.Invoke(world, new object[] { Vector3Int.right });
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(6, 3, 3));
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            for (int i = 0; i < pawn.inventory.Length; i++) pawn.inventory[i] = new InventorySlot();
            pawn.inventory[0] = new InventorySlot { block = coal, count = 1 };
            pawn.inventory[1] = new InventorySlot { block = planks, count = 1 };
            var craft = new Job(JobDef.Craft);
            SetField(craft, "Recipe", recipe);
            tracker.QueueJob(craft);
            tracker.ExecuteTracker(recipe.craftSeconds);
            Assert.That(pawn.CountItem(coal), Is.Zero);
            Assert.That(pawn.CountItem(planks), Is.Zero);
            Assert.That(pawn.CountItem(torch), Is.EqualTo(4));

            var cell = new Vector3Int(7, 3, 3);
            tracker.QueueJob(new Job(JobDef.Place, cell, torch));
            tracker.ExecuteTracker(0.2f);
            Assert.That(world.GetBlock(cell), Is.SameAs(torch));
            Assert.That(pawn.CountItem(torch), Is.EqualTo(3));
            Assert.That(world.GetTileBrightness(cell + Vector3Int.right), Is.EqualTo(10f / 11f).Within(0.0001f));
            Chunk chunk = world.GetChunkByCoord(0, 0, 0);
            var saved = chunk.GetSaveData();
            Assert.That(world.TryModifyBlock(cell, null, out string error), Is.True, error);
            Assert.That(world.GetTileBrightness(cell + Vector3Int.right), Is.Zero);
            chunk.LoadSaveData(saved);
            Assert.That(world.GetBlock(cell), Is.SameAs(torch));
            Assert.That(world.GetTileBrightness(cell + Vector3Int.right), Is.EqualTo(10f / 11f).Within(0.0001f));
        }
        finally
        {
            typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void CraftingSaveRejectsMissingRecipes()
    {
        var savedJob = new ColonySave.JobState { kind = JobDef.Craft, craftRecipe = "missing-recipe" };
        Assert.That(() => savedJob.Restore(), Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("Unknown crafting recipe"));
    }

    [TestCase("WhiteTailedDeerMeat", ItemType.Food)]
    [TestCase("BighornSheepMeat", ItemType.Food)]
    [TestCase("JackrabbitMeat", ItemType.Food)]
    [TestCase("Pickaxe", ItemType.Tool)]
    [TestCase("Axe", ItemType.Tool)]
    [TestCase("Shovel", ItemType.Tool)]
    public void ExistingItemsHaveExplicitTypes(string key, ItemType expected)
    {
        var item = Resources.Load<BlockData>("Blocks/" + key);
        Assert.That(item, Is.Not.Null);
        Assert.That(item.itemType, Is.EqualTo(expected));
        Assert.That(item.IsFood, Is.EqualTo(expected == ItemType.Food));
    }

    [TestCase("WhiteTailedDeerMeat", 12)]
    [TestCase("BighornSheepMeat", 16)]
    [TestCase("JackrabbitMeat", 8)]
    public void FoodRestoresExpectedHunger(string key, int expected)
    {
        var food = Resources.Load<BlockData>("Blocks/" + key);
        Assert.That(food, Is.Not.Null);
        Assert.That(food.hungerRestored, Is.EqualTo(expected));
    }

    [Test]
    public void PawnAutomaticallyEatsOnlyAtOrBelowConfiguredHunger()
    {
        var food = Resources.Load<BlockData>("Blocks/WhiteTailedDeerMeat");
        var tool = Resources.Load<BlockData>("Blocks/Pickaxe");
        pawn.inventory[0] = new InventorySlot { block = tool, count = 1 };
        pawn.inventory[1] = new InventorySlot { block = food, count = 2 };
        var eat = typeof(Pawn).GetMethod("TryAutoEat", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(pawn.autoEatHungerPercent, Is.EqualTo(70));
        pawn.stats.RestoreState(new ColonySave.Vitals { health = 10, maxHealth = 10, hunger = 71, maxHunger = 100 });
        eat.Invoke(pawn, null);
        Assert.That(pawn.inventory[1].count, Is.EqualTo(2));
        pawn.stats.CurrentHunger = 70;
        eat.Invoke(pawn, null);
        Assert.That(pawn.stats.CurrentHunger, Is.EqualTo(82));
        Assert.That(pawn.stats.HungerSaturationSeconds, Is.EqualTo(food.hungerSaturationBonus));
        Assert.That(pawn.inventory[0].block, Is.SameAs(tool));
        Assert.That(pawn.inventory[1].count, Is.EqualTo(1));
        eat.Invoke(pawn, null);
        Assert.That(pawn.inventory[1].count, Is.EqualTo(1));

        pawn.autoEatHungerPercent = 90;
        eat.Invoke(pawn, null);
        Assert.That(pawn.stats.CurrentHunger, Is.EqualTo(94));
        Assert.That(pawn.inventory[1].IsEmpty, Is.True);
    }

    [Test]
    public void PawnAutoEatSkipsFullDeadAndPossessedPawns()
    {
        var food = Resources.Load<BlockData>("Blocks/JackrabbitMeat");
        pawn.inventory[0] = new InventorySlot { block = food, count = 3 };
        var eat = typeof(Pawn).GetMethod("TryAutoEat", BindingFlags.Instance | BindingFlags.NonPublic);
        pawn.stats.RestoreState(new ColonySave.Vitals { health = 10, maxHealth = 10, hunger = 10, maxHunger = 10 });
        pawn.autoEatHungerPercent = 100;
        eat.Invoke(pawn, null);
        pawn.stats.CurrentHunger = 0;
        pawn.stats.dead = true;
        eat.Invoke(pawn, null);
        pawn.stats.dead = false;
        pawn.Possess();
        eat.Invoke(pawn, null);
        Assert.That(pawn.inventory[0].count, Is.EqualTo(3));
    }

    [Test]
    public void PawnUpdateEatsOnlyWhileSimulationAdvances()
    {
        var clockObject = new GameObject("Auto eat clock");
        clockObject.SetActive(false);
        var previousClock = SimulationClock.Instance;
        var clockInstance = typeof(SimulationClock).GetProperty(nameof(SimulationClock.Instance));
        try
        {
            var clock = clockObject.AddComponent<SimulationClock>();
            clockInstance.SetValue(null, clock);
            pawn.inventory[0] = new InventorySlot
                { block = Resources.Load<BlockData>("Blocks/JackrabbitMeat"), count = 1 };
            pawn.stats.RestoreState(new ColonySave.Vitals { health = 10, maxHealth = 10, hunger = 7, maxHunger = 10 });
            SetField(pawn, "<IsMoving>k__BackingField", true);
            var update = typeof(Pawn).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            update.Invoke(pawn, null);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(1));
            SetField(clock, "<SimulationDeltaTime>k__BackingField", 0.01f);
            update.Invoke(pawn, null);
            Assert.That(pawn.inventory[0].IsEmpty, Is.True);
            Assert.That(pawn.stats.CurrentHunger, Is.EqualTo(10));
        }
        finally
        {
            clockInstance.SetValue(null, previousClock);
            Object.DestroyImmediate(clockObject);
        }
    }

    [TestCase(false, 0, 70)]
    [TestCase(true, 0, 0)]
    [TestCase(true, 83, 83)]
    public void PawnAutoEatSettingSurvivesSaveAndDefaultsForOlderSaves(bool hasSetting, int saved, int expected)
    {
        pawn.autoEatHungerPercent = saved;
        var state = pawn.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>());
        Assert.That(state.hasAutoEatSetting, Is.True);
        state.hasAutoEatSetting = hasSetting;
        tracker.Dispose();
        pawn.RestoreState(JsonUtility.FromJson<ColonySave.PawnState>(JsonUtility.ToJson(state)), null);
        tracker = pawn.JobTracker;
        Assert.That(pawn.autoEatHungerPercent, Is.EqualTo(expected));
    }

    [Test]
    public void HungerFoodBanksSaturationUntilFullAndRestoresItFromSave()
    {
        var stats = pawnObject.AddComponent<PlayerStats>();
        stats.RestoreState(new ColonySave.Vitals
            { health = 10, maxHealth = 10, hunger = 2, maxHunger = 20, hungerInterval = 2 });
        var food = Resources.Load<BlockData>("Blocks/WhiteTailedDeerMeat");
        var slot = new InventorySlot { block = food, count = 2 };

        Assert.That(stats.TryEat(slot), Is.True);
        Assert.That(stats.CurrentHunger, Is.EqualTo(14));
        Assert.That(slot.count, Is.EqualTo(1));
        TickVitals(stats, 2f);
        Assert.That(stats.CurrentHunger, Is.EqualTo(13));
        Assert.That(stats.HungerSaturationSeconds, Is.EqualTo(20f));

        Assert.That(stats.TryEat(slot), Is.True);
        Assert.That(slot.IsEmpty, Is.True);
        TickVitals(stats, 5f);
        stats.RestoreState(JsonUtility.FromJson<ColonySave.Vitals>(JsonUtility.ToJson(stats.CaptureState())));
        Assert.That(stats.HungerSaturationSeconds, Is.EqualTo(15f));
        TickVitals(stats, 15f);
        Assert.That(stats.CurrentHunger, Is.EqualTo(20));
        TickVitals(stats, 2f);
        Assert.That(stats.CurrentHunger, Is.EqualTo(19));
    }

    [TestCase(0.5f, 8)]
    [TestCase(2f, 5)]
    public void HungerDrainEffectExpiresMidTickAndRestoresFromSave(float multiplier, int expectedHunger)
    {
        var stats = pawnObject.AddComponent<PlayerStats>();
        stats.RestoreState(new ColonySave.Vitals
            { health = 10, maxHealth = 10, hunger = 10, maxHunger = 10, hungerInterval = 2 });
        stats.ApplyHungerDrain(multiplier, 4f);
        TickVitals(stats, 0f);
        stats.RestoreState(JsonUtility.FromJson<ColonySave.Vitals>(JsonUtility.ToJson(stats.CaptureState())));
        TickVitals(stats, 6f);
        Assert.That(stats.CurrentHunger, Is.EqualTo(expectedHunger));
        Assert.That(stats.HungerDrainSeconds, Is.Zero);
        Assert.That(stats.HungerDrainMultiplier, Is.EqualTo(1f));
    }

    [Test]
    public void HungerDrainEffectCanExpireWhileSaturatedAndDoesNotSpeedUpStarvationDamage()
    {
        var stats = pawnObject.AddComponent<PlayerStats>();
        stats.RestoreState(new ColonySave.Vitals
        {
            health = 10, maxHealth = 10, hunger = 1, maxHunger = 1, hungerInterval = 2, hungerSaturationSeconds = 4f
        });
        stats.ApplyHungerDrain(2f, 3f);
        TickVitals(stats, 5f);
        Assert.That(stats.CurrentHunger, Is.EqualTo(1));
        Assert.That(stats.HungerDrainSeconds, Is.Zero);
        stats.ApplyHungerDrain(2f, 10f);
        TickVitals(stats, 1f);
        Assert.That(stats.CurrentHunger, Is.Zero);
        Assert.That(stats.CurrentHealth, Is.EqualTo(10));
        TickVitals(stats, 2f);
        Assert.That(stats.CurrentHealth, Is.EqualTo(9));
    }

    [Test]
    public void PreyHungerAndHealthTickWithoutSaturationOrDrainModifiers()
    {
        var stats = pawnObject.AddComponent<PlayerStats>();
        SetField(pawn, "<stats>k__BackingField", stats);
        typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(pawn, new object[] { PreySex.Female, PreySpecies.Jackrabbit });
        stats.RestoreState(new ColonySave.Vitals
        {
            health = 2, maxHealth = 2, hunger = 1, maxHunger = 1, hungerInterval = 2,
            hungerSaturationSeconds = 10f, hungerDrainSeconds = 10f, hungerDrainMultiplier = 0f
        });
        Assert.That(stats.enabled, Is.False);
        TickVitals(stats, 2f);
        Assert.That(stats.CurrentHunger, Is.Zero);
        Assert.That(stats.CurrentHealth, Is.EqualTo(2));
        TickVitals(stats, 4f);
        Assert.That(stats.CurrentHealth, Is.Zero);
        Assert.That(stats.dead, Is.True);
    }

    private static void TickVitals(PlayerStats stats, float seconds) =>
        typeof(PlayerStats).GetMethod("TickVitals", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(stats, new object[] { seconds });

    [Test]
    public void BuilderUsesAllNineCreativeSlotsWithoutConsumingSurvivalItems()
    {
        var root = new GameObject("Creative builder test");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var survivalItem = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            block.name = "CreativeTestBlock";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var controller = root.AddComponent<GameModeController>();
            controller.world = world;
            var ghost = (InventorySlot[])GetField(controller, "ghostInventory");
            var creativeSlots = (InventorySlot[])GetField(controller, "builderInventory");
            for (int i = 0; i < 36; i++)
            {
                ghost[i] = new InventorySlot();
                creativeSlots[i] = new InventorySlot();
            }

            ghost[35] = new InventorySlot { block = survivalItem, count = 7 };
            var builder = new Mode_Builder(controller);
            SetField(controller, "activeMode", builder);
            var library = root.AddComponent<CreativeInventory>();
            library.gameController = controller;
            var assign =
                typeof(CreativeInventory).GetMethod("AssignHotbar", BindingFlags.Instance | BindingFlags.NonPublic);
            var selected =
                typeof(Mode_Builder).GetProperty("SelectedBlock", BindingFlags.Instance | BindingFlags.NonPublic);
            for (int i = 0; i < 9; i++)
            {
                assign.Invoke(library, new object[] { block, i });
                controller.currentSlotIndex = i;
                Assert.That(selected.GetValue(builder), Is.SameAs(block));
            }

            var fill = typeof(Mode_Builder).GetMethod("FillArea", BindingFlags.Instance | BindingFlags.NonPublic);
            fill.Invoke(builder, new object[] { Vector3Int.one, new Vector3Int(3, 1, 1), block });
            for (int x = 1; x <= 3; x++)
                Assert.That(world.GetBlock(new Vector3Int(x, 1, 1)), Is.SameAs(block));
            Assert.That(creativeSlots[35].count, Is.EqualTo(64));
            Assert.That(ghost[35].block, Is.SameAs(survivalItem));
            Assert.That(ghost[35].count, Is.EqualTo(7));

            creativeSlots[35].Clear();
            Assert.That(selected.GetValue(builder), Is.Null);
            block.inventoryOnly = true;
            assign.Invoke(library, new object[] { block, 8 });
            Assert.That(selected.GetValue(builder), Is.Null);
            SetField(controller, "activeMode", new Mode_Survival(controller));
            Assert.That(controller.inventory, Is.SameAs(ghost));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
            Object.DestroyImmediate(survivalItem);
        }
    }

    [Test]
    public void SurvivalBareHandsLeaveTheSelectedHotbarItemInInventory()
    {
        var playerObject = new GameObject("Survival test player");
        playerObject.SetActive(false);
        var item = ScriptableObject.CreateInstance<BlockData>();
        try
        {
            var controller = playerObject.AddComponent<GameModeController>();
            var ghostInventory = (InventorySlot[])GetField(controller, "ghostInventory");
            for (int i = 0; i < ghostInventory.Length; i++) ghostInventory[i] = new InventorySlot();
            SetField(controller, "activeMode", new Mode_Survival(controller));
            SetField(controller, "<PossessedPawn>k__BackingField", pawn);
            SetField(controller, "emptyHandSelected", true);
            var slot = new InventorySlot { block = item, count = 2 };
            pawn.inventory[27] = slot;
            var heldSlot =
                typeof(GameModeController).GetProperty("HeldSlot", BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.That(heldSlot.GetValue(controller), Is.Null);
            Assert.That(pawn.inventory[27], Is.SameAs(slot));
            Assert.That(slot.count, Is.EqualTo(2));
            var save = JsonUtility.FromJson<ColonySave.PlayerState>(JsonUtility.ToJson(controller.CapturePlayer()));
            Assert.That(save.emptyHandSelected, Is.True);

            SetField(controller, "emptyHandSelected", false);
            Assert.That(heldSlot.GetValue(controller), Is.SameAs(slot));
        }
        finally
        {
            Object.DestroyImmediate(item);
            Object.DestroyImmediate(playerObject);
        }
    }

    [TestCase(2.5f, true, 10)]
    [TestCase(2.51f, true, 20)]
    [TestCase(1f, false, 20)]
    public void SurvivalPunchOnlyDamagesPawnsWithinReachWhilePossessed(float distance, bool possessed,
        int expectedHealth)
    {
        var targetObject = new GameObject("Punch target");
        try
        {
            var target = targetObject.AddComponent<Pawn>();
            var stats = targetObject.AddComponent<PlayerStats>();
            SetField(target, "<stats>k__BackingField", stats);
            stats.RestoreState(new ColonySave.Vitals { health = 20, maxHealth = 20, maxHunger = 10 });
            if (possessed) pawn.Possess();

            var tryPunch = typeof(Mode_Survival).GetMethod("TryPunch", BindingFlags.Static | BindingFlags.NonPublic);
            tryPunch.Invoke(null, new object[] { pawn, target, distance });
            Assert.That(stats.CurrentHealth, Is.EqualTo(expectedHealth));
        }
        finally
        {
            Object.DestroyImmediate(targetObject);
        }
    }

    [TestCase(false, 20)]
    [TestCase(true, 30)]
    public void SurvivalPunchHitsWildPreyTriggersOnlyWhenUnobstructed(bool obstructed, int healthLeft)
    {
        string prefabPath = UnityEditor.AssetDatabase.GUIDToAssetPath("3534c8de4dd94ad458c6f2b8867ade6b");
        var prey = Object.Instantiate(UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath));
        var wall = new GameObject("Punch obstruction");
        var controllerObject = new GameObject("Punch controller");
        controllerObject.SetActive(false);
        bool previousQuerySetting = Physics.queriesHitTriggers;
        try
        {
            // Terrain-only interaction mask, with global trigger raycasts disabled.
            Physics.queriesHitTriggers = false;
            var controller = controllerObject.AddComponent<GameModeController>();
            controller.interactionMask = 1;
            var mode = new Mode_Survival(controller);
            var target = prey.GetComponent<Pawn>();
            var stats = prey.AddComponent<PlayerStats>();
            SetField(target, "<stats>k__BackingField", stats);
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(target, new object[] { PreySex.Female, PreySpecies.Jackrabbit });
            Assert.That(stats.MaxHealth, Is.EqualTo(30), "New prey start with a reduced health cap.");
            stats.RestoreState(new ColonySave.Vitals { health = 100, maxHealth = 100, maxHunger = 10 });
            Assert.That(stats.MaxHealth, Is.EqualTo(30), "Existing saves use the same reduced health cap.");
            var origin = new Vector3(20f, 20f, 20f);
            prey.transform.position = origin + Vector3.forward * 2f;
            wall.transform.position = origin + Vector3.forward;
            if (obstructed) wall.AddComponent<BoxCollider>();
            Physics.SyncTransforms();
            pawn.Possess();
            var ray = new Ray(origin, Vector3.forward);
            float reach = Physics.Raycast(ray, out RaycastHit hit, 2.5f, controller.interactionMask,
                QueryTriggerInteraction.Ignore)
                ? hit.distance
                : 2.5f;

            var punch = typeof(Mode_Survival).GetMethod("TryPunchAlongRay",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(punch.Invoke(mode, new object[] { ray, pawn, reach }), Is.EqualTo(!obstructed));
            Assert.That(stats.CurrentHealth, Is.EqualTo(healthLeft));
            Assert.That(stats.dead, Is.False);
        }
        finally
        {
            Physics.queriesHitTriggers = previousQuerySetting;
            Object.DestroyImmediate(controllerObject);
            Object.DestroyImmediate(wall);
            Object.DestroyImmediate(prey);
        }
    }

    [SetUp]
    public void SetUp()
    {
        pawnObject = new GameObject("Pawn order test");
        pawn = pawnObject.AddComponent<Pawn>();
        typeof(Pawn).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
        tracker = new PawnJobTracker(pawn);
        SetField(pawn, "<JobTracker>k__BackingField", tracker);
    }

    [TearDown]
    public void TearDown()
    {
        tracker.Dispose();
        Object.DestroyImmediate(pawnObject);
    }

    [Test]
    public void WorkPrioritiesChoosePawnTypeThenAreaAndSkipDisabledOrUnavailableWork()
    {
        var root = new GameObject("Priority world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            var cells = new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE];
            cells[1] = cells[2] = 1;
            SetField(chunk, "blocks", cells);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            SetField(pawn, "<World>k__BackingField", world);
            pawn.inventory[0] = new InventorySlot { block = block, count = 1 };
            var low = new ColonyWorkOrder(world, JobDef.Mine, null, Vector3Int.right, Vector3Int.right);
            var high = new ColonyWorkOrder(world, JobDef.Mine, null, Vector3Int.right * 2, Vector3Int.right * 2);
            var build = new ColonyWorkOrder(world, JobDef.Place, block, Vector3Int.right * 3, Vector3Int.right * 3);
            low.SetWorker(tracker, true);
            high.SetWorker(tracker, true);
            build.SetWorker(tracker, true);
            low.Priority = 4;
            high.Priority = 1;
            tracker.SetWorkPriority(PawnWorkType.Mine, 2);
            tracker.SetWorkPriority(PawnWorkType.Build, 1);
            var start = typeof(PawnJobTracker).GetMethod("TryStartPrioritizedWork",
                BindingFlags.Instance | BindingFlags.NonPublic);

            ColonyWorkOrder Start()
            {
                Assert.That(start.Invoke(tracker, null), Is.True);
                return ((Job)GetField(tracker, "currentJob")).WorkOrder;
            }

            Assert.That(Start(), Is.SameAs(build));
            tracker.ClearJobs();
            pawn.inventory[0] = new InventorySlot();
            Assert.That(Start(), Is.SameAs(high));
            tracker.ClearJobs();
            tracker.SetWorkPriority(PawnWorkType.Mine, 0);
            Assert.That(start.Invoke(tracker, null), Is.False);
            tracker.SetWorkPriority(PawnWorkType.Mine, 1);
            high.SetWorker(tracker, false);
            Assert.That(Start(), Is.SameAs(low));
        }
        finally
        {
            tracker.ClearJobs();
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void WorkPrioritiesRoundTripAndLegacySavesUseDefaults()
    {
        tracker.SetWorkPriority(PawnWorkType.Grow, 1);
        tracker.SetWorkPriority(PawnWorkType.Hunt, 0);
        var saved = JsonUtility.FromJson<ColonySave.TrackerState>(JsonUtility.ToJson(
            tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>())));
        tracker.SetWorkPriority(PawnWorkType.Grow, 4);
        tracker.RestoreState(saved, new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>());
        Assert.That(tracker.GetWorkPriority(PawnWorkType.Grow), Is.EqualTo(1));
        Assert.That(tracker.GetWorkPriority(PawnWorkType.Hunt), Is.Zero);

        var legacyTracker = JsonUtility.FromJson<ColonySave.TrackerState>(
            JsonUtility.ToJson(new ColonySave.TrackerState()));
        var legacyObject = new GameObject("Legacy priority pawn");
        try
        {
            var legacyPawn = legacyObject.AddComponent<Pawn>();
            var restoredTracker = new PawnJobTracker(legacyPawn);
            try
            {
                restoredTracker.RestoreState(legacyTracker, new Dictionary<int, ColonyWorkOrder>(),
                    new Dictionary<int, VoxelItemDrop>());
                Assert.That(restoredTracker.GetWorkPriority(PawnWorkType.Grow), Is.EqualTo(3));
            }
            finally
            {
                restoredTracker.Dispose();
            }
        }
        finally
        {
            Object.DestroyImmediate(legacyObject);
        }

        var orderState = new ColonySave.OrderState { kind = JobDef.Mine, name = "Legacy" };
        var order = ColonyWorkOrder.Restore(null, orderState, new Dictionary<int, Pawn>());
        Assert.That(order.Priority, Is.EqualTo(3));
        order.Priority = 2;
        var savedOrder = JsonUtility.FromJson<ColonySave.OrderState>(JsonUtility.ToJson(order.CaptureState(1)));
        Assert.That(ColonyWorkOrder.Restore(null, savedOrder, new Dictionary<int, Pawn>()).Priority, Is.EqualTo(2));
        Assert.Throws<System.ArgumentOutOfRangeException>(() => tracker.SetWorkPriority(PawnWorkType.Grow, 5));
    }

    [Test]
    public void MiningUsesSurvivalReachAndPathsAroundObstructingTerrain()
    {
        var root = new GameObject("Mining reach world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var pickaxe = ScriptableObject.CreateInstance<BlockData>();
        var fasterPickaxe = ScriptableObject.CreateInstance<BlockData>();
        var axe = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            block.name = "MiningReachTest";
            SetField(manager, "idToBlock", new[] { null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            for (int x = 0; x < 8; x++)
            for (int z = 0; z < 8; z++)
                chunk.SetBlock(x, 0, z, block);
            var target = new Vector3Int(7, 2, 1);
            chunk.SetBlock(target.x, target.y, target.z, block);
            var reach = typeof(VoxelPathHelper).GetMethod("CanReachForMining",
                BindingFlags.Static | BindingFlags.NonPublic);
            bool CanReach(Vector3Int feet) => (bool)reach.Invoke(null, new object[] { world, feet, target });
            Assert.That(CanReach(new Vector3Int(1, 1, 1)), Is.True);
            Assert.That(CanReach(new Vector3Int(0, 1, 1)), Is.False);
            block.boundsMin = new Vector3(0.5f, 0f, 0f);
            Assert.That(CanReach(new Vector3Int(1, 1, 1)), Is.True);
            block.boundsMin = new Vector3(0.501f, 0f, 0f);
            Assert.That(CanReach(new Vector3Int(1, 1, 1)), Is.False);
            block.boundsMin = Vector3.zero;

            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.up });
            var upperChunk = world.GetChunkByCoord(0, 1, 0);
            target = new Vector3Int(1, 8, 1);
            upperChunk.SetBlock(1, 0, 1, block);
            Assert.That(CanReach(new Vector3Int(1, 1, 1)), Is.True);
            target = new Vector3Int(1, 9, 1);
            upperChunk.SetBlock(1, 1, 1, block);
            Assert.That(CanReach(new Vector3Int(1, 1, 1)), Is.False);
            target = new Vector3Int(7, 2, 1);

            var job = new Job(JobDef.Mine, target);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 1));
            pawn.data = pawnData;
            pawn.buildPaths = false;
            for (int i = 0; i < pawn.inventory.Length; i++) pawn.inventory[i] = new InventorySlot();
            block.durability = 10f;
            block.preferredTool = ToolType.Pickaxe;
            pickaxe.toolType = fasterPickaxe.toolType = ToolType.Pickaxe;
            pickaxe.toolSpeedMultiplier = 1f;
            fasterPickaxe.toolSpeedMultiplier = 3f;
            axe.toolType = ToolType.Axe;
            axe.toolSpeedMultiplier = 10f;
            pawn.inventory[0] = new InventorySlot { block = axe, count = 1 };
            pawn.inventory[1] = new InventorySlot { block = pickaxe, count = 1 };
            pawn.inventory[2] = new InventorySlot { block = fasterPickaxe, count = 1 };
            var driver = new JobDriver_Mine();
            driver.Bind(pawn, job);
            driver.Execute(0.1f);
            var selectedTool =
                typeof(JobDriver_Mine).GetProperty("SelectedTool", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(selectedTool.GetValue(driver), Is.SameAs(fasterPickaxe));
            Assert.That(job.MiningProgress, Is.EqualTo(0.3f).Within(0.0001f));
            pawn.inventory[2].Clear();
            driver.Execute(0.1f);
            Assert.That(selectedTool.GetValue(driver), Is.SameAs(pickaxe));
            pawn.inventory[1].Clear();
            driver.Execute(0.1f);
            Assert.That(selectedTool.GetValue(driver), Is.Null);
            Assert.That(job.MiningProgress, Is.EqualTo(0.5f).Within(0.0001f));

            SetField(job, "TreeZone", new PawnZone(PawnZoneKind.ChopTrees, Vector3Int.zero, Vector3Int.zero));
            var findBestTool =
                typeof(JobDriver_Mine).GetMethod("FindBestTool", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(findBestTool.Invoke(driver, new object[] { block }), Is.SameAs(pawn.inventory[0]));
            SetField(job, "TreeZone", null);

            for (int y = 1; y <= 3; y++)
            for (int z = 0; z <= 2; z++)
                chunk.SetBlock(4, y, z, block);
            Assert.That(CanReach(pawn.LogicalGridPos), Is.False);
            var findPath =
                typeof(VoxelPathHelper).GetMethod("FindMiningPath", BindingFlags.Static | BindingFlags.NonPublic);
            var path = (List<Vector3Int>)findPath.Invoke(null, new object[] { pawn, target });
            Assert.That(path, Is.Not.Null.And.Not.Empty);
            Assert.That(CanReach(path[path.Count - 1]), Is.True);
            float previousProgress = job.MiningProgress;
            driver.Execute(0f);
            Assert.That(job.MiningProgress, Is.EqualTo(previousProgress));
            Assert.That(selectedTool.GetValue(driver), Is.Null);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
            Object.DestroyImmediate(pickaxe);
            Object.DestroyImmediate(fasterPickaxe);
            Object.DestroyImmediate(axe);
            Object.DestroyImmediate(pawnData);
        }
    }

    [TestCase(true, 2, true)]
    [TestCase(false, 2, false)]
    [TestCase(true, 1, false)]
    public void MoveBuildsBridgeOnlyWhenEnabledAndEnoughBlocksAreAvailable(bool enabled, int blocks, bool reaches)
    {
        var root = new GameObject("Bridge terrain");
        root.SetActive(false);
        var material = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        BlockManager previousManager = BlockManager.Instance;
        try
        {
            material.name = "BridgeTest";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, material });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(material.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            chunk.SetBlock(1, 0, 1, material);
            chunk.SetBlock(4, 0, 1, material);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 1));
            pawn.data = pawnData;
            pawn.transform.position = pawn.GetVisualPosition(pawn.LogicalGridPos);
            pawn.buildPaths = enabled;
            pawn.inventory[0] = new InventorySlot { block = material, count = blocks };
            pawn.AddZone(new PawnZone(PawnZoneKind.Allowed, new Vector3Int(1, 0, 1), new Vector3Int(4, 0, 1)));
            if (reaches)
            {
                var target = new Vector3Int(4, 1, 1);
                var type = typeof(VoxelPathHelper).GetNestedType("PathSearch", BindingFlags.NonPublic);
                var request = System.Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                    null, new object[]
                    {
                        world, pawn.LogicalGridPos,
                        (System.Predicate<Vector3Int>)(cell => cell == target),
                        (System.Func<Vector3Int, int>)(cell =>
                            Mathf.Abs(cell.x - target.x) + Mathf.Abs(cell.y - target.y) + Mathf.Abs(cell.z - target.z)),
                        5000, pawn
                    }, null);
                var step = type.GetMethod("Step", BindingFlags.Instance | BindingFlags.NonPublic);
                int calls = 0;
                while (!(bool)step.Invoke(request, null) && calls++ < 200)
                {
                }

                Assert.That(calls, Is.LessThan(200));
                var path = (List<Vector3Int>)type.GetField("Result", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(request);
                Assert.That(path, Is.Not.Null.And.Not.Empty);
                Assert.That(path[path.Count - 1], Is.EqualTo(target));
                var supports = (HashSet<Vector3Int>)path.GetType().GetField("supports").GetValue(path);
                Assert.That(supports.Count, Is.EqualTo(2));
            }

            var driver = new JobDriver_Move();
            driver.Bind(pawn, new Job(JobDef.Move, new Vector3Int(4, 1, 1)));
            for (int i = 0; i < 200 && !driver.IsFinished; i++)
            {
                driver.Execute(1f);
                if (!pawn.IsMoving) continue;
                pawn.transform.position = pawn.GetVisualPosition(pawn.LogicalGridPos);
                SetField(pawn, "<IsMoving>k__BackingField", false);
            }

            Assert.That(pawn.LogicalGridPos == new Vector3Int(4, 1, 1), Is.EqualTo(reaches));
            Assert.That(pawn.CountItem(material), Is.EqualTo(reaches ? blocks - 2 : blocks));
            Assert.That(world.GetBlock(new Vector3Int(2, 0, 1)) == material, Is.EqualTo(reaches));
            Assert.That(world.GetBlock(new Vector3Int(3, 0, 1)) == material, Is.EqualTo(reaches));
            if (reaches)
                Assert.That(world.GetBlockOrigin(new Vector3Int(2, 0, 1)), Is.EqualTo(BlockOrigin.PlayerPlaced));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(material);
            Object.DestroyImmediate(pawnData);
        }
    }

    [Test]
    public void IncrementalPathSearchSpreadsWorkAndMatchesWalkingResult()
    {
        var root = new GameObject("Incremental search terrain");
        root.SetActive(false);
        var material = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            material.name = "IncrementalSearchTest";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, material });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(material.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            for (int x = 0; x < 8; x++)
            for (int z = 0; z < 8; z++)
                chunk.SetBlock(x, 0, z, material);
            var start = new Vector3Int(1, 1, 1);
            var target = new Vector3Int(7, 1, 7);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", start);
            pawn.buildPaths = false;
            var type = typeof(VoxelPathHelper).GetNestedType("PathSearch", BindingFlags.NonPublic);
            var request = System.Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[]
                {
                    world, start, (System.Predicate<Vector3Int>)(cell => cell == target),
                    (System.Func<Vector3Int, int>)(_ => 0), 5000, pawn
                }, null);
            var step = type.GetMethod("Step", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(step.Invoke(request, null), Is.False, "A search must not consume more than 32 nodes per step.");
            int calls = 1;
            while (!(bool)step.Invoke(request, null) && calls++ < 200)
            {
            }

            Assert.That(calls, Is.LessThan(200));
            var path = (List<Vector3Int>)type.GetField("Result", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(request);
            Assert.That(path, Is.Not.Null.And.Not.Empty);
            Assert.That(path[path.Count - 1], Is.EqualTo(target));
            Assert.That(VoxelPathHelper.FindPath(world, start, target, pawn: pawn).Count, Is.EqualTo(path.Count));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(material);
        }
    }

    [Test]
    public void IncrementalPartialAndAllowedAreaMatchSynchronousSearches()
    {
        var root = new GameObject("Incremental zone terrain");
        root.SetActive(false);
        var material = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            material.name = "IncrementalZoneTest";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, material });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(material.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            for (int x = 0; x < 8; x++)
            for (int z = 0; z < 8; z++)
                chunk.SetBlock(x, 0, z, material);
            var start = new Vector3Int(1, 1, 1);
            var target = new Vector3Int(20, 1, 1);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", start);
            pawn.buildPaths = false;
            var type = typeof(VoxelPathHelper).GetNestedType("PathSearch", BindingFlags.NonPublic);
            var request = System.Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[]
                {
                    world, start, (System.Predicate<Vector3Int>)(cell => cell == target),
                    (System.Func<Vector3Int, int>)(cell => Mathf.Abs(cell.x - target.x) + Mathf.Abs(cell.z - target.z)),
                    5000, pawn, false, true, false
                }, null);

            List<Vector3Int> Complete(object search)
            {
                var step = type.GetMethod("Step", BindingFlags.Instance | BindingFlags.NonPublic);
                int calls = 0;
                while (!(bool)step.Invoke(search, null) && calls++ < 1000)
                {
                }

                Assert.That(calls, Is.LessThan(1000));
                return (List<Vector3Int>)type.GetField("Result", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(search);
            }

            CollectionAssert.AreEqual(VoxelPathHelper.FindPath(world, start, target, checkPawns: false, pawn: pawn),
                Complete(request));

            pawn.AddZone(new PawnZone(PawnZoneKind.Allowed, new Vector3Int(4, 0, 0), new Vector3Int(7, 0, 7)));
            var sync = typeof(VoxelPathHelper).GetMethod("FindPathIntoAllowedArea",
                BindingFlags.Static | BindingFlags.NonPublic);
            var begin = typeof(VoxelPathHelper).GetMethod("BeginPathIntoAllowedArea",
                BindingFlags.Static | BindingFlags.NonPublic);
            var expected = (List<Vector3Int>)sync.Invoke(null, new object[] { pawn });
            var actual = Complete(begin.Invoke(null, new object[] { pawn }));
            Assert.That(actual, Is.Not.Null.And.Not.Empty);
            CollectionAssert.AreEqual(expected, actual);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(material);
        }
    }

    [Test]
    public void ConstructionPathStatesCompareSupportSetsRegardlessOfInsertionOrder()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var nodeType = typeof(VoxelPathHelper).GetNestedType("ConstructionNode", BindingFlags.NonPublic);
        var comparerType = typeof(VoxelPathHelper).GetNestedType("ConstructionStateComparer", BindingFlags.NonPublic);
        var supportsType = typeof(VoxelPathHelper).GetNestedType("ConstructionSupports", BindingFlags.NonPublic);

        object Node(Vector3Int position, params Vector3Int[] supports)
        {
            object node = System.Activator.CreateInstance(nodeType, true);
            nodeType.GetField("position", flags).SetValue(node, position);
            object set = supportsType.GetField("Empty", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            foreach (Vector3Int support in supports)
                set = supportsType.GetMethod("Add", flags).Invoke(set, new object[] { support });
            nodeType.GetField("supports", flags).SetValue(node, set);
            int hash = 0;
            foreach (Vector3Int support in supports) hash ^= support.GetHashCode();
            nodeType.GetField("supportsHash", flags).SetValue(node, hash);
            return node;
        }

        object comparer = System.Activator.CreateInstance(comparerType, true);
        var equals = comparerType.GetMethod("Equals", flags, null, new[] { nodeType, nodeType }, null);
        var hashCode = comparerType.GetMethod("GetHashCode", flags, null, new[] { nodeType }, null);
        var first = Node(Vector3Int.zero, Vector3Int.right, Vector3Int.forward);
        var reordered = Node(Vector3Int.zero, Vector3Int.forward, Vector3Int.right);
        var differentPosition = Node(Vector3Int.up, Vector3Int.right, Vector3Int.forward);
        var differentSupports = Node(Vector3Int.zero, Vector3Int.right, Vector3Int.up);
        Assert.That(equals.Invoke(comparer, new[] { first, reordered }), Is.True);
        Assert.That(hashCode.Invoke(comparer, new[] { first }),
            Is.EqualTo(hashCode.Invoke(comparer, new[] { reordered })));
        Assert.That(equals.Invoke(comparer, new[] { first, differentPosition }), Is.False);
        Assert.That(equals.Invoke(comparer, new[] { first, differentSupports }), Is.False);
        nodeType.GetField("supportsHash", flags)
            .SetValue(differentSupports, nodeType.GetField("supportsHash", flags).GetValue(first));
        Assert.That(equals.Invoke(comparer, new[] { first, differentSupports }), Is.False);
    }

    [TestCase(JobDef.Move)]
    [TestCase(JobDef.Mine)]
    [TestCase(JobDef.Place)]
    public void PossessionPreservesActiveProgressAndQueuedOrders(JobDef def)
    {
        var current = new Job(def, Vector3Int.right);
        var queued = new Job(JobDef.Move);
        var driver = new RecordingDriver();
        driver.Bind(pawn, current);
        driver.SetPath();
        SetField(tracker, "currentJob", current);
        SetField(tracker, "currentDriver", driver);
        tracker.QueueJob(queued);
        tracker.ExecuteTracker(0.5f);

        pawn.Possess();
        tracker.ExecuteTracker(10f);
        Assert.That(driver.Progress, Is.EqualTo(0.5f));

        // Below the world, SnapToGround skips terrain queries in this isolated lifecycle test.
        pawn.Unpossess(new Vector3(8f, -1f, 8f));

        Assert.That(pawn.IsPossessed, Is.False);
        Assert.That(GetField(tracker, "currentJob"), Is.SameAs(current));
        Assert.That(GetField(tracker, "currentDriver"), Is.SameAs(driver));
        Assert.That((List<Job>)GetField(tracker, "pendingJobs"), Is.EqualTo(new[] { queued }));
        Assert.That(driver.HasPath, Is.False);
        tracker.ExecuteTracker(0.25f);
        Assert.That(driver.Progress, Is.EqualTo(0.75f));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PossessedPawnRetainsBuildPhaseDependency(bool startEarlierJob)
    {
        var earlier = new Job(JobDef.Place, buildPlanId: 1, buildPhase: 0);
        var later = new Job(JobDef.Place, buildPlanId: 1, buildPhase: 1);
        if (startEarlierJob)
        {
            var driver = new RecordingDriver();
            driver.Bind(pawn, earlier);
            SetField(tracker, "currentJob", earlier);
            SetField(tracker, "currentDriver", driver);
        }
        else
        {
            tracker.QueueJob(earlier);
        }

        pawn.Possess();
        Assert.That(PawnJobTracker.IsBuildOrderReady(later), Is.False);

        tracker.ClearJobs();
        Assert.That(PawnJobTracker.IsBuildOrderReady(later), Is.True);
    }

    [Test]
    public void MiningOrderWaitsForQueuedBlocksOnAnotherPawn()
    {
        var otherObject = new GameObject("Other miner");
        var other = new PawnJobTracker(otherObject.AddComponent<Pawn>());
        try
        {
            const int order = 42;
            other.QueueJob(new Job(JobDef.Mine) { MiningOrderId = order });
            other.QueueJob(new Job(JobDef.Mine) { MiningOrderId = order + 1 });
            var completed =
                typeof(PawnJobTracker).GetMethod("IsMiningOrderComplete", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(completed.Invoke(null, new object[] { order }), Is.False);
            Assert.That(completed.Invoke(null, new object[] { order + 2 }), Is.True);

            other.ClearJobs();
            Assert.That(completed.Invoke(null, new object[] { order }), Is.True);
        }
        finally
        {
            other.Dispose();
            Object.DestroyImmediate(otherObject);
        }
    }

    [Test]
    public void NewPawnPicksUpEachBlockAndStaysInItsHomeWhenIdle()
    {
        Assert.That(pawn.miningPickup, Is.EqualTo(MiningPickupMode.AfterEachBlock));
        Assert.That(pawn.returnHomeWhenIdle, Is.True);
        pawn.AddZone(new PawnZone(PawnZoneKind.Home, pawn.LogicalGridPos, pawn.LogicalGridPos));

        tracker.ExecuteTracker(0.1f);

        Assert.That(((Job)GetField(tracker, "currentJob")).Def, Is.EqualTo(JobDef.Wander));
        Assert.That(pawn.IsMoving, Is.False);
    }

    [Test]
    public void MiningPickupRetriesUnsettledAndPartialDropsAndPreservesThemInSaves()
    {
        var clockObject = new GameObject("Mining pickup clock");
        clockObject.SetActive(false);
        var firstObject = new GameObject("Unsettled mining drop");
        var secondObject = new GameObject("Partial mining drop");
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousClock = SimulationClock.Instance;
        var clockInstance = typeof(SimulationClock).GetProperty(nameof(SimulationClock.Instance));
        try
        {
            var clock = clockObject.AddComponent<SimulationClock>();
            clockInstance.SetValue(null, clock);
            clock.RestoreState(1f, SimulationClock.Speed.Normal);
            var first = firstObject.AddComponent<VoxelItemDrop>();
            var second = secondObject.AddComponent<VoxelItemDrop>();
            first.blockData = second.blockData = block;
            first.itemCount = 1;
            second.itemCount = 2;
            SetField(first, "miner", pawn);
            SetField(second, "miner", pawn);
            SetField(second, "<IsSettled>k__BackingField", true);
            first.transform.position = second.transform.position = pawn.transform.position;
            for (int i = 0; i < pawn.inventory.Length; i++)
                pawn.inventory[i] = new InventorySlot { block = block, count = 64 };
            pawn.inventory[0].count = 63;
            tracker.TrackMiningDrop(first, 0);
            tracker.TrackMiningDrop(second, 0);
            var handle =
                typeof(PawnJobTracker).GetMethod("HandleMiningPickup", BindingFlags.Instance | BindingFlags.NonPublic);
            LogAssert.Expect(LogType.Warning,
                new System.Text.RegularExpressions.Regex("mining pickup delayed because the drop is not ready"));
            LogAssert.Expect(LogType.Warning,
                new System.Text.RegularExpressions.Regex("mining pickup delayed because inventory is full"));
            Assert.That(handle.Invoke(tracker, new object[] { 5.1f }), Is.True);
            Assert.That(second.itemCount, Is.EqualTo(1));
            Assert.That(pawn.inventory[0].count, Is.EqualTo(64));
            var state = tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>());
            Assert.That(state.pickups, Has.Count.EqualTo(2));

            var restored = new PawnJobTracker(pawn);
            try
            {
                restored.RestoreState(JsonUtility.FromJson<ColonySave.TrackerState>(JsonUtility.ToJson(state)),
                    new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>
                    {
                        [first.GetInstanceID()] = first,
                        [second.GetInstanceID()] = second
                    });
                Assert.That(restored.CaptureState(new Dictionary<ColonyWorkOrder, int>()).pickups,
                    Has.Count.EqualTo(2));
            }
            finally
            {
                restored.Dispose();
            }

            SetField(first, "<IsSettled>k__BackingField", true);
            pawn.inventory[1].Clear();
            clock.RestoreState(7f, SimulationClock.Speed.Normal);
            LogAssert.Expect(LogType.Error,
                new System.Text.RegularExpressions.Regex("Destroy may not be called from edit mode"));
            Assert.That(handle.Invoke(tracker, new object[] { 0.1f }), Is.True);
            LogAssert.Expect(LogType.Error,
                new System.Text.RegularExpressions.Regex("Destroy may not be called from edit mode"));
            Assert.That(handle.Invoke(tracker, new object[] { 0.1f }), Is.True);
            Assert.That(pawn.CountItem(block), Is.EqualTo(35 * 64 + 2));
            Assert.That(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).pickups, Is.Empty);
        }
        finally
        {
            clockInstance.SetValue(null, previousClock);
            Object.DestroyImmediate(firstObject);
            Object.DestroyImmediate(secondObject);
            Object.DestroyImmediate(clockObject);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void NearbyDropMergingRespectsStackLimitsAndMiningClaims()
    {
        var firstObject = new GameObject("First mining drop");
        var secondObject = new GameObject("Second mining drop");
        var block = ScriptableObject.CreateInstance<BlockData>();
        try
        {
            var first = firstObject.AddComponent<VoxelItemDrop>();
            var second = secondObject.AddComponent<VoxelItemDrop>();
            first.blockData = second.blockData = block;
            first.itemCount = 63;
            second.itemCount = 2;
            SetField(first, "miner", pawn);
            SetField(second, "miner", pawn);
            var merge = typeof(VoxelItemDrop).GetMethod("MergeFrom", BindingFlags.Instance | BindingFlags.NonPublic);
            tracker.TrackMiningDrop(first, 1);
            tracker.TrackMiningDrop(second, 2);
            merge.Invoke(first, new object[] { second });
            Assert.That(first.itemCount, Is.EqualTo(63));
            Assert.That(second.itemCount, Is.EqualTo(2));

            var forget = typeof(PawnJobTracker).GetMethod("ForgetMergedMiningDrop",
                BindingFlags.Instance | BindingFlags.NonPublic);
            forget.Invoke(tracker, new object[] { second });
            tracker.TrackMiningDrop(second, 1);
            second.currentDurability = 1;
            merge.Invoke(first, new object[] { second });
            Assert.That(first.itemCount, Is.EqualTo(63));
            second.currentDurability = 0;
            merge.Invoke(first, new object[] { second });
            Assert.That(first.itemCount, Is.EqualTo(64));
            Assert.That(second.itemCount, Is.EqualTo(1));
            Assert.That(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).pickups, Has.Count.EqualTo(2));

            first.itemCount = 63;
            LogAssert.Expect(LogType.Error,
                new System.Text.RegularExpressions.Regex("Destroy may not be called from edit mode"));
            merge.Invoke(first, new object[] { second });
            Assert.That(first.itemCount, Is.EqualTo(64));
            Assert.That(second.itemCount, Is.Zero);
            var saved = tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>());
            Assert.That(saved.pickups, Has.Count.EqualTo(1));
            Assert.That(saved.pickups[0].drop, Is.EqualTo(first.GetInstanceID()));

            block.maxToolUses = 10;
            first.itemCount = second.itemCount = 1;
            merge.Invoke(first, new object[] { second });
            Assert.That(first.itemCount, Is.EqualTo(1));
            Assert.That(second.itemCount, Is.EqualTo(1));
        }
        finally
        {
            Object.DestroyImmediate(firstObject);
            Object.DestroyImmediate(secondObject);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void SettledDropsMergeAcrossSpatialBucketsOnlyWithinRange()
    {
        var clockObject = new GameObject("Drop merge clock");
        clockObject.SetActive(false);
        var firstObject = new GameObject("First drop");
        var nearObject = new GameObject("Nearby drop");
        var farObject = new GameObject("Distant drop");
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousClock = SimulationClock.Instance;
        var clockInstance = typeof(SimulationClock).GetProperty(nameof(SimulationClock.Instance));
        try
        {
            var clock = clockObject.AddComponent<SimulationClock>();
            clockInstance.SetValue(null, clock);
            clock.RestoreState(1f, SimulationClock.Speed.Normal);
            var first = firstObject.AddComponent<VoxelItemDrop>();
            var near = nearObject.AddComponent<VoxelItemDrop>();
            var far = farObject.AddComponent<VoxelItemDrop>();
            first.blockData = near.blockData = far.blockData = block;
            first.itemCount = 63;
            near.itemCount = far.itemCount = 2;
            first.transform.position = new Vector3(1.49f, 0f, 0f);
            near.transform.position = new Vector3(1.51f, 0f, 0f);
            far.transform.position = new Vector3(3.1f, 0f, 0f);
            SetField(first, "<IsSettled>k__BackingField", true);
            SetField(near, "<IsSettled>k__BackingField", true);
            SetField(far, "<IsSettled>k__BackingField", true);
            var register =
                typeof(VoxelItemDrop).GetMethod("UpdateMergeBucket", BindingFlags.Instance | BindingFlags.NonPublic);
            register.Invoke(first, null);
            register.Invoke(near, null);
            register.Invoke(far, null);
            typeof(VoxelItemDrop).GetMethod("MergeNearby", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(first, null);
            Assert.That(first.itemCount, Is.EqualTo(64));
            Assert.That(near.itemCount, Is.EqualTo(1));
            Assert.That(far.itemCount, Is.EqualTo(2));
        }
        finally
        {
            clockInstance.SetValue(null, previousClock);
            Object.DestroyImmediate(firstObject);
            Object.DestroyImmediate(nearObject);
            Object.DestroyImmediate(farObject);
            Object.DestroyImmediate(clockObject);
            Object.DestroyImmediate(block);
        }
    }

    [TestCase(false, MiningPickupMode.Off, MiningPickupMode.AfterEachBlock, true)]
    [TestCase(true, MiningPickupMode.AfterOrder, MiningPickupMode.AfterOrder, false)]
    public void PawnSavesApplyNewDefaultsOnlyToOlderSaves(bool hasCurrentDefaults,
        MiningPickupMode savedPickup, MiningPickupMode expectedPickup, bool expectedReturnHome)
    {
        if (pawn.stats == null)
            SetField(pawn, "<stats>k__BackingField", pawnObject.AddComponent<PlayerStats>());
        for (int i = 0; i < pawn.inventory.Length; i++) pawn.inventory[i] = new InventorySlot();
        var state = pawn.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>());
        Assert.That(state.displayName, Is.Not.Empty);
        Assert.That(state.uiColor.a, Is.EqualTo(1f));
        Assert.That(state.hasCurrentIdleAndPickupDefaults, Is.True);
        state.hasCurrentIdleAndPickupDefaults = hasCurrentDefaults;
        state.returnHome = false;
        state.miningPickup = savedPickup;

        tracker.Dispose();
        pawn.RestoreState(JsonUtility.FromJson<ColonySave.PawnState>(JsonUtility.ToJson(state)), null);
        tracker = pawn.JobTracker;

        Assert.That(pawn.miningPickup, Is.EqualTo(expectedPickup));
        Assert.That(pawn.returnHomeWhenIdle, Is.EqualTo(expectedReturnHome));
    }

    [Test]
    public void HomeReplacesPriorHomeAndForbiddenOverridesAvoidAtAnyHeight()
    {
        pawn.AddZone(new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.one));
        Vector3Int corner = new Vector3Int(5, 2, 5);
        Vector3Int otherCorner = new Vector3Int(3, 5, 3);
        pawn.AddZone(new PawnZone(PawnZoneKind.Home, corner, otherCorner));
        pawn.AddZone(new PawnZone(PawnZoneKind.Avoid, corner, otherCorner));
        Assert.That(pawn.Zones.Count, Is.EqualTo(2));
        Assert.That(pawn.TryGetHome(out PawnZone home), Is.True);
        Assert.That(home.Contains(Vector3Int.zero), Is.False);

        Vector3Int elevated = new Vector3Int(4, 50, 4);
        Assert.That(home.Contains(elevated), Is.True);
        Assert.That(pawn.AllowsPathCell(elevated), Is.True);
        Assert.That(pawn.ZonePathCost(elevated), Is.GreaterThan(0));
        pawn.AddZone(new PawnZone(PawnZoneKind.Forbidden, corner, otherCorner));
        Assert.That(pawn.AllowsPathCell(elevated), Is.False);
        pawn.RemoveZone(2);
        Assert.That(pawn.AllowsPathCell(elevated), Is.True);
    }

    [TestCase(true, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, false, true)]
    public void ZoneAppearanceSurvivesSaving(bool showTint, bool showOutline, bool tintEdgesOnly)
    {
        var zone = new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.one)
        {
            Tint = new Color(0.25f, 0.5f, 0.75f, 0.25f),
            OutlineColor = Color.black,
            ShowTint = showTint,
            ShowOutline = showOutline,
            TintEdgesOnly = tintEdgesOnly
        };
        var save = new ColonySave();
        save.CaptureZone(zone, new Dictionary<PawnZone, int>());
        var restored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save)).zones[0].Restore();

        Assert.That(restored.Tint, Is.EqualTo(zone.Tint));
        Assert.That(restored.OutlineColor, Is.EqualTo(zone.OutlineColor));
        Assert.That(restored.ShowTint, Is.EqualTo(showTint));
        Assert.That(restored.ShowOutline, Is.EqualTo(showOutline));
        Assert.That(restored.TintEdgesOnly, Is.EqualTo(tintEdgesOnly));
    }

    [Test]
    public void ZonesDefaultToTintWithoutOutline()
    {
        Assert.That(new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.one).ShowOutline, Is.False);
        var zone = JsonUtility.FromJson<ColonySave.ZoneState>(
            "{\"tint\":{\"r\":0.25,\"g\":0.5,\"b\":0.75,\"a\":0.25}}").Restore();
        Assert.That(zone.ShowTint, Is.True);
        Assert.That(zone.TintEdgesOnly, Is.False);
        Assert.That(zone.ShowOutline, Is.False);
        Assert.That(zone.OutlineColor, Is.EqualTo(new Color(0.25f, 0.5f, 0.75f)));
    }

    [TestCase(JobDef.Mine)]
    [TestCase(JobDef.Place)]
    public void WorkAreasDefaultToTintWithoutOutlineAndSaveOverrides(JobDef kind)
    {
        var state = JsonUtility.FromJson<ColonySave.OrderState>($"{{\"kind\":{(int)kind}}}");
        var pawns = new Dictionary<int, Pawn>();
        var order = ColonyWorkOrder.Restore(null, state, pawns);
        Assert.That(order.ShowTint, Is.True);
        Assert.That(order.ShowOutline, Is.False);

        order.ShowTint = false;
        order.ShowOutline = true;
        var saved = JsonUtility.FromJson<ColonySave.OrderState>(JsonUtility.ToJson(order.CaptureState(1)));
        var restored = ColonyWorkOrder.Restore(null, saved, pawns);
        Assert.That(restored.ShowTint, Is.False);
        Assert.That(restored.ShowOutline, Is.True);
    }

    [Test]
    public void ChopTreeZoneCollectsConnectedNaturalBlocksAndPreservesTargetsInSaves()
    {
        var root = new GameObject("Tree zone world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var other = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "TreeZoneWood";
            wood.isTreePart = true;
            other.name = "TreeZoneStone";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood, other });
            var ids = (Dictionary<string, byte>)GetField(manager, "nameToId");
            ids.Add(wood.name, 1);
            ids.Add(other.name, 2);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            chunk.SetBlock(3, 2, 3, wood);
            chunk.SetBlock(4, 3, 3, wood);
            chunk.SetBlock(5, 4, 3, wood);
            chunk.SetBlock(5, 3, 4, wood, origin: BlockOrigin.PlayerPlaced);
            chunk.SetBlock(3, 3, 4, wood, origin: BlockOrigin.Unknown);
            chunk.SetBlock(4, 2, 4, other);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, new Vector3Int(3, 0, 3), new Vector3Int(3, 0, 3));
            typeof(PawnZone).GetMethod("DiscoverTrees", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(zone, new object[] { world, 0f });
            var targets = (HashSet<Vector3Int>)GetField(zone, "treeTargets");
            Assert.That(targets,
                Is.EquivalentTo(new[] { new Vector3Int(3, 2, 3), new Vector3Int(4, 3, 3), new Vector3Int(5, 4, 3) }));

            var save = new ColonySave();
            save.CaptureZone(zone, new Dictionary<PawnZone, int>());
            var restored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save)).zones[0].Restore();
            Assert.That((HashSet<Vector3Int>)GetField(restored, "treeTargets"), Is.EquivalentTo(targets));

            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(2, 1, 3));
            pawn.AddZone(restored);
            var start = typeof(PawnJobTracker).GetMethod("TryStartTreeJob",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(start.Invoke(tracker, null), Is.True);
            var job = (Job)GetField(tracker, "currentJob");
            Assert.That(job.TargetGrid, Is.EqualTo(new Vector3Int(5, 4, 3)));
            Assert.That(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).active, Is.Null);
            chunk.SetBlock(5, 4, 3, wood, origin: BlockOrigin.PlayerPlaced);
            var driver = (JobDriver)GetField(tracker, "currentDriver");
            driver.Execute(0.1f);
            Assert.That(driver.IsFinished, Is.True);
            Assert.That(world.GetBlockOrigin(job.TargetGrid), Is.EqualTo(BlockOrigin.PlayerPlaced));
            Assert.That(world.GetBlock(job.TargetGrid), Is.SameAs(wood));
            Assert.That(((HashSet<Vector3Int>)GetField(restored, "treeTargets")).Contains(job.TargetGrid), Is.False);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
            Object.DestroyImmediate(other);
        }
    }

    [Test]
    public void TreeWorkerPrefersReachableWoodThenClearsNaturalCoveringLeaves()
    {
        var root = new GameObject("Covered tree world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var leaf = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "CoveredTreeWood";
            wood.isTreePart = true;
            leaf.name = "CoveredTreeLeaf";
            leaf.isTreePart = leaf.isTreeLeaf = true;
            leaf.durability = 5f;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood, leaf });
            var ids = (Dictionary<string, byte>)GetField(manager, "nameToId");
            ids.Add(wood.name, 1);
            ids.Add(leaf.name, 2);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            var upper = new Vector3Int(4, 3, 3);
            var lower = new Vector3Int(4, 2, 3);
            for (int x = 3; x <= 5; x++)
            for (int y = 2; y <= 4; y++)
            for (int z = 2; z <= 4; z++)
                chunk.SetBlock(x, y, z, leaf);
            chunk.SetBlock(3, 2, 3, null);
            chunk.SetBlock(upper.x, upper.y, upper.z, wood);
            chunk.SetBlock(lower.x, lower.y, lower.z, wood);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, upper, upper);
            SetField(zone, "nextTreeScan", float.PositiveInfinity);
            var targets = (HashSet<Vector3Int>)GetField(zone, "treeTargets");
            targets.Add(upper);
            targets.Add(lower);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 3));
            for (int i = 0; i < pawn.inventory.Length; i++) pawn.inventory[i] = new InventorySlot();
            pawn.AddZone(zone);
            var start = typeof(PawnJobTracker).GetMethod("TryStartTreeJob",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(start.Invoke(tracker, null), Is.True);
            Assert.That(((Job)GetField(tracker, "currentJob")).TargetGrid, Is.EqualTo(lower));

            chunk.SetBlock(lower.x, lower.y, lower.z, leaf);
            chunk.SetBlock(2, 2, 3, leaf);
            var obstruction = typeof(VoxelPathHelper).GetMethod("TryFindMiningLeafObstruction",
                BindingFlags.Static | BindingFlags.NonPublic);
            object[] rayArguments = { world, pawn.LogicalGridPos, upper, Vector3Int.zero };
            Assert.That(obstruction.Invoke(null, rayArguments), Is.True);
            Assert.That(rayArguments[3], Is.EqualTo(new Vector3Int(2, 2, 3)));
            SetField(tracker, "nextTreePoll", 0f);
            Assert.That(start.Invoke(tracker, null), Is.True);
            var leafJob = (Job)GetField(tracker, "currentJob");
            Assert.That(world.GetBlock(leafJob.TargetGrid), Is.SameAs(leaf));
            var driver = (JobDriver)GetField(tracker, "currentDriver");
            driver.Execute(0.5f);
            Assert.That(leafJob.MiningProgress, Is.GreaterThan(0f));
            chunk.SetBlock(leafJob.TargetGrid.x, leafJob.TargetGrid.y, leafJob.TargetGrid.z, leaf,
                origin: BlockOrigin.PlayerPlaced);
            driver.Execute(1f);
            Assert.That(driver.IsFinished, Is.True);
            Assert.That(world.GetBlock(leafJob.TargetGrid), Is.SameAs(leaf));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
            Object.DestroyImmediate(leaf);
        }
    }

    [Test]
    public void ChopTreeWorkersFinishOneWoodGroupAndIgnoreLeaves()
    {
        var root = new GameObject("Tree groups world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var leaf = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "GroupWood";
            wood.isTreePart = true;
            leaf.name = "GroupLeaf";
            leaf.isTreePart = leaf.isTreeLeaf = true;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood, leaf });
            var ids = (Dictionary<string, byte>)GetField(manager, "nameToId");
            ids.Add(wood.name, 1);
            ids.Add(leaf.name, 2);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            chunk.SetBlock(2, 2, 3, wood);
            chunk.SetBlock(2, 3, 3, wood);
            chunk.SetBlock(5, 2, 3, wood);
            chunk.SetBlock(5, 4, 3, wood);
            chunk.SetBlock(5, 3, 3, wood);
            for (int x = 2; x <= 5; x++) chunk.SetBlock(x, 4, 4, leaf);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, new Vector3Int(3, 0, 4), new Vector3Int(3, 0, 4));
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 2, 3));
            pawn.AddZone(zone);
            var start = typeof(PawnJobTracker).GetMethod("TryStartTreeJob",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(start.Invoke(tracker, null), Is.True);
            var first = (Job)GetField(tracker, "currentJob");
            Assert.That(first.TargetGrid, Is.EqualTo(new Vector3Int(2, 3, 3)));
            var save = new ColonySave();
            save.CaptureZone(zone, new Dictionary<PawnZone, int>());
            var restored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save)).zones[0].Restore();
            var groups = (List<HashSet<Vector3Int>>)GetField(restored, "treeGroups");
            Assert.That(groups, Has.Count.EqualTo(2));
            Assert.That((HashSet<Vector3Int>)GetField(restored, "treeTargets"), Has.Count.EqualTo(5));

            chunk.SetBlock(2, 3, 3, null);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(5, 2, 3));
            SetField(tracker, "nextTreePoll", 0f);
            Assert.That(start.Invoke(tracker, null), Is.True);
            Assert.That(((Job)GetField(tracker, "currentJob")).TargetGrid, Is.EqualTo(new Vector3Int(2, 2, 3)));
            chunk.SetBlock(5, 3, 3, null);
            typeof(PawnZone).GetMethod("RefreshTreeGroups", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(zone, new object[] { world });
            var splitSave = new ColonySave();
            splitSave.CaptureZone(zone, new Dictionary<PawnZone, int>());
            var splitRestored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(splitSave)).zones[0].Restore();
            var splitGroups = (List<HashSet<Vector3Int>>)GetField(splitRestored, "treeGroups");
            Assert.That(splitGroups.Exists(group => group.Contains(new Vector3Int(5, 2, 3)) &&
                                                    group.Contains(new Vector3Int(5, 4, 3))), Is.True);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
            Object.DestroyImmediate(leaf);
        }
    }

    [TestCase(4, -1, 4, -1)]
    [TestCase(4, 6, 0, -1)]
    [TestCase(0, -1, 0, 3)]
    [TestCase(8, 3, 4, -1)]
    public void TunnelValidationMatchesVoxelReference(int bottomMin, int bottomMax, int surfaceMin, int surfaceMax)
    {
        var root = new GameObject("Tunnel validation world");
        root.SetActive(false);
        try
        {
            var world = root.AddComponent<VoxelWorld>();
            world.caveMinY = bottomMin;
            world.caveMaxY = bottomMax;
            world.caveSurfaceDepth = surfaceMin;
            world.caveMaxSurfaceDepth = surfaceMax;
            var heights = (Dictionary<Vector2Int, int>)GetField(world, "tunnelTerrainHeights");
            for (int x = -12; x <= 12; x++)
            for (int z = -12; z <= 12; z++)
                heights.Add(new Vector2Int(x, z), 8 + (x * x + z * z) % 7);
            var validate = typeof(VoxelWorld).GetMethod("CanCarveTunnelSegment",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var random = new System.Random(7919);
            for (int sample = 0; sample < 100; sample++)
            {
                var a = new Vector3(random.Next(-5, 6), random.Next(-2, 21), random.Next(-5, 6));
                var b = sample % 4 == 0 ? a : new Vector3(random.Next(-5, 6), random.Next(-2, 21), random.Next(-5, 6));
                float radius = sample % 3 == 0 ? 1f : sample % 3 == 1 ? 2.5f : 4f;
                Vector3 segment = b - a;
                bool expected = true;
                for (int x = Mathf.FloorToInt(Mathf.Min(a.x, b.x) - radius);
                     x <= Mathf.CeilToInt(Mathf.Max(a.x, b.x) + radius);
                     x++)
                for (int z = Mathf.FloorToInt(Mathf.Min(a.z, b.z) - radius);
                     z <= Mathf.CeilToInt(Mathf.Max(a.z, b.z) + radius);
                     z++)
                {
                    int surface = heights[new Vector2Int(x, z)];
                    int floor = Mathf.Max(0, bottomMin);
                    if (surfaceMax >= 0) floor = Mathf.Max(floor, surface - surfaceMax);
                    int ceiling = Mathf.Min(Chunk.WORLD_HEIGHT - 1, surface - Mathf.Max(0, surfaceMin));
                    if (bottomMax >= 0) ceiling = Mathf.Min(ceiling, bottomMax);
                    for (int y = Mathf.FloorToInt(Mathf.Min(a.y, b.y) - radius);
                         y <= Mathf.CeilToInt(Mathf.Max(a.y, b.y) + radius);
                         y++)
                    {
                        Vector3 offset = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) - a;
                        float t = segment.sqrMagnitude > 0f
                            ? Mathf.Clamp01(Vector3.Dot(offset, segment) / segment.sqrMagnitude)
                            : 0f;
                        if ((offset - segment * t).sqrMagnitude <= radius * radius &&
                            y <= surface && (y < floor || y > ceiling))
                            expected = false;
                    }
                }

                Assert.That(validate.Invoke(world, new object[] { a, b, radius }), Is.EqualTo(expected),
                    $"Segment {sample}: {a} -> {b}, radius {radius}");
            }
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void NaturalLeavesDecayOnlyWhenUnsupportedAndNeighborsAreLoaded()
    {
        var root = new GameObject("Leaf decay world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var leaf = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "DecayWood";
            wood.isTreePart = true;
            leaf.name = "DecayLeaf";
            leaf.isTreePart = leaf.isTreeLeaf = true;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood, leaf });
            var ids = (Dictionary<string, byte>)GetField(manager, "nameToId");
            ids.Add(wood.name, 1);
            ids.Add(leaf.name, 2);
            var world = root.AddComponent<VoxelWorld>();
            var create =
                typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            create.Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            var ticks = root.AddComponent<VoxelTickManager>();
            ticks.world = world;
            var decay = typeof(VoxelTickManager).GetMethod("AttemptLeafDecay",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var target = new Vector3Int(3, 3, 3);
            chunk.SetBlock(3, 3, 3, leaf);
            chunk.SetBlock(4, 3, 3, leaf);
            chunk.SetBlock(4, 4, 3, leaf);
            chunk.SetBlock(5, 3, 3, wood, origin: BlockOrigin.PlayerPlaced);
            decay.Invoke(ticks, new object[] { target });
            Assert.That(world.GetBlock(target), Is.SameAs(leaf));
            chunk.SetBlock(5, 3, 3, null);
            decay.Invoke(ticks, new object[] { target });
            Assert.That(world.GetBlock(target), Is.Null);
            chunk.SetBlock(3, 3, 3, leaf, origin: BlockOrigin.PlayerPlaced);
            decay.Invoke(ticks, new object[] { target });
            Assert.That(world.GetBlock(target), Is.SameAs(leaf));
            chunk.SetBlock(3, 3, 3, leaf, origin: BlockOrigin.Unknown);
            decay.Invoke(ticks, new object[] { target });
            Assert.That(world.GetBlock(target), Is.SameAs(leaf));

            var boundary = new Vector3Int(7, 3, 3);
            chunk.SetBlock(7, 3, 3, leaf);
            decay.Invoke(ticks, new object[] { boundary });
            Assert.That(world.GetBlock(boundary), Is.SameAs(leaf));
            create.Invoke(world, new object[] { Vector3Int.right });
            decay.Invoke(ticks, new object[] { boundary });
            Assert.That(world.GetBlock(boundary), Is.Null);

            for (int x = 1; x <= 6; x++) chunk.SetBlock(x, 2, 2, leaf);
            chunk.SetBlock(7, 2, 2, wood);
            var distanceTarget = new Vector3Int(1, 2, 2);
            decay.Invoke(ticks, new object[] { distanceTarget });
            Assert.That(world.GetBlock(distanceTarget), Is.SameAs(leaf));
            chunk.SetBlock(7, 2, 2, leaf);
            world.GetChunkByCoord(1, 0, 0).SetBlock(0, 2, 2, wood);
            decay.Invoke(ticks, new object[] { distanceTarget });
            Assert.That(world.GetBlock(distanceTarget), Is.Null);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
            Object.DestroyImmediate(leaf);
        }
    }

    [Test]
    public void ChopTreeZoneWaitsForNeighborChunksBeforeClaimingBoundaryTree()
    {
        var root = new GameObject("Boundary tree world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "BoundaryTreeWood";
            wood.isTreePart = true;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(wood.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            var create =
                typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            create.Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            chunk.SetBlock(7, 3, 3, wood);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, new Vector3Int(7, 0, 3), new Vector3Int(7, 0, 3));
            var discover = typeof(PawnZone).GetMethod("DiscoverTrees", BindingFlags.Instance | BindingFlags.NonPublic);
            var targets = (HashSet<Vector3Int>)GetField(zone, "treeTargets");
            discover.Invoke(zone, new object[] { world, 0f });
            Assert.That(targets, Is.Empty);
            create.Invoke(world, new object[] { Vector3Int.right });
            world.GetChunkByCoord(1, 0, 0).SetBlock(0, 3, 3, wood);
            discover.Invoke(zone, new object[] { world, 6f });
            Assert.That(targets, Is.EquivalentTo(new[] { new Vector3Int(7, 3, 3), new Vector3Int(8, 3, 3) }));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
        }
    }

    [Test]
    public void AssignedTreeWorkerHarvestsNaturalBlockAndStopsWhenUnassigned()
    {
        var root = new GameObject("Tree worker world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "TreeWorkerWood";
            wood.isTreePart = true;
            wood.durability = 0.5f;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(wood.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            chunk.SetBlock(4, 2, 3, wood);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, new Vector3Int(4, 0, 3), new Vector3Int(4, 0, 3));
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(2, 1, 3));
            for (int i = 0; i < pawn.inventory.Length; i++) pawn.inventory[i] = new InventorySlot();
            pawn.AddZone(zone);
            var start = typeof(PawnJobTracker).GetMethod("TryStartTreeJob",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(start.Invoke(tracker, null), Is.True);
            var driver = (JobDriver)GetField(tracker, "currentDriver");
            LogAssert.Expect(LogType.Error,
                new System.Text.RegularExpressions.Regex("Destroy may not be called from edit mode"));
            LogAssert.Expect(LogType.Error,
                new System.Text.RegularExpressions.Regex(
                    "Instantiating mesh due to calling MeshFilter.mesh during edit mode"));
            driver.Execute(1f);
            Assert.That(driver.IsFinished, Is.True);
            Assert.That(world.GetBlock(new Vector3Int(4, 2, 3)), Is.Null);
            Assert.That((HashSet<Vector3Int>)GetField(zone, "treeTargets"), Is.Empty);

            chunk.SetBlock(4, 2, 3, wood);
            var job = new Job(JobDef.Mine, new Vector3Int(4, 2, 3));
            SetField(job, "TreeZone", zone);
            driver.Bind(pawn, job);
            pawn.SetZoneAssigned(zone, false);
            driver.Execute(1f);
            Assert.That(driver.IsFinished, Is.True);
            Assert.That(world.GetBlock(job.TargetGrid), Is.SameAs(wood));
        }
        finally
        {
            foreach (var drop in new List<VoxelItemDrop>(VoxelItemDrop.ActiveDrops))
                if (drop.World != null && drop.World.gameObject == root)
                    Object.DestroyImmediate(drop.gameObject);
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
        }
    }

    [Test]
    public void ZoneTintKeepsTopSideAndUndersideFacesInTheirOwningColumn()
    {
        var chunkObject = new GameObject("Tint test chunk");
        chunkObject.SetActive(false);
        Mesh mesh = null;
        try
        {
            var chunk = chunkObject.AddComponent<Chunk>();
            var terrain = (MeshData)GetField(chunk, "terrainMesh");
            AddTestFace(terrain, new Vector3(0, 1, 1), Vector3.right, Vector3.back);
            AddTestFace(terrain, Vector3.right, Vector3.up, Vector3.forward);
            AddTestFace(terrain, Vector3.zero, Vector3.right, Vector3.forward);
            AddTestFace(terrain, new Vector3(1, 1, 2), Vector3.right, Vector3.back);

            var zone = new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.zero);
            var createTint =
                typeof(Chunk).GetMethod("CreateAreaTintMesh", BindingFlags.Instance | BindingFlags.NonPublic);
            mesh = (Mesh)createTint.Invoke(chunk, new object[] { zone.Name, zone.min, zone.max, true, false });
            Assert.That(mesh.vertexCount, Is.EqualTo(12));
            Assert.That(mesh.vertices[0].y, Is.GreaterThan(1f));
            Assert.That(mesh.vertices[4].x, Is.GreaterThan(1f));
            Assert.That(mesh.vertices[8].y, Is.LessThan(0f));
        }
        finally
        {
            if (mesh != null) Object.DestroyImmediate(mesh);
            Object.DestroyImmediate(chunkObject);
        }
    }

    [TestCase(1, 1, 1)]
    [TestCase(1, 4, 4)]
    [TestCase(2, 4, 8)]
    [TestCase(4, 4, 12)]
    public void EdgeTintIncludesOnlyFootprintBoundaryAtEveryHeight(int width, int depth, int edgeCount)
    {
        var zone = new PawnZone(PawnZoneKind.Home, Vector3Int.zero, new Vector3Int(width - 1, 0, depth - 1))
        {
            TintEdgesOnly = true
        };
        int count = 0;
        for (int x = 0; x < width; x++)
        for (int z = 0; z < depth; z++)
        {
            var cell = new Vector3Int(x, 15, z);
            if (zone.ContainsTint(cell)) count++;
            Assert.That(zone.ContainsTint(cell), Is.EqualTo(zone.ContainsTint(new Vector3Int(x, -10, z))));
        }

        Assert.That(count, Is.EqualTo(edgeCount));
        Assert.That(zone.ContainsTint(new Vector3Int(-1, 0, 0)), Is.False);
        zone.TintEdgesOnly = false;
        Assert.That(zone.ContainsTint(new Vector3Int(width / 2, 0, depth / 2)), Is.True);
    }

    [Test]
    public void EdgeTintMeshUsesZoneBoundariesRatherThanChunkBoundaries()
    {
        var chunkObject = new GameObject("Edge tint test chunk");
        chunkObject.SetActive(false);
        Mesh mesh = null;
        try
        {
            var chunk = chunkObject.AddComponent<Chunk>();
            chunk.chunkCoord = Vector3Int.right;
            var terrain = (MeshData)GetField(chunk, "terrainMesh");
            AddTestFace(terrain, new Vector3(0, 1, 2), Vector3.right, Vector3.back);
            AddTestFace(terrain, new Vector3(1, 1, 2), Vector3.right, Vector3.back);
            AddTestFace(terrain, new Vector3(2, 3, 2), Vector3.right, Vector3.back);
            var createTint =
                typeof(Chunk).GetMethod("CreateAreaTintMesh", BindingFlags.Instance | BindingFlags.NonPublic);
            mesh = (Mesh)createTint.Invoke(chunk, new object[]
            {
                "Zone", new Vector3Int(15, 0, 0), new Vector3Int(18, 0, 3), true, true
            });
            Assert.That(mesh.vertexCount, Is.EqualTo(4));
            Assert.That(mesh.vertices[0].x, Is.EqualTo(2f));
            Assert.That(mesh.vertices[0].y, Is.EqualTo(3.002f).Within(0.0001f));
        }
        finally
        {
            if (mesh != null) Object.DestroyImmediate(mesh);
            Object.DestroyImmediate(chunkObject);
        }
    }

    [Test]
    public void MiningTintExcludesFacesOutsideTheDesignatedHeight()
    {
        var chunkObject = new GameObject("Mining tint test chunk");
        chunkObject.SetActive(false);
        Mesh mesh = null;
        try
        {
            var chunk = chunkObject.AddComponent<Chunk>();
            var terrain = (MeshData)GetField(chunk, "terrainMesh");
            AddTestFace(terrain, new Vector3(0, 1, 1), Vector3.right, Vector3.back);
            AddTestFace(terrain, new Vector3(0, 3, 1), Vector3.right, Vector3.back);

            var createTint =
                typeof(Chunk).GetMethod("CreateAreaTintMesh", BindingFlags.Instance | BindingFlags.NonPublic);
            mesh = (Mesh)createTint.Invoke(chunk,
                new object[] { "Mine", Vector3Int.zero, Vector3Int.zero, false, false });
            Assert.That(mesh.vertexCount, Is.EqualTo(4));
            Assert.That(mesh.vertices[0].y, Is.EqualTo(1.002f).Within(0.0001f));
        }
        finally
        {
            if (mesh != null) Object.DestroyImmediate(mesh);
            Object.DestroyImmediate(chunkObject);
        }
    }

    private static void AddTestFace(MeshData data, Vector3 a, Vector3 u, Vector3 v)
    {
        int i = data.vertices.Count;
        data.vertices.AddRange(new[] { a, a + u, a + v, a + u + v });
        data.triangles.AddRange(new[] { i, i + 1, i + 2, i + 2, i + 1, i + 3 });
    }

    [Test]
    public void CommanderFlightCannotCrossAnUnmeshedChunkEvenIfTheDestinationIsReady()
    {
        var root = new GameObject("Commander streaming test");
        root.SetActive(false);
        try
        {
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunks = (Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks");
            var revision = typeof(Chunk).GetProperty("MeshRevision", BindingFlags.Instance | BindingFlags.NonPublic);

            Chunk AddChunk(Vector3Int coordinate, int meshRevision)
            {
                var instance = new GameObject("Chunk");
                instance.SetActive(false);
                instance.transform.SetParent(root.transform);
                var chunk = instance.AddComponent<Chunk>();
                revision.SetValue(chunk, meshRevision);
                chunks.Add(coordinate, chunk);
                return chunk;
            }

            AddChunk(Vector3Int.left, 1);
            Chunk middle = AddChunk(Vector3Int.zero, 0);
            AddChunk(Vector3Int.right, 1);
            var clip = typeof(VoxelWorld).GetMethod("ClipCameraMove", BindingFlags.Instance | BindingFlags.NonPublic);
            Vector3 Clip(Vector3 start, Vector3 end) => (Vector3)clip.Invoke(world, new object[] { start, end });
            var from = new Vector3(-2, 2, 2);
            var to = new Vector3(9, 2, 2);

            Assert.That(Clip(from, to).x, Is.EqualTo(-0.01f).Within(0.001f));
            Assert.That(Clip(to, from).x, Is.EqualTo(8.01f).Within(0.001f));
            Assert.That(Clip(from, new Vector3(-2, 10, 2)).y, Is.EqualTo(7.99f).Within(0.001f));
            revision.SetValue(middle, 1);
            Assert.That(Clip(from, to), Is.EqualTo(to));
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void PawnUiIdentitySurvivesAColonySaveRoundTrip()
    {
        var state = new ColonySave.PawnState { displayName = pawn.DisplayName, uiColor = pawn.UiColor };
        var restored = JsonUtility.FromJson<ColonySave.PawnState>(JsonUtility.ToJson(state));
        Assert.That(restored.displayName, Is.EqualTo(state.displayName));
        Assert.That(restored.uiColor, Is.EqualTo(state.uiColor));
    }

    [TestCase("AARON SMITH", "Aaron Smith", "Aaron")]
    [TestCase("  alice McDonald  ", "Alice McDonald", "Alice")]
    [TestCase("CHLOÉ", "Chloé", "Chloé")]
    public void PawnNamesAreFormattedAndRestoredWithAFirstName(string savedName, string fullName, string firstName)
    {
        var state = pawn.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>());
        state.displayName = savedName;
        var restoredObject = new GameObject("Restored pawn name");
        try
        {
            var restored = restoredObject.AddComponent<Pawn>();
            restored.RestoreState(state, null);
            Assert.That(restored.DisplayName, Is.EqualTo(fullName));
            Assert.That(restored.FirstName, Is.EqualTo(firstName));
            var savedAgain =
                restored.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>());
            Assert.That(savedAgain.displayName, Is.EqualTo(fullName));
        }
        finally
        {
            Object.DestroyImmediate(restoredObject);
        }
    }

    [Test]
    public void GeneratedPawnNamesUseCapitalizedPoolEntries()
    {
        var pool = (string[])typeof(Pawn).GetMethod("LoadNamePool", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, null);
        Assert.That(pool, Does.Contain("Aaron"));
        Assert.That(pool, Does.Not.Contain("AARON"));
        Assert.That(pawn.FirstName, Is.EqualTo(pawn.DisplayName.Split(' ')[0]));
    }

    [TestCase(1600f, 1000f)]
    [TestCase(640f, 480f)]
    public void CommanderManagementOpensOnTheLeftBetweenTheRosterAndBottomBar(float width, float height)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var bar = (Rect)type.GetMethod("GetCommandBarRect", flags).Invoke(null, new object[] { width, height });
        var roster = (Rect)type.GetMethod("GetRosterRect", flags).Invoke(null, new object[] { width, 10 });
        var management = (Rect)type.GetMethod("GetManagementRect", flags)
            .Invoke(null, new object[] { width, roster, bar });
        Assert.That(bar.yMax, Is.EqualTo(height - 10f));
        Assert.That(bar.center.x, Is.EqualTo(width / 2f));
        Assert.That(management.xMin, Is.EqualTo(10f));
        Assert.That(management.xMax, Is.LessThan(width));
        Assert.That(management.yMin, Is.GreaterThan(roster.yMax));
        Assert.That(management.yMax, Is.LessThan(bar.yMin));
    }

    [TestCase(1600f, 1000f)]
    [TestCase(640f, 480f)]
    public void CommanderWorkMenuFitsBetweenRosterAndCommandBar(float width, float height)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var bar = (Rect)type.GetMethod("GetCommandBarRect", flags).Invoke(null, new object[] { width, height });
        var rosterRect = (Rect)type.GetMethod("GetRosterRect", flags).Invoke(null, new object[] { width, 10 });
        var panel = (Rect)type.GetMethod("GetWorkPrioritiesRect", flags)
            .Invoke(null, new object[] { width, rosterRect, bar });
        Assert.That(panel.center.x, Is.EqualTo(bar.center.x).Within(0.01f));
        Assert.That(panel.xMax, Is.LessThanOrEqualTo(width - 10f));
        Assert.That(panel.yMin, Is.GreaterThan(rosterRect.yMax));
        Assert.That(panel.yMax, Is.LessThan(bar.yMin));
    }

    [Test]
    public void CommanderCraftGridShowsRecipeOutputAndIngredients()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var columns = type.GetMethod("CraftGridColumns", flags);
        Assert.That(columns.Invoke(null, new object[] { 420f }), Is.EqualTo(6));
        Assert.That(columns.Invoke(null, new object[] { 30f }), Is.EqualTo(1));
        var recipe = ScriptableObject.CreateInstance<CraftingRecipe>();
        var output = ScriptableObject.CreateInstance<BlockData>();
        var ingredient = ScriptableObject.CreateInstance<BlockData>();
        try
        {
            recipe.name = "Wooden tool";
            output.blockName = "Tool";
            ingredient.blockName = "Wood";
            recipe.output = output;
            recipe.outputCount = 2;
            recipe.ingredients = new[] { new CraftingRecipe.Ingredient { item = ingredient, count = 3 } };
            string description =
                (string)type.GetMethod("CraftRecipeDescription", flags).Invoke(null, new object[] { recipe });
            Assert.That(description, Does.Contain("Wooden tool").And.Contain("2 x Tool").And.Contain("3 x Wood"));
        }
        finally
        {
            Object.DestroyImmediate(recipe);
            Object.DestroyImmediate(output);
            Object.DestroyImmediate(ingredient);
        }
    }

    [Test]
    public void CommanderWorkMenuCoversEveryWorkTypeAndCyclesThroughAllPriorities()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var types = (PawnWorkType[])type.GetField("workPriorityTypes", flags).GetValue(null);
        var labels = (string[])type.GetField("workPriorityLabels", flags).GetValue(null);
        Assert.That(types, Is.EqualTo((PawnWorkType[])System.Enum.GetValues(typeof(PawnWorkType))));
        Assert.That(labels.Length, Is.EqualTo(types.Length));
        var next = type.GetMethod("NextWorkPriority", flags);
        int priority = 0;
        for (int expected = 1; expected <= 4; expected++)
        {
            priority = (int)next.Invoke(null, new object[] { priority });
            Assert.That(priority, Is.EqualTo(expected));
        }

        Assert.That(next.Invoke(null, new object[] { priority }), Is.EqualTo(0));
    }

    [Test]
    public void CommanderPriorityPaletteAndPixelFontAreAvailable()
    {
        var colors = (Color32[])typeof(Mode_Commander).GetField("priorityColors",
            BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        Assert.That(colors.Length, Is.EqualTo(5));
        for (int i = 0; i < colors.Length; i++)
        for (int j = i + 1; j < colors.Length; j++)
            Assert.That(colors[i], Is.Not.EqualTo(colors[j]));
        Assert.That(Resources.Load<Font>("CommanderUI/PixelifySans"), Is.Not.Null);
    }

    [TestCase(1600f, 1000f)]
    [TestCase(640f, 480f)]
    public void ZoneToolbarSitsAboveCommandBarAndBelowManagement(float width, float height)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var bar = (Rect)type.GetMethod("GetCommandBarRect", flags).Invoke(null, new object[] { width, height });
        var toolbar = (Rect)type.GetMethod("GetZoneToolbarRect", flags).Invoke(null, new object[] { bar });
        var roster = (Rect)type.GetMethod("GetRosterRect", flags).Invoke(null, new object[] { width, 10 });
        var management = (Rect)type.GetMethod("GetManagementRect", flags)
            .Invoke(null, new object[] { width, roster, toolbar });
        Assert.That(toolbar.width, Is.EqualTo(bar.width));
        Assert.That(toolbar.yMax, Is.LessThan(bar.yMin));
        Assert.That(management.yMax, Is.LessThan(toolbar.yMin));
    }

    [Test]
    public void CommanderInventoryFitsItsCardsAndStaysInsideTheAvailableScreenSpace()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var layout = type.GetMethod("GetInventoryRect", flags);
        var roster = (Rect)type.GetMethod("GetRosterRect", flags).Invoke(null, new object[] { 1600f, 100 });
        var bar = new Rect(450f, 834f, 700f, 156f);
        Rect Panel(int count) => (Rect)layout.Invoke(null, new object[] { 1600f, roster, bar, count });
        Assert.That(Panel(0).height, Is.LessThan(Panel(1).height));
        Assert.That(Panel(1).size, Is.EqualTo(new Vector2(300f, 210f)));
        Assert.That(Panel(2).size, Is.EqualTo(new Vector2(584f, 210f)));
        Assert.That(Panel(4).size, Is.EqualTo(new Vector2(584f, 362f)));
        Assert.That(Panel(5).size, Is.EqualTo(new Vector2(868f, 362f)));
        Assert.That(Panel(100), Is.EqualTo(Rect.MinMaxRect(10f, roster.yMax + 8f, 1590f, 826f)));
    }

    [Test]
    public void PawnInventoryGridContainsEveryOccupiedCellAsItExpands()
    {
        var cell = typeof(Mode_Commander).GetMethod("PawnInventoryCell", BindingFlags.Static | BindingFlags.NonPublic);
        var size = typeof(Mode_Commander).GetMethod("GetPawnInventoryGridSize",
            BindingFlags.Static | BindingFlags.NonPublic);
        for (int count = 2; count <= 100; count++)
        {
            var grid = (Vector2Int)size.Invoke(null, new object[] { count });
            for (int index = 0; index < count; index++)
            {
                var position = (Vector2Int)cell.Invoke(null, new object[] { index });
                Assert.That(position.x, Is.InRange(0, grid.x - 1), $"Pawn {index + 1} of {count}");
                Assert.That(position.y, Is.InRange(0, grid.y - 1), $"Pawn {index + 1} of {count}");
            }
        }
    }

    [Test]
    public void PawnInventoriesFillTheFirstSquareThenGrowAlongItsRightAndBottomEdges()
    {
        var cell = typeof(Mode_Commander).GetMethod("PawnInventoryCell", BindingFlags.Static | BindingFlags.NonPublic);
        var expected = new[]
        {
            new Vector2Int(1, 0), new Vector2Int(0, 0),
            new Vector2Int(1, 1), new Vector2Int(0, 1),
            new Vector2Int(2, 0), new Vector2Int(2, 1), new Vector2Int(2, 2),
            new Vector2Int(1, 2), new Vector2Int(0, 2),
            new Vector2Int(3, 0)
        };
        for (int i = 0; i < expected.Length; i++)
            Assert.That(cell.Invoke(null, new object[] { i }), Is.EqualTo(expected[i]));
    }

    [TestCase(1000f, 3, 500f)]
    [TestCase(600f, 5, 580f)]
    public void PawnRosterIsCenteredAndCapsWidthForScrolling(float screenWidth, int count, float expectedWidth)
    {
        var layout = typeof(Mode_Commander).GetMethod("GetRosterRect", BindingFlags.Static | BindingFlags.NonPublic);
        var rect = (Rect)layout.Invoke(null, new object[] { screenWidth, count });
        Assert.That(rect.width, Is.EqualTo(expectedWidth));
        Assert.That(rect.center.x, Is.EqualTo(screenWidth / 2f));
    }

    [Test]
    public void TradeWalksToRecipientBeforeHandingOverTheStack()
    {
        var root = new GameObject("Trade test");
        root.SetActive(false);
        var recipientObject = new GameObject("Trade recipient");
        var item = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, item });
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunk = root.AddComponent<Chunk>();
            typeof(Chunk).GetMethod("InitializeStorage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(chunk, new object[] { 8 });
            var blocks = (byte[])GetField(chunk, "blocks");
            for (int x = 1; x <= 4; x++) blocks[x + 8 * 2] = 1;
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var recipient = recipientObject.AddComponent<Pawn>();
            SetField(recipient, "<World>k__BackingField", world);
            SetField(recipient, "<LogicalGridPos>k__BackingField", new Vector3Int(4, 1, 2));
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 2));
            pawn.data = pawnData;
            pawn.inventory[0] = new InventorySlot { block = item, count = 3 };
            recipient.inventory[27] = new InventorySlot();

            var job = new Job(JobDef.Trade);
            SetField(job, "TradeRecipient", recipient);
            SetField(job, "TradeTargetSlot", 27);
            SetField(job, "TradeStack", pawn.inventory[0].Clone());
            tracker.QueueJob(job);

            tracker.ExecuteTracker(0.1f);
            Assert.That(pawn.LogicalGridPos, Is.EqualTo(new Vector3Int(2, 1, 2)));
            Assert.That(pawn.inventory[0].count, Is.EqualTo(3));
            Assert.That(recipient.inventory[27].IsEmpty, Is.True);

            SetField(pawn, "<IsMoving>k__BackingField", false);
            tracker.ExecuteTracker(0.1f);
            Assert.That(pawn.LogicalGridPos, Is.EqualTo(new Vector3Int(3, 1, 2)));
            tracker.ExecuteTracker(0.1f);
            Assert.That(recipient.inventory[27].IsEmpty, Is.True);

            SetField(pawn, "<IsMoving>k__BackingField", false);
            tracker.ExecuteTracker(0.1f);
            Assert.That(pawn.inventory[0].IsEmpty, Is.True);
            Assert.That(recipient.inventory[27].block, Is.SameAs(item));
            Assert.That(recipient.inventory[27].count, Is.EqualTo(3));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(recipientObject);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(item);
            Object.DestroyImmediate(pawnData);
        }
    }

    [TestCase(PawnZoneKind.Home)]
    [TestCase(PawnZoneKind.Allowed)]
    public void IdlePawnEntersAssignedAreaAndWandersWithoutCrossingItsBoundary(PawnZoneKind kind)
    {
        var root = new GameObject("Home wandering test");
        root.SetActive(false);
        var floor = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, floor });
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunk = root.AddComponent<Chunk>();
            typeof(Chunk).GetMethod("InitializeStorage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(chunk, new object[] { 8 });
            var blocks = (byte[])GetField(chunk, "blocks");
            for (int x = 1; x <= 4; x++) blocks[x + 8 * 2] = 1;
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            SetField(pawn, "<World>k__BackingField", world);
            pawn.data = pawnData;
            pawn.returnHomeWhenIdle = true;
            var home = new PawnZone(kind, new Vector3Int(2, 1, 2), new Vector3Int(3, 1, 2));
            pawn.SetZoneAssigned(home, true);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 2));

            var randomState = Random.state;
            try
            {
                tracker.ExecuteTracker(4f);
                Assert.That(pawn.LogicalGridPos, Is.EqualTo(new Vector3Int(2, 1, 2)));
                SetField(pawn, "<IsMoving>k__BackingField", false);
                tracker.ExecuteTracker(4f);
                Assert.That(pawn.LogicalGridPos, Is.EqualTo(new Vector3Int(3, 1, 2)));
            }
            finally
            {
                Random.state = randomState;
            }
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(floor);
            Object.DestroyImmediate(pawnData);
        }
    }

    [Test]
    public void AllowedZonesUseTheirUnionWithForbiddenTakingPrecedence()
    {
        var first = new PawnZone(PawnZoneKind.Allowed, Vector3Int.zero, Vector3Int.zero);
        Vector3Int far = Vector3Int.right * 4;
        var second = new PawnZone(PawnZoneKind.Allowed, far, far);
        Assert.That(pawn.AllowsPathCell(Vector3Int.right), Is.True);
        pawn.AddZone(first);
        pawn.AddZone(second);
        Assert.That(pawn.AllowsPathCell(Vector3Int.up), Is.True);
        Assert.That(pawn.AllowsPathCell(far), Is.True);
        Assert.That(pawn.AllowsPathCell(Vector3Int.right), Is.False);
        pawn.AddZone(new PawnZone(PawnZoneKind.Forbidden, far, far));
        Assert.That(pawn.AllowsPathCell(far), Is.False);
        pawn.SetZoneAssigned(first, false);
        pawn.SetZoneAssigned(second, false);
        Assert.That(pawn.AllowsPathCell(Vector3Int.right), Is.True);
    }

    [Test]
    public void DrawingPlacementAreaOpensZonesAndAssignsOnlySelectedActivePawns()
    {
        var root = new GameObject("Commander order world");
        root.SetActive(false);
        var unselectedObject = new GameObject("Unselected worker");
        var unselected = unselectedObject.AddComponent<Pawn>();
        var unselectedTracker = new PawnJobTracker(unselected);
        SetField(unselected, "<JobTracker>k__BackingField", unselectedTracker);
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new BlockData[] { null });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            SetField(chunk, "blocks", new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE]);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var controller = root.AddComponent<GameModeController>();
            controller.world = world;
            controller.movement = root.GetComponent<PlayerMovement>();
            var commander = new Mode_Commander(controller);
            ((List<Pawn>)GetField(commander, "selectedPawns")).Add(pawn);
            SetField(commander, "pendingJobDef", JobDef.Place);
            SetField(commander, "orderGridStart", Vector3Int.one);
            SetField(commander, "orderGridEnd", Vector3Int.one);

            typeof(Mode_Commander).GetMethod("FinishAreaTargeting", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(commander, null);

            var order = (ColonyWorkOrder)GetField(commander, "selectedOrder");
            Assert.That(order, Is.Not.Null);
            Assert.That(GetField(commander, "currentState").ToString(), Is.EqualTo("Menu"));
            Assert.That(GetField(commander, "managementTab").ToString(), Is.EqualTo("Zones"));
            Assert.That(order.NeedsMaterial, Is.True);
            Assert.That(order.IsAssigned(tracker), Is.True);
            Assert.That(order.IsAssigned(unselectedTracker), Is.False);
            Assert.That(order.WorkerCount, Is.EqualTo(1));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(unselectedObject);
            Object.DestroyImmediate(root);
        }
    }

    [TestCase(JobDef.Mine, false)]
    [TestCase(JobDef.Mine, true)]
    [TestCase(JobDef.Place, false)]
    [TestCase(JobDef.Place, true)]
    public void CompletedWorkAreasRemoveAssignmentsSelectionsTintsAndSaveEntries(JobDef kind, bool claimed)
    {
        var root = new GameObject("Completed designation world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            block.name = "CompletedDesignationBlock";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            var target = new Vector3Int(3, 2, 3);
            if (kind == JobDef.Mine) chunk.SetBlock(target.x, target.y, target.z, block);
            var order = new ColonyWorkOrder(world, kind, kind == JobDef.Place ? block : null, target, target);
            order.SetWorker(tracker, true);
            SetField(pawn, "<World>k__BackingField", world);
            pawn.inventory[0] = new InventorySlot { block = block, count = 2 };
            var controller = root.AddComponent<GameModeController>();
            controller.world = world;
            controller.movement = root.GetComponent<PlayerMovement>();
            var commander = new Mode_Commander(controller);
            commander.RestoreDesignations(new PawnZone[0], new[] { order });
            SetField(commander, "selectedOrder", order);
            SetField(commander, "draggingAreaFace", 0);
            var cache = (System.Collections.IDictionary)GetField(commander, "areaTintMeshes");
            cache.Add(order, new Dictionary<Chunk, (int, bool, Mesh)>());
            Job job = claimed ? order.TryClaim(tracker, 0f) : null;
            chunk.SetBlock(target.x, target.y, target.z, kind == JobDef.Mine ? null : block);
            if (claimed) order.Release(tracker, job, false, 1f);
            SetField(order, "nextRefresh", 0f);

            var save = new ColonySave();
            commander.CaptureDesignations(save, new Dictionary<PawnZone, int>(),
                new Dictionary<ColonyWorkOrder, int>());
            Assert.That(order.IsComplete, Is.True);
            Assert.That(order.WorkerCount, Is.Zero);
            Assert.That(order.IsAssigned(tracker), Is.False);
            Assert.That((List<ColonyWorkOrder>)GetField(tracker, "workOrders"), Is.Empty);
            Assert.That((List<ColonyWorkOrder>)GetField(commander, "colonyOrders"), Is.Empty);
            Assert.That(GetField(commander, "selectedOrder"), Is.Null);
            Assert.That(GetField(commander, "draggingAreaFace"), Is.EqualTo(-1));
            Assert.That(cache.Contains(order), Is.False);
            Assert.That(save.orders, Is.Empty);
            Assert.That(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).assignedOrders, Is.Empty);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void CompletedChopTreeZoneDeletesButPersistentAndUnfinishedZonesRemain()
    {
        var root = new GameObject("Completed tree designation world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "CompletedTreeWood";
            wood.isTreePart = true;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(wood.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            var target = new Vector3Int(3, 2, 3);
            chunk.SetBlock(3, 2, 3, wood);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, target, target);
            typeof(PawnZone).GetMethod("DiscoverTrees", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(zone, new object[] { world, 0f });
            Assert.That((HashSet<Vector3Int>)GetField(zone, "treeTargets"), Contains.Item(target));
            var save = new ColonySave();
            save.CaptureZone(zone, new Dictionary<PawnZone, int>());
            zone = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save)).zones[0].Restore();
            var home = new PawnZone(PawnZoneKind.Home, target, target);
            var empty = new PawnZone(PawnZoneKind.ChopTrees, Vector3Int.zero, Vector3Int.zero);
            var unloaded = new PawnZone(PawnZoneKind.ChopTrees, target, target);
            ((HashSet<Vector3Int>)GetField(unloaded, "treeTargets")).Add(new Vector3Int(40, 2, 40));
            var controller = root.AddComponent<GameModeController>();
            controller.world = world;
            controller.movement = root.GetComponent<PlayerMovement>();
            var commander = new Mode_Commander(controller);
            commander.RestoreDesignations(new[] { zone, home, empty, unloaded }, new ColonyWorkOrder[0]);
            pawn.AddZone(zone);
            pawn.AddZone(home);
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            SetField(commander, "selectedZone", zone);
            var cleanup = typeof(Mode_Commander).GetMethod("RemoveCompletedDesignations",
                BindingFlags.Instance | BindingFlags.NonPublic);
            cleanup.Invoke(commander, null);
            Assert.That(zone.IsDeleted, Is.False);
            chunk.SetBlock(3, 2, 3, null);
            SetField(zone, "nextTreeScan", 0f);
            cleanup.Invoke(commander, null);

            Assert.That(zone.IsDeleted, Is.True);
            Assert.That(pawn.IsAssignedTo(zone), Is.False);
            Assert.That(pawn.IsAssignedTo(home), Is.True);
            Assert.That(GetField(commander, "selectedZone"), Is.Null);
            Assert.That((List<PawnZone>)GetField(commander, "colonyZones"),
                Is.EquivalentTo(new[] { home, empty, unloaded }));
            save = new ColonySave();
            commander.CaptureDesignations(save, new Dictionary<PawnZone, int>(),
                new Dictionary<ColonyWorkOrder, int>());
            Assert.That(save.zones, Has.Count.EqualTo(3));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
        }
    }

    [Test]
    public void ChopTreeCompletionWaitsForPendingDiscoveryEvenAcrossSaveAndUnloading()
    {
        var root = new GameObject("Incomplete tree designation world");
        root.SetActive(false);
        var wood = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            wood.name = "PendingTreeWood";
            wood.isTreePart = true;
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, wood });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(wood.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            var target = new Vector3Int(world.ChunkSize - 1, 2, 3);
            chunk.SetBlock(target.x, target.y, target.z, wood);
            var zone = new PawnZone(PawnZoneKind.ChopTrees, target, target);
            SetField(zone, "treeWorkStarted", true);
            var complete =
                typeof(PawnZone).GetMethod("IsTreeWorkComplete", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(complete.Invoke(zone, new object[] { world, 0f }), Is.False);
            var save = new ColonySave();
            save.CaptureZone(zone, new Dictionary<PawnZone, int>());
            zone = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save)).zones[0].Restore();
            var chunks = (Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks");
            chunks.Remove(Vector3Int.zero);
            Assert.That(complete.Invoke(zone, new object[] { world, 10f }), Is.False);
            chunks.Add(Vector3Int.zero, chunk);
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.right });
            Assert.That(complete.Invoke(zone, new object[] { world, 20f }), Is.False);
            Assert.That((HashSet<Vector3Int>)GetField(zone, "treeTargets"), Contains.Item(target));
            Assert.That((HashSet<Vector3Int>)GetField(zone, "pendingTreeDiscovery"), Is.Empty);
            chunk.SetBlock(target.x, target.y, target.z, null);
            Assert.That(complete.Invoke(zone, new object[] { world, 30f }), Is.True);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(wood);
        }
    }

    [TestCase(0, 5, -5, 0)]
    [TestCase(1, 5, 0, 5)]
    [TestCase(0, -10, 0, 0)]
    [TestCase(1, 20000, 0, 16383)]
    public void ResizingAnAreaMovesOnlyTheChosenFaceAndClampsTheSize(int face, int cells, int expectedMin,
        int expectedMax)
    {
        var moveFace = typeof(Mode_Commander).GetMethod("MoveAreaFace", BindingFlags.Static | BindingFlags.NonPublic);
        object[] args = { Vector3Int.zero, Vector3Int.zero, face, cells, false };
        moveFace.Invoke(null, args);
        Assert.That(args[0], Is.EqualTo(Vector3Int.right * expectedMin));
        Assert.That(args[1], Is.EqualTo(Vector3Int.right * expectedMax));
    }

    [TestCase(2, 5, 5, 10)]
    [TestCase(3, 5, 10, 15)]
    [TestCase(2, 10000, 0, 10)]
    [TestCase(3, 10000, 10, Chunk.WORLD_HEIGHT - 1)]
    [TestCase(2, -10000, 10, 10)]
    [TestCase(3, -10000, 10, 10)]
    public void ZoneVerticalFacesResizeOutlineWithinWorldBounds(int face, int cells, int expectedMin, int expectedMax)
    {
        var moveFace = typeof(Mode_Commander).GetMethod("MoveAreaFace", BindingFlags.Static | BindingFlags.NonPublic);
        object[] args = { new Vector3Int(0, 10, 0), new Vector3Int(127, 10, 127), face, cells, true };
        moveFace.Invoke(null, args);
        Assert.That(args[0], Is.EqualTo(new Vector3Int(0, expectedMin, 0)));
        Assert.That(args[1], Is.EqualTo(new Vector3Int(127, expectedMax, 127)));
    }

    [Test]
    public void ClickingAnAreaOpensZonesAndSelectsTheMatchingArea()
    {
        var root = new GameObject("Commander area picking");
        root.SetActive(false);
        try
        {
            var controller = root.AddComponent<GameModeController>();
            controller.movement = root.GetComponent<PlayerMovement>();
            var commander = new Mode_Commander(controller);
            var zone = new PawnZone(PawnZoneKind.Allowed, Vector3Int.zero, Vector3Int.one) { ShowOutline = true };
            var order = ColonyWorkOrder.Restore(null, new ColonySave.OrderState
            {
                kind = JobDef.Mine, min = Vector3Int.right * 4, max = Vector3Int.right * 4,
                tasks = new List<ColonySave.TaskState>
                {
                    new ColonySave.TaskState
                        { job = new ColonySave.JobState { kind = JobDef.Mine, target = Vector3Int.right * 4 } }
                }
            }, new Dictionary<int, Pawn>());
            commander.RestoreDesignations(new[] { zone }, new[] { order });
            var select =
                typeof(Mode_Commander).GetMethod("TrySelectArea", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(
                select.Invoke(commander,
                    new object[] { new Ray(new Vector3(0.5f, 4f, 0.5f), Vector3.down), false, default(RaycastHit) }),
                Is.True);
            Assert.That(GetField(commander, "selectedZone"), Is.SameAs(zone));
            Assert.That(GetField(commander, "managementTab").ToString(), Is.EqualTo("Zones"));
            Assert.That(
                select.Invoke(commander,
                    new object[] { new Ray(new Vector3(4.5f, 4f, 0.5f), Vector3.down), false, default(RaycastHit) }),
                Is.True);
            Assert.That(GetField(commander, "selectedOrder"), Is.SameAs(order));
            Assert.That(GetField(commander, "selectedZone"), Is.Null);
            Assert.That(GetField(commander, "managementTab").ToString(), Is.EqualTo("Zones"));
            var getSelected =
                typeof(Mode_Commander).GetMethod("TryGetSelectedArea", BindingFlags.Instance | BindingFlags.NonPublic);
            object[] args = { Vector3Int.zero, Vector3Int.zero, false };
            Assert.That(getSelected.Invoke(commander, args), Is.True);
            Assert.That(args[0], Is.EqualTo(order.Min));
            Assert.That(args[1], Is.EqualTo(order.Max));
            Assert.That(args[2], Is.False);
            Assert.That(
                select.Invoke(commander,
                    new object[] { new Ray(new Vector3(0.5f, 4f, 0.5f), Vector3.down), false, default(RaycastHit) }),
                Is.True);
            Assert.That(GetField(commander, "selectedZone"), Is.SameAs(zone));
            Assert.That(GetField(commander, "selectedOrder"), Is.Null);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void ResizingMiningAreaKeepsAssignmentsAndTracksOnlyCellsInsideNewBounds()
    {
        var root = new GameObject("Resizable order world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            var cells = new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE];
            cells[1] = cells[2] = cells[3] = 1;
            SetField(chunk, "blocks", cells);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var order = new ColonyWorkOrder(world, JobDef.Mine, null, Vector3Int.right, Vector3Int.right * 2);
            order.SetWorker(tracker, true);
            var finished = order.TryClaim(tracker, 0);
            cells[finished.TargetGrid.x] = 0;
            order.Release(tracker, finished, attempted: true, now: 0);
            var inProgress = order.TryClaim(tracker, 0);
            inProgress.MiningProgress = 0.5f;

            var resize =
                typeof(ColonyWorkOrder).GetMethod("ResizeArea", BindingFlags.Instance | BindingFlags.NonPublic);
            resize.Invoke(order, new object[] { order.Min, Vector3Int.right * 3 });
            Assert.That(order.Total, Is.EqualTo(3));
            Assert.That(order.Remaining, Is.EqualTo(2));
            Assert.That(order.IsAssigned(tracker), Is.True);
            order.Release(tracker, inProgress, attempted: false, now: 0);
            Assert.That(order.TryClaim(tracker, 0), Is.SameAs(inProgress));
            Assert.That(inProgress.MiningProgress, Is.EqualTo(0.5f));

            resize.Invoke(order, new object[] { Vector3Int.right * 3, Vector3Int.right * 3 });
            Assert.That(order.Total, Is.EqualTo(1));
            Assert.That(order.Remaining, Is.EqualTo(1));
            Assert.That(order.TryClaim(tracker, 0).TargetGrid, Is.EqualTo(Vector3Int.right * 3));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void PlacementDraftSurvivesRestoreAndClaimsOnlyAfterMaterialAssignment()
    {
        var root = new GameObject("Placement draft world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            SetField(chunk, "blocks", new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE]);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            Vector3Int target = Vector3Int.one;
            var draft = new ColonyWorkOrder(world, JobDef.Place, null, target, target);
            var state = JsonUtility.FromJson<ColonySave.OrderState>(JsonUtility.ToJson(draft.CaptureState(1)));
            var restored = ColonyWorkOrder.Restore(world, state, new Dictionary<int, Pawn>());
            restored.SetWorker(tracker, true);
            pawn.inventory[0] = new InventorySlot { block = block, count = 1 };

            Assert.That(restored.NeedsMaterial, Is.True);
            Assert.That(restored.TryClaim(tracker, 0), Is.Null);
            Assert.That(restored.Remaining, Is.EqualTo(1));
            Assert.That(restored.TryAssignMaterial(block), Is.True);
            Assert.That(restored.WorkerCount, Is.EqualTo(1));
            var job = restored.TryClaim(tracker, 1);
            Assert.That(job, Is.Not.Null);
            Assert.That(job.TargetGrid, Is.EqualTo(target));
            Assert.That(job.BlockToPlace, Is.SameAs(block));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void PlacementSkipsDeferredPhasesAndRetriesWithoutLosingTargets()
    {
        var root = new GameObject("Deferred placement world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            var cells = new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE];
            SetField(chunk, "blocks", cells);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var lower = new Vector3Int(3, 1, 3);
            var upper = lower + Vector3Int.up;
            var order = new ColonyWorkOrder(world, JobDef.Place, block, lower, upper);
            order.SetWorker(tracker, true);
            pawn.inventory[0] = new InventorySlot { block = block, count = 2 };

            var blocked = order.TryClaim(tracker, 0f);
            Assert.That(blocked.TargetGrid, Is.EqualTo(lower));
            order.Release(tracker, blocked, attempted: true, now: 0f);
            var next = order.TryClaim(tracker, 0f);
            Assert.That(next, Is.Not.Null);
            Assert.That(next.TargetGrid, Is.EqualTo(upper));
            Assert.That(next.BuildPhase, Is.GreaterThan(blocked.BuildPhase));
            cells[upper.x + upper.z * Chunk.CHUNK_SIZE + upper.y * Chunk.CHUNK_SIZE * Chunk.CHUNK_SIZE] = 1;
            order.Release(tracker, next, attempted: true, now: 0f);
            Assert.That(order.Remaining, Is.EqualTo(1));
            Assert.That(order.TryClaim(tracker, 2.99f), Is.Null);
            Assert.That(order.TryClaim(tracker, 3f), Is.SameAs(blocked));
            cells[lower.x + lower.z * Chunk.CHUNK_SIZE + lower.y * Chunk.CHUNK_SIZE * Chunk.CHUNK_SIZE] = 1;
            order.Release(tracker, blocked, attempted: true, now: 3f);
            Assert.That(order.IsComplete, Is.True);
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PlacementTimesOutOccupiedTargetsAndMovesToAnotherBlock(bool selfOccupied)
    {
        var root = new GameObject("Occupied placement world");
        root.SetActive(false);
        var occupantObject = new GameObject("Placement occupant");
        var occupant = occupantObject.AddComponent<Pawn>();
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        var driver = new JobDriver_Place();
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            SetField(chunk, "blocks", new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE]);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var target = new Vector3Int(3, 1, 3);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", selfOccupied ? target : target + Vector3Int.left);
            SetField(occupant, "<World>k__BackingField", world);
            SetField(occupant, "<LogicalGridPos>k__BackingField", target);
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(occupant, null);
            pawn.inventory[0] = new InventorySlot { block = block, count = 2 };
            var order = new ColonyWorkOrder(world, JobDef.Place, block, target, target + Vector3Int.right);
            order.SetWorker(tracker, true);
            var job = order.TryClaim(tracker, 0f);
            Assert.That(job.TargetGrid, Is.EqualTo(target));
            driver.Bind(pawn, job);
            SetField(tracker, "currentJob", job);
            SetField(tracker, "currentDriver", driver);

            driver.Execute(0f);
            driver.Execute(2.99f);
            Assert.That(driver.IsFinished, Is.False);
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("cannot place at"));
            driver.Execute(0.02f);
            Assert.That(driver.IsFinished, Is.True);
            Assert.That(job.FailCount, Is.EqualTo(1));
            Assert.That(world.GetBlock(target), Is.Null);
            Assert.That(pawn.CountItem(block), Is.EqualTo(2));
            order.Release(tracker, job, attempted: true, now: 0f);
            Assert.That(order.TryClaim(tracker, 0f).TargetGrid, Is.EqualTo(target + Vector3Int.right));
            Assert.That(order.Remaining, Is.EqualTo(2));
        }
        finally
        {
            driver.InvalidatePath();
            typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(occupant, null);
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(occupantObject);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void PlacementTimesOutRepeatedlyBlockedPathSteps()
    {
        var root = new GameObject("Blocked placement path world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        var driver = new JobDriver_Place();
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            var chunk = root.AddComponent<Chunk>();
            SetField(chunk, "blocks", new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE]);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 1));
            pawn.inventory[0] = new InventorySlot { block = block, count = 1 };
            var target = new Vector3Int(5, 1, 1);
            var order = new ColonyWorkOrder(world, JobDef.Place, block, target, target);
            order.SetWorker(tracker, true);
            var job = order.TryClaim(tracker, 0f);
            driver.Bind(pawn, job);
            var pathField = typeof(JobDriver).GetField("currentPath", BindingFlags.Instance | BindingFlags.NonPublic);
            for (int i = 0; i < 3; i++)
            {
                pathField.SetValue(driver, new List<Vector3Int> { target + Vector3Int.left });
                if (i == 2)
                    LogAssert.Expect(LogType.Warning,
                        new System.Text.RegularExpressions.Regex("cannot reach the target"));
                driver.Execute(1f);
                Assert.That(pawn.IsMoving, Is.False);
                Assert.That(driver.IsFinished, Is.EqualTo(i == 2));
            }

            Assert.That(job.FailCount, Is.EqualTo(1));
            Assert.That(pathField.GetValue(driver), Is.Null);
            Assert.That(pawn.CountItem(block), Is.EqualTo(1));
        }
        finally
        {
            driver.InvalidatePath();
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PlacementFollowsCompletePathsButSkipsUnreachablePartialPaths(bool reachable)
    {
        var root = new GameObject("Placement route world");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        var driver = new JobDriver_Place();
        try
        {
            block.name = "PlacementRouteTest";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            for (int x = 1; x <= (reachable ? 6 : 2); x++) chunk.SetBlock(x, 0, 1, block);
            var start = new Vector3Int(1, 1, 1);
            var target = new Vector3Int(7, 1, 1);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", start);
            pawn.data = pawnData;
            pawn.transform.position = pawn.GetVisualPosition(start);
            pawn.buildPaths = false;
            pawn.inventory[0] = new InventorySlot { block = block, count = 1 };
            var order = new ColonyWorkOrder(world, JobDef.Place, block, target, target);
            order.SetWorker(tracker, true);
            var job = order.TryClaim(tracker, 0f);
            Assert.That(job, Is.Not.Null);
            driver.Bind(pawn, job);
            if (!reachable)
                LogAssert.Expect(LogType.Warning,
                    new System.Text.RegularExpressions.Regex("no accessible placement position"));
            for (int i = 0; i < 20 && !driver.IsFinished; i++)
            {
                driver.Execute(1f);
                if (!pawn.IsMoving) continue;
                pawn.transform.position = pawn.GetVisualPosition(pawn.LogicalGridPos);
                SetField(pawn, "<IsMoving>k__BackingField", false);
            }

            Assert.That(driver.IsFinished, Is.True);
            Assert.That(job.FailCount, Is.EqualTo(reachable ? 0 : 1));
            Assert.That(world.GetBlock(target), Is.SameAs(reachable ? block : null));
            Assert.That(pawn.CountItem(block), Is.EqualTo(reachable ? 0 : 1));
            if (!reachable) Assert.That(pawn.LogicalGridPos, Is.EqualTo(start));
        }
        finally
        {
            driver.InvalidatePath();
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
            Object.DestroyImmediate(pawnData);
        }
    }

    [Test]
    public void PawnsCanShareAnIndependentHomeZone()
    {
        var otherObject = new GameObject("Other resident");
        try
        {
            var other = otherObject.AddComponent<Pawn>();
            var home = new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.one);
            var replacement = new PawnZone(PawnZoneKind.Home, Vector3Int.right, Vector3Int.right);
            Assert.That(pawn.TryGetHome(out _), Is.False);
            pawn.SetZoneAssigned(home, true);
            other.SetZoneAssigned(home, true);
            pawn.SetZoneAssigned(replacement, true);

            Assert.That(other.TryGetHome(out var shared), Is.True);
            Assert.That(shared, Is.SameAs(home));
            Assert.That(pawn.IsAssignedTo(home), Is.False);
            Assert.That(pawn.IsAssignedTo(replacement), Is.True);
        }
        finally
        {
            Object.DestroyImmediate(otherObject);
        }
    }

    [Test]
    public void SharedOrderReleasesAnUnassignedWorkersClaimWithoutLosingProgress()
    {
        var worldObject = new GameObject("Shared order world");
        worldObject.SetActive(false);
        var otherObject = new GameObject("Second worker");
        var other = new PawnJobTracker(otherObject.AddComponent<Pawn>());
        var floor = ScriptableObject.CreateInstance<BlockData>();
        BlockManager previousManager = BlockManager.Instance;
        try
        {
            var manager = worldObject.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, floor });
            var world = worldObject.AddComponent<VoxelWorld>();
            var chunk = worldObject.AddComponent<Chunk>();
            var cells = new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE];
            cells[1] = 1;
            cells[2] = 1;
            SetField(chunk, "blocks", cells);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var order = new ColonyWorkOrder(world, JobDef.Mine, null, Vector3Int.right, Vector3Int.right * 2);

            Assert.That(order.TryClaim(tracker, 0), Is.Null);
            order.SetWorker(tracker, true);
            var first = order.TryClaim(tracker, 0);
            Assert.That(first, Is.Not.Null);
            first.MiningProgress = 0.5f;
            order.SetWorker(other, true);
            var second = order.TryClaim(other, 0);
            Assert.That(second, Is.Not.Null.And.Not.SameAs(first));

            order.SetWorker(tracker, false);
            Assert.That(order.Remaining, Is.EqualTo(2));
            cells[second.TargetGrid.x] = 0;
            order.Release(other, second, attempted: true, now: 0);
            Assert.That(order.Remaining, Is.EqualTo(1));
            var transferred = order.TryClaim(other, 0);
            Assert.That(transferred, Is.SameAs(first));
            Assert.That(transferred.MiningProgress, Is.EqualTo(0.5f));
            cells[transferred.TargetGrid.x] = 0;
            order.Release(other, transferred, attempted: true, now: 0);
            Assert.That(order.IsComplete, Is.True);
        }
        finally
        {
            other.Dispose();
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(otherObject);
            Object.DestroyImmediate(worldObject);
            Object.DestroyImmediate(floor);
        }
    }

    [Test]
    public void ColonySnapshotKeepsActiveTaskAndMiningDropLinked()
    {
        var snapshot = new ColonySave();
        var pawnState = new ColonySave.PawnState
        {
            id = 12, inventory = new ColonySave.Item[0], jobs = new ColonySave.TrackerState(),
            miningPickup = MiningPickupMode.AfterOrder, vitals = new ColonySave.Vitals { health = 63, hunger = 39 }
        };
        pawnState.zones.Add(1);
        pawnState.jobs.assignedOrders.Add(3);
        pawnState.jobs.activeOrder = 3;
        pawnState.jobs.pickups.Add(new ColonySave.PickupState { order = 3, drop = 42 });
        snapshot.pawns.Add(pawnState);
        snapshot.zones.Add(new ColonySave.ZoneState { id = 1, kind = PawnZoneKind.Home, tint = Color.cyan });
        var order = new ColonySave.OrderState { id = 3, kind = JobDef.Mine };
        order.tasks.Add(new ColonySave.TaskState
        {
            job = new ColonySave.JobState { kind = JobDef.Mine, target = Vector3Int.up, miningProgress = 0.75f }
        });
        snapshot.orders.Add(order);
        snapshot.drops.Add(new ColonySave.DropState
        {
            id = 42, miner = 12, position = Vector3.one, velocity = Vector3.down,
            item = new ColonySave.Item { block = "Test stone", count = 4 }
        });

        var copy = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(snapshot));
        var restoredOrder = ColonyWorkOrder.Restore(null, copy.orders[0], new Dictionary<int, Pawn>());
        var orders = new Dictionary<int, ColonyWorkOrder> { [3] = restoredOrder };
        tracker.RestoreState(copy.pawns[0].jobs, orders, new Dictionary<int, VoxelItemDrop>());
        var job = (Job)GetField(tracker, "currentJob");
        Assert.That(job.WorkOrder, Is.SameAs(restoredOrder));
        Assert.That(restoredOrder.IsAssigned(tracker), Is.True);
        Assert.That(job.MiningProgress, Is.EqualTo(0.75f));
        Assert.That(copy.pawns[0].jobs.pickups[0].drop, Is.EqualTo(copy.drops[0].id));
        Assert.That(copy.drops[0].miner, Is.EqualTo(copy.pawns[0].id));
        Assert.That(copy.drops[0].item.count, Is.EqualTo(4));
        Assert.That(copy.drops[0].velocity, Is.EqualTo(Vector3.down));
        Assert.That(copy.pawns[0].zones[0], Is.EqualTo(copy.zones[0].id));
        Assert.That(copy.pawns[0].vitals.health, Is.EqualTo(63));
    }

    [TestCase("SmallOakTree", "OakWood")]
    [TestCase("MediumOakTree", "OakWood")]
    [TestCase("LargeOakTree", "OakWood")]
    [TestCase("TallSpruceTree", "SpruceWood")]
    [TestCase("BigSpruceTree", "SpruceWood")]
    [TestCase("3TallCactus", "Cactus")]
    public void BuiltInStructureOriginIsItsGroundContactBlock(string assetName, string baseBlock)
    {
        var structure = Resources.Load<StructureDataSO>($"Structures/{assetName}");
        Assert.That(structure, Is.Not.Null);
        var blocks = structure.GetStructure();
        Assert.That(blocks.TryGetValue(Vector3Int.zero, out var block), Is.True);
        Assert.That(block.blockName, Is.EqualTo(baseBlock));
        Assert.That(blocks.Keys, Has.All.Matches<Vector3Int>(cell => cell.y >= 0));
    }

    [TestCase(VoxelWorld.ChunkDimensions.Small)]
    [TestCase(VoxelWorld.ChunkDimensions.Medium)]
    [TestCase(VoxelWorld.ChunkDimensions.Large)]
    public void StructuresCrossNegativeHorizontalAndVerticalChunkBoundariesInEitherLoadOrder(
        VoxelWorld.ChunkDimensions dimensions)
    {
        var worldObject = new GameObject("Structure generation test");
        worldObject.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var structure = ScriptableObject.CreateInstance<StructureDataSO>();
        var group = ScriptableObject.CreateInstance<StructureGroupSO>();
        var biome = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        var previousManager = BlockManager.Instance;
        var template = new VoxelStructure();
        foreach (var direction in new[]
                     { Vector3Int.zero, Vector3Int.left, Vector3Int.right, Vector3Int.forward, Vector3Int.back })
        {
            template.blocks.Add(new VoxelBlockEntry(direction.x, 0, direction.z, "Test"));
            template.blocks.Add(new VoxelBlockEntry(direction.x, 1, direction.z, "Test"));
        }

        var json = new TextAsset(JsonUtility.ToJson(template));
        try
        {
            block.name = block.blockName = "Test";
            var manager = worldObject.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 1);
            structure.structureJson = json;
            structure.blockPalette = new List<BlockData> { block };
            structure.spawnDensity = 2f;
            group.usePatchGeneration = false;
            group.structures = new List<StructureGroupSO.StructureEntry>
                { new StructureGroupSO.StructureEntry { structure = structure } };
            biome.surfaceBlock = block;
            biome.structureGroups = new List<StructureGroupSO> { group };
            biome.baseHeight = biome.baseHeightVariance = biome.terrainAmplitude = biome.terrainAmplitudeVariance = 0;
            var world = worldObject.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", dimensions);
            world.biomes = new[] { biome };
            world.generateCaves = false;
            world.globalAmplitude = 0;
            int size = world.ChunkSize;
            world.globalHeightOffset = size - 2;
            var chunks = (Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks");
            var create =
                typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            var generate = typeof(VoxelWorld).GetMethod("GenerateStructuresForChunk",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var lower = new Vector3Int(-1, 0, 0);
            var upper = new Vector3Int(0, 1, 0);

            Chunk Generate(Vector3Int coord)
            {
                create.Invoke(world, new object[] { coord });
                generate.Invoke(world, new object[] { coord });
                return chunks[coord];
            }

            byte[] upperFirst = Generate(upper).GetSaveData().blocks;
            Assert.That(world.GetBlock(new Vector3(0, size, 0)), Is.SameAs(block));
            byte[] lowerSecond = Generate(lower).GetSaveData().blocks;
            Assert.That(world.GetBlock(new Vector3(-1, size - 1, 0)), Is.SameAs(block));
            chunks.Clear();
            ((System.Collections.IDictionary)GetField(world, "structureTiles")).Clear();
            ((Queue<Vector2Int>)GetField(world, "structureTileOrder")).Clear();
            CollectionAssert.AreEqual(lowerSecond, Generate(lower).GetSaveData().blocks);
            CollectionAssert.AreEqual(upperFirst, Generate(upper).GetSaveData().blocks);

            var plantCell = new Vector3Int(-2, size - 1, 2);
            byte[] beforeGrowth = chunks[lower].GetSaveData().blocks;
            Assert.That(world.TryGrowStructure(plantCell, structure), Is.False);
            CollectionAssert.AreEqual(beforeGrowth, chunks[lower].GetSaveData().blocks);
            create.Invoke(world, new object[] { new Vector3Int(-1, 1, 0) });
            Assert.That(world.TryGrowStructure(plantCell, structure), Is.True);
            Assert.That(world.GetBlock(plantCell + Vector3Int.up), Is.SameAs(block));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(worldObject);
            Object.DestroyImmediate(biome);
            Object.DestroyImmediate(group);
            Object.DestroyImmediate(structure);
            Object.DestroyImmediate(block);
            Object.DestroyImmediate(json);
        }
    }

    [TestCase(VoxelWorld.ChunkDimensions.Small)]
    [TestCase(VoxelWorld.ChunkDimensions.Medium)]
    [TestCase(VoxelWorld.ChunkDimensions.Large)]
    public void WorldSaveCapturesChangedBlocksAndLiquids(VoxelWorld.ChunkDimensions dimensions)
    {
        var worldObject = new GameObject("Save test world");
        worldObject.SetActive(false);
        BlockManager previousManager = BlockManager.Instance;
        var block = ScriptableObject.CreateInstance<BlockData>();
        string path = null;
        try
        {
            var manager = worldObject.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            block.name = "SaveTestBlock";
            SetField(manager, "idToBlock", new[] { null, null, null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 3);
            var world = worldObject.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", dimensions);
            world.saveFileName = "world-test-" + System.Guid.NewGuid().ToString("N");
            path = Path.Combine(Application.persistentDataPath, world.saveFileName +
                                                                (dimensions == VoxelWorld.ChunkDimensions.Medium
                                                                    ? ".save"
                                                                    : $".chunk{(int)dimensions}.save"));
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            SetField(world, "seedOffset", 123);
            SetField(world, "warpNoiseOffset", 12f);
            world.biomeOffset = 34f;
            var state = chunk.GetSaveData();
            state.blocks[7] = 3;
            state.blockOrigins[7] = (byte)BlockOrigin.PlayerPlaced;
            state.fluidLevels[7] = 27;
            state.waterBodyIDs[7] = 5;
            chunk.LoadSaveData(state);
            Assert.That(world.TrySaveWorld(out string message), Is.True, message);
            typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            var saved =
                ((Dictionary<Vector3Int, Chunk.ChunkSaveData>)GetField(world, "savedChunkData"))[Vector3Int.zero];
            Assert.That(saved.blocks, Has.Length.EqualTo(world.ChunkSize * world.ChunkSize * world.ChunkSize));
            Assert.That(saved.blocks[7], Is.EqualTo(3));
            Assert.That(saved.blockOrigins[7], Is.EqualTo((byte)BlockOrigin.PlayerPlaced));
            Assert.That(saved.fluidLevels[7], Is.EqualTo(27));
            Assert.That(saved.waterBodyIDs[7], Is.EqualTo(5));
        }
        finally
        {
            if (path != null && File.Exists(path)) File.Delete(path);
            if (path != null && File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
            Object.DestroyImmediate(worldObject);
            Object.DestroyImmediate(block);
            BlockManager.Instance = previousManager;
        }
    }

    [Test]
    public void BlockOriginTracksTerrainPlacementRemovalAndChunkRestore()
    {
        var root = new GameObject("Block origin test");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        BlockManager previousManager = BlockManager.Instance;
        try
        {
            block.name = "OriginTest";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, block });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(block.name, 1);
            var world = root.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            var natural = new Vector3Int(1, 1, 1);
            var placed = new Vector3Int(2, 1, 1);
            chunk.SetBlock(natural.x, natural.y, natural.z, block);
            world.ModifyBlock(placed, block);
            Assert.That(world.GetBlockOrigin(natural), Is.EqualTo(BlockOrigin.Natural));
            Assert.That(world.GetBlockOrigin(placed), Is.EqualTo(BlockOrigin.PlayerPlaced));

            var saved = chunk.GetSaveData();
            world.ModifyBlock(placed, null);
            Assert.That(world.GetBlockOrigin(placed), Is.EqualTo(BlockOrigin.Unknown));
            chunk.LoadSaveData(saved);
            Assert.That(world.GetBlockOrigin(placed), Is.EqualTo(BlockOrigin.PlayerPlaced));

            saved.blockOrigins = null;
            chunk.LoadSaveData(saved);
            Assert.That(world.GetBlockOrigin(natural), Is.EqualTo(BlockOrigin.Unknown));
            Assert.That(world.GetBlockOrigin(placed), Is.EqualTo(BlockOrigin.Unknown));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void VersionSevenChunkBlocksHaveUnknownOrigin()
    {
        var root = new GameObject("Legacy origin test");
        root.SetActive(false);
        var world = root.AddComponent<VoxelWorld>();
        string path = Path.Combine(Application.persistentDataPath,
            "origin-test-" + System.Guid.NewGuid().ToString("N"));
        try
        {
            int length = world.ChunkSize * world.ChunkSize * world.ChunkSize;
            var blocks = new byte[length];
            blocks[1] = 1;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(0f);
                writer.Write(0f);
                writer.Write(0);
                writer.Write(ColonySave.FormatMarker);
                writer.Write(7);
                writer.Write(world.ChunkSize);
                writer.Write(JsonUtility.ToJson(new ColonySave()));
                writer.Write(1);
                writer.Write(0);
                writer.Write(0);
                writer.Write(0);
                writer.Write(blocks);
                writer.Write(new byte[length]);
                writer.Write(new byte[length * 2]);
            }

            typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            var saved =
                ((Dictionary<Vector3Int, Chunk.ChunkSaveData>)GetField(world, "savedChunkData"))[Vector3Int.zero];
            Assert.That(saved.blocks[1], Is.EqualTo(1));
            Assert.That(saved.blockOrigins[1], Is.EqualTo((byte)BlockOrigin.Unknown));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void LegacyTerrainSaveLoadsWithoutColonySnapshot()
    {
        var worldObject = new GameObject("Legacy save test");
        worldObject.SetActive(false);
        var world = worldObject.AddComponent<VoxelWorld>();
        SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Medium);
        string path = Path.Combine(Application.persistentDataPath,
            "legacy-test-" + System.Guid.NewGuid().ToString("N"));
        try
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(12f);
                writer.Write(34f);
                writer.Write(123);
                writer.Write(0);
            }

            typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            Assert.That(GetField(world, "pendingColonyRestore"), Is.Null);
            Assert.That(GetField(world, "seedOffset"), Is.EqualTo(123));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Object.DestroyImmediate(worldObject);
        }
    }

    [TestCase(PawnZoneKind.Avoid)]
    [TestCase(PawnZoneKind.Forbidden)]
    public void PathDetoursAroundRestrictedColumn(PawnZoneKind kind)
    {
        var worldObject = new GameObject("Path test world");
        worldObject.SetActive(false);
        var floor = ScriptableObject.CreateInstance<BlockData>();
        BlockManager previousManager = BlockManager.Instance;
        try
        {
            var manager = worldObject.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, floor });
            var world = worldObject.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            Chunk chunk = world.GetChunkByCoord(0, 0, 0);
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(floor.name, 1);
            for (int x = 0; x < chunk.Size; x++)
            for (int z = 0; z < chunk.Size; z++)
                chunk.SetBlock(x, 0, z, floor);

            var start = new Vector3Int(1, 1, 2);
            var restricted = new Vector3Int(2, 1, 2);
            var target = new Vector3Int(3, 1, 2);
            pawn.AddZone(new PawnZone(kind, restricted, restricted));

            var path = VoxelPathHelper.FindPath(world, start, target, checkPawns: false, pawn: pawn);

            Assert.That(path, Has.Count.EqualTo(4));
            Assert.That(path.Contains(restricted), Is.False);
            Assert.That(path[path.Count - 1], Is.EqualTo(target));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(worldObject);
            Object.DestroyImmediate(floor);
        }
    }

    [TestCase(2, 33)]
    [TestCase(3, 123)]
    public void ChunkLoadingUsesASphere(int radius, int expectedChunkCount)
    {
        var worldObject = new GameObject("Cubic chunk range test");
        worldObject.SetActive(false);
        try
        {
            var world = worldObject.AddComponent<VoxelWorld>();
            world.viewDistance = radius;
            world.verticalViewDistance = radius;
            world.extraPawnHeightAbove = 0;
            typeof(VoxelWorld).GetMethod("EnsureLoadChunkOffsets", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, null);

            var offsets = (List<Vector3Int>)GetField(world, "loadChunkOffsets");
            Assert.That(offsets, Has.Count.EqualTo(expectedChunkCount));
            foreach (Vector3Int offset in offsets)
                Assert.That(offset.sqrMagnitude, Is.LessThanOrEqualTo(radius * radius));

            var center = new Vector3Int(-2, 8, 3);
            ((HashSet<Vector3Int>)GetField(world, "lastPawnChunkCoords")).Add(center);
            var isInRange =
                typeof(VoxelWorld).GetMethod("IsChunkInLoadRange", BindingFlags.Instance | BindingFlags.NonPublic);
            foreach (Vector3Int direction in new[]
                     {
                         Vector3Int.left, Vector3Int.right, Vector3Int.down, Vector3Int.up, Vector3Int.back,
                         Vector3Int.forward
                     })
            {
                Assert.That(isInRange.Invoke(world, new object[] { center + direction * radius }), Is.True);
                Assert.That(isInRange.Invoke(world, new object[] { center + direction * (radius + 1) }), Is.False);
            }

            Assert.That(isInRange.Invoke(world, new object[] { center + new Vector3Int(radius, 1, 0) }), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(worldObject);
        }
    }

    [TestCase(0f, 8f)]
    [TestCase(200f, 12f)]
    [TestCase(800f, 0f)]
    [TestCase(1200f, 8f)]
    public void DayNightHourFollowsSimulationTime(float simulationSeconds, float expectedHour)
    {
        var type = typeof(VoxelWorld).Assembly.GetType("WorldDayNight", true);
        var cycle = System.Activator.CreateInstance(type, true);
        var getHour = type.GetMethod("GetHour", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That((float)getHour.Invoke(cycle, new object[] { simulationSeconds }),
            Is.EqualTo(expectedHour).Within(0.001f));
    }

    [TestCase(1f, 0f)]
    [TestCase(0f, 1f)]
    public void ChunkFogEasesBetweenTargets(float from, float to)
    {
        var type = typeof(VoxelWorld).Assembly.GetType("ChunkFogTransition", true);
        var constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(float), typeof(float), typeof(float), typeof(float) }, null);
        var transition = constructor.Invoke(new object[] { 10f, 2f, from, to });
        var opacity = type.GetMethod("OpacityAt", BindingFlags.Instance | BindingFlags.NonPublic);
        float At(float time) => (float)opacity.Invoke(transition, new object[] { time });
        Assert.That(At(10f), Is.EqualTo(from));
        Assert.That(At(10.5f), Is.EqualTo(Mathf.Lerp(from, to, 0.15625f)).Within(0.001f));
        Assert.That(At(11f), Is.EqualTo(0.5f).Within(0.001f));
        Assert.That(At(12f), Is.EqualTo(to));
    }

    [TestCase(3, 1, 31)]
    [TestCase(2, 0, 13)]
    [TestCase(0, 2, 5)]
    public void ChunkLoadingUsesSeparateHorizontalAndVerticalRadii(int horizontal, int vertical, int count)
    {
        var worldObject = new GameObject("Ellipsoid chunk range test");
        worldObject.SetActive(false);
        try
        {
            var world = worldObject.AddComponent<VoxelWorld>();
            world.viewDistance = horizontal;
            world.verticalViewDistance = vertical;
            world.extraPawnHeightAbove = 0;
            var rebuild = typeof(VoxelWorld).GetMethod("EnsureLoadChunkOffsets",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(rebuild.Invoke(world, null), Is.True);
            var offsets = (List<Vector3Int>)GetField(world, "loadChunkOffsets");
            Assert.That(offsets, Has.Count.EqualTo(count));
            Assert.That(offsets.Contains(new Vector3Int(horizontal, 0, 0)), Is.True);
            Assert.That(offsets.Contains(new Vector3Int(0, vertical, 0)), Is.True);
            Assert.That(offsets.Contains(new Vector3Int(0, vertical + 1, 0)), Is.False);
            Assert.That(rebuild.Invoke(world, null), Is.False);
            world.verticalViewDistance++;
            Assert.That(rebuild.Invoke(world, null), Is.True);
        }
        finally
        {
            Object.DestroyImmediate(worldObject);
        }
    }

    [TestCase(0)]
    [TestCase(2)]
    public void ExtraPawnHeightExtendsOnlyTheUpperChunkRange(int vertical)
    {
        var worldObject = new GameObject("Asymmetric chunk range test");
        worldObject.SetActive(false);
        try
        {
            var world = worldObject.AddComponent<VoxelWorld>();
            world.viewDistance = 3;
            world.verticalViewDistance = vertical;
            world.extraPawnHeightAbove = 0;
            var rebuild = typeof(VoxelWorld).GetMethod("EnsureLoadChunkOffsets",
                BindingFlags.Instance | BindingFlags.NonPublic);
            rebuild.Invoke(world, null);
            var offsets = (List<Vector3Int>)GetField(world, "loadChunkOffsets");
            var originalLowerOffsets = offsets.FindAll(offset => offset.y <= 0);

            var center = new Vector3Int(-2, 8, 3);
            ((HashSet<Vector3Int>)GetField(world, "lastPawnChunkCoords")).Add(center);
            var isInRange =
                typeof(VoxelWorld).GetMethod("IsChunkInLoadRange", BindingFlags.Instance | BindingFlags.NonPublic);

            void AssertRange(Vector3Int offset, bool expected)
            {
                Assert.That(offsets.Contains(offset), Is.EqualTo(expected), $"Queued offset {offset}");
                Assert.That(isInRange.Invoke(world, new object[] { center + offset }), Is.EqualTo(expected),
                    $"Load check for {offset}");
            }

            var newlyReachable = Vector3Int.up * (vertical + 1);
            AssertRange(newlyReachable, false);
            world.extraPawnHeightAbove = 4;
            Assert.That(rebuild.Invoke(world, null), Is.True);
            Assert.That(offsets.FindAll(offset => offset.y <= 0), Is.EquivalentTo(originalLowerOffsets));
            AssertRange(newlyReachable, true);
            AssertRange(Vector3Int.up * (vertical + 4), true);
            AssertRange(Vector3Int.up * (vertical + 5), false);
            AssertRange(Vector3Int.down * vertical, true);
            AssertRange(Vector3Int.down * (vertical + 1), false);
        }
        finally
        {
            Object.DestroyImmediate(worldObject);
        }
    }

    [TestCase(VoxelWorld.ChunkDimensions.Small)]
    [TestCase(VoxelWorld.ChunkDimensions.Medium)]
    [TestCase(VoxelWorld.ChunkDimensions.Large)]
    public void CubicChunksUseTheConfiguredDimensions(VoxelWorld.ChunkDimensions dimensions)
    {
        var worldObject = new GameObject("Cubic chunk dimensions test");
        worldObject.SetActive(false);
        try
        {
            var world = worldObject.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", dimensions);
            int size = (int)dimensions;
            var coord = new Vector3Int(-2, 2, 3);
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { coord });
            Chunk chunk = world.GetChunkByCoord(coord.x, coord.y, coord.z);
            Assert.That(chunk.transform.position, Is.EqualTo((Vector3)(coord * size)));
            Assert.That(chunk.transform.lossyScale, Is.EqualTo(Vector3.one));
            Assert.That(chunk.GetSaveData().blocks, Has.Length.EqualTo(size * size * size));
            chunk.SetFluidLevel(size - 1, size - 1, size - 1, 123);
            Assert.That(chunk.GetSaveData().fluidLevels[size * size * size - 1], Is.EqualTo(123));
            Assert.That(world.IsBlockPositionLoaded(coord * size + Vector3Int.one * (size - 1)), Is.True);
            Assert.That(world.IsBlockPositionLoaded(coord * size + Vector3Int.right * size), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(worldObject);
        }
    }

    [TestCase(220)]
    [TestCase(20)]
    public void SavedPlayerRestoresWithoutWaitingForSurfaceChunks(int savedHeight)
    {
        var worldObject = new GameObject("Saved player spawn test");
        worldObject.SetActive(false);
        var playerObject = new GameObject("Saved player");
        try
        {
            var world = worldObject.AddComponent<VoxelWorld>();
            world.player = playerObject.transform;
            var position = new Vector3(0, savedHeight, 0);
            SetField(world, "pendingColonyRestore", new ColonySave
            {
                hasPlayer = true,
                player = new ColonySave.PlayerState { position = position }
            });
            SetField(world, "spawnPending", true);
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { new Vector3Int(0, savedHeight / world.ChunkSize, 0) });

            var finishSpawn =
                typeof(VoxelWorld).GetMethod("TryFinishPlayerSpawn", BindingFlags.Instance | BindingFlags.NonPublic);
            finishSpawn.Invoke(world, null);
            Assert.That(world.IsPlayerSpawnPending, Is.True, "Unmeshed terrain must not release the player.");

            var spawnChunk = world.GetChunkByCoord(0, savedHeight / world.ChunkSize, 0);
            typeof(Chunk).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(spawnChunk, null);
            spawnChunk.RegenerateMesh();
            Assert.That(spawnChunk.GetComponent<MeshFilter>().sharedMesh, Is.Null, "Air should not allocate a mesh.");
            Assert.That(spawnChunk.transform.childCount, Is.Zero, "Air should not create render layers.");
            typeof(VoxelWorld).GetMethod("RebuildTileLighting", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, null);
            finishSpawn.Invoke(world, null);

            Assert.That(world.IsPlayerSpawnPending, Is.False);
            Assert.That(playerObject.transform.position, Is.EqualTo(position));
            Assert.That(GetField(world, "pendingColonyRestore"), Is.Null);
        }
        finally
        {
            Object.DestroyImmediate(playerObject);
            Object.DestroyImmediate(worldObject);
        }
    }

    [TestCase(VoxelWorld.ChunkDimensions.Small, false)]
    [TestCase(VoxelWorld.ChunkDimensions.Small, true)]
    [TestCase(VoxelWorld.ChunkDimensions.Medium, false)]
    [TestCase(VoxelWorld.ChunkDimensions.Medium, true)]
    [TestCase(VoxelWorld.ChunkDimensions.Large, false)]
    [TestCase(VoxelWorld.ChunkDimensions.Large, true)]
    public void SavedColonistRestoresAfterItsContainingChunkIsReady(
        VoxelWorld.ChunkDimensions dimensions, bool negativeX)
    {
        var root = new GameObject("Saved colonist spawn test");
        root.SetActive(false);
        var playerObject = new GameObject("Saved colony player");
        var profile = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousSpawner = PawnSpawner.Instance;
        VoxelWorld world = null;
        try
        {
            world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", dimensions);
            world.player = playerObject.transform;
            var spawner = root.AddComponent<PawnSpawner>();
            PawnSpawner.Instance = spawner;
            spawner.pawnPrefab = pawnObject;
            pawn.data = profile;
            SetField(pawn, "<World>k__BackingField", world);
            int size = world.ChunkSize;
            var grid = new Vector3Int((negativeX ? -1 : 1) * (2 * size + 1), 95, -3 * size - 1);
            SetField(pawn, "<LogicalGridPos>k__BackingField", grid);
            pawn.transform.position = pawn.GetVisualPosition(grid);
            var position = new Vector3(0.5f, 105.5f, 0.5f);
            var snapshot = new ColonySave
            {
                hasPlayer = true,
                player = new ColonySave.PlayerState { position = position, inventory = new ColonySave.Item[0] }
            };
            snapshot.pawns.Add(pawn.CaptureState(new Dictionary<PawnZone, int>(),
                new Dictionary<ColonyWorkOrder, int>()));
            snapshot = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(snapshot));
            snapshot.Validate();
            SetField(world, "pendingColonyRestore", snapshot);
            SetField(world, "spawnPending", true);

            var createChunk =
                typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            var finishSpawn =
                typeof(VoxelWorld).GetMethod("TryFinishPlayerSpawn", BindingFlags.Instance | BindingFlags.NonPublic);
            var chunkAwake = typeof(Chunk).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic);
            createChunk.Invoke(world, new object[] { new Vector3Int(0, 105 / size, 0) });
            var playerChunk = world.GetChunkByCoord(0, 105 / size, 0);
            chunkAwake.Invoke(playerChunk, null);
            playerChunk.RegenerateMesh();
            finishSpawn.Invoke(world, null);
            Assert.That(world.IsPlayerSpawnPending, Is.True, "The player must wait for the colonist's terrain.");

            var coord = new Vector3Int(negativeX ? -3 : 2, 95 / size, -4);
            createChunk.Invoke(world, new object[] { coord });
            var pawnChunk = world.GetChunkByCoord(coord.x, coord.y, coord.z);
            finishSpawn.Invoke(world, null);
            Assert.That(world.IsPlayerSpawnPending, Is.True, "Unmeshed colonist terrain must keep loading pending.");
            chunkAwake.Invoke(pawnChunk, null);
            pawnChunk.RegenerateMesh();
            var queued = (HashSet<Vector3Int>)GetField(world, "chunksMeshQueued");
            queued.Add(coord);
            finishSpawn.Invoke(world, null);
            Assert.That(world.IsPlayerSpawnPending, Is.True, "A queued colonist mesh must finish before restoration.");
            queued.Remove(coord);
            typeof(VoxelWorld).GetMethod("RebuildTileLighting", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, null);
            finishSpawn.Invoke(world, null);

            Assert.That(world.IsPlayerSpawnPending, Is.False);
            Assert.That(GetField(world, "pendingColonyRestore"), Is.Null);
            Assert.That(playerObject.transform.position, Is.EqualTo(position));
            var restored = new List<Pawn>();
            foreach (var candidate in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
                if (candidate != pawn && candidate.World == world)
                    restored.Add(candidate);
            Assert.That(restored, Has.Count.EqualTo(1));
            Assert.That(restored[0].LogicalGridPos, Is.EqualTo(grid));
            Assert.That(restored[0].transform.position, Is.EqualTo(snapshot.pawns[0].position));
            Assert.That(restored[0].DisplayName, Is.EqualTo(snapshot.pawns[0].displayName));
            Assert.That(restored[0].JobTracker, Is.Not.Null);
        }
        finally
        {
            foreach (var candidate in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
                if (candidate != pawn && world != null && candidate.World == world)
                    Object.DestroyImmediate(candidate.gameObject);
            PawnSpawner.Instance = previousSpawner;
            Object.DestroyImmediate(playerObject);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(profile);
        }
    }

    [Test]
    public void HuntingAssignmentsAndZonesRestoreWithPawnReferences()
    {
        var root = new GameObject("Hunting save world");
        root.SetActive(false);
        var preyObject = new GameObject("Prey to save");
        var prefab = new GameObject("Restored pawn prefab");
        var profile = ScriptableObject.CreateInstance<PawnDataSO>();
        PawnSpawner previousSpawner = PawnSpawner.Instance;
        Pawn prey = null;
        VoxelWorld world = null;
        try
        {
            world = root.AddComponent<VoxelWorld>();
            var spawner = root.AddComponent<PawnSpawner>();
            PawnSpawner.Instance = spawner;
            prefab.AddComponent<Pawn>().data = profile;
            spawner.pawnPrefab = prefab;
            SetField(pawn, "<World>k__BackingField", world);
            if (pawn.stats == null) SetField(pawn, "<stats>k__BackingField", pawnObject.AddComponent<PlayerStats>());
            for (int i = 0; i < pawn.inventory.Length; i++)
                if (pawn.inventory[i] == null)
                    pawn.inventory[i] = new InventorySlot();
            pawn.data = profile;
            prey = preyObject.AddComponent<Pawn>();
            if (prey.stats == null) SetField(prey, "<stats>k__BackingField", preyObject.AddComponent<PlayerStats>());
            SetField(prey, "<World>k__BackingField", world);
            SetField(prey, "<JobTracker>k__BackingField", new PawnJobTracker(prey));
            prey.data = profile;
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(prey, new object[] { PreySex.Female, PreySpecies.WhiteTailedDeer });
            prey.transform.position = new Vector3(3.5f, 1.5f, 2.5f);
            prey.SetManualHunter(pawn);
            var zone = new PawnZone(PawnZoneKind.Hunting, new Vector3Int(3, 0, 2), new Vector3Int(4, 0, 2));
            pawn.AddZone(zone);
            var enable = typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic);
            enable.Invoke(pawn, null);
            enable.Invoke(prey, null);
            var snapshot = ColonySave.Capture(world, null);
            snapshot = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(snapshot));
            snapshot.Validate();
            snapshot.Restore(world, null);
            Pawn restoredHunter = null, restoredPrey = null;
            foreach (var candidate in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
            {
                if (candidate == pawn || candidate == prey || candidate.World != world) continue;
                if (candidate.IsControllable) restoredHunter = candidate;
                else restoredPrey = candidate;
            }

            Assert.That(restoredHunter, Is.Not.Null);
            Assert.That(restoredPrey, Is.Not.Null);
            Assert.That(restoredPrey.ManualHunter, Is.EqualTo(restoredHunter));
            Assert.That(restoredHunter.Zones, Has.Count.EqualTo(1));
            Assert.That(restoredHunter.Zones[0].kind, Is.EqualTo(PawnZoneKind.Hunting));
            restoredPrey.SetManualHunter(null);
            Assert.That(restoredPrey.IsMarkedForHunting, Is.True,
                "Restored zones mark prey without a manual assignment.");
        }
        finally
        {
            var disable = typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic);
            if (pawn != null) disable.Invoke(pawn, null);
            if (prey != null)
            {
                disable.Invoke(prey, null);
                prey.JobTracker?.Dispose();
            }

            foreach (var candidate in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
                if (candidate != pawn && candidate != prey && world != null && candidate.World == world)
                {
                    candidate.JobTracker?.Dispose();
                    Object.DestroyImmediate(candidate.gameObject);
                }

            PawnSpawner.Instance = previousSpawner;
            Object.DestroyImmediate(preyObject);
            Object.DestroyImmediate(prefab);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(profile);
        }
    }

    [Test]
    public void HuntingZonesMarkOnlyPreyInsideAndManualMarksAreIndependent()
    {
        var root = new GameObject("Hunting zone world");
        root.SetActive(false);
        var preyObject = new GameObject("Prey");
        try
        {
            var world = root.AddComponent<VoxelWorld>();
            var prey = preyObject.AddComponent<Pawn>();
            SetField(prey, "<World>k__BackingField", world);
            SetField(pawn, "<World>k__BackingField", world);
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(prey, new object[] { PreySex.Male, PreySpecies.WhiteTailedDeer });
            var zone = new PawnZone(PawnZoneKind.Hunting, new Vector3Int(0, 0, 0), new Vector3Int(2, 0, 2));
            typeof(VoxelWorld).GetMethod("RegisterHuntingZone", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { zone });
            prey.transform.position = new Vector3(1.5f, 20, 1.5f);
            Assert.That(prey.IsMarkedForHunting, Is.True, "Zone marks must not require assigned hunters.");
            pawn.AddZone(zone);
            var canHunt = typeof(Pawn).GetMethod("CanBeHuntedBy", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(canHunt.Invoke(prey, new object[] { pawn, false }), Is.True);
            prey.transform.position = new Vector3(3.1f, 20, 1.5f);
            Assert.That(prey.IsMarkedForHunting, Is.False);
            Assert.That(canHunt.Invoke(prey, new object[] { pawn, false }), Is.False);
            Assert.That(prey.SetManualHunter(pawn), Is.True);
            Assert.That(prey.IsMarkedForHunting, Is.True);
            Assert.That(canHunt.Invoke(prey, new object[] { pawn, true }), Is.True);
            Assert.That(prey.SetManualHunter(null), Is.True);
            Assert.That(prey.IsMarkedForHunting, Is.False);
            prey.transform.position = new Vector3(1.5f, 20, 1.5f);
            zone.Delete();
            Assert.That(prey.IsMarkedForHunting, Is.False);
        }
        finally
        {
            Object.DestroyImmediate(preyObject);
            Object.DestroyImmediate(root);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HuntingTracksTheAssignedPreyAndPreservesAttackProgress(bool movingTarget)
    {
        var root = new GameObject("Hunting world");
        root.SetActive(false);
        var preyObject = new GameObject("Prey");
        var floor = ScriptableObject.CreateInstance<BlockData>();
        var profile = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        Pawn prey = null;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, floor });
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunk = root.AddComponent<Chunk>();
            typeof(Chunk).GetMethod("InitializeStorage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(chunk, new object[] { 8 });
            var blocks = (byte[])GetField(chunk, "blocks");
            for (int x = 1; x <= 7; x++) blocks[x + 8 * 2] = 1;
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            SetField(pawn, "<World>k__BackingField", world);
            pawn.data = profile;
            SetField(pawn, "<LogicalGridPos>k__BackingField", new Vector3Int(1, 1, 2));
            pawn.transform.position = new Vector3(1.5f, 1.5f, 2.5f);
            prey = preyObject.AddComponent<Pawn>();
            if (prey.stats == null) SetField(prey, "<stats>k__BackingField", preyObject.AddComponent<PlayerStats>());
            SetField(prey, "<JobTracker>k__BackingField", new PawnJobTracker(prey));
            SetField(prey, "<World>k__BackingField", world);
            SetField(prey, "<LogicalGridPos>k__BackingField", new Vector3Int(3, 1, 2));
            prey.transform.position = new Vector3(3.5f, 1.5f, 2.5f);
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(prey, new object[] { PreySex.Female, PreySpecies.WhiteTailedDeer });
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(prey, null);
            if (movingTarget)
            {
                Assert.That(prey.SetManualHunter(pawn), Is.True);
                for (int step = 0; step < 4; step++)
                {
                    int preyX = 4 + step;
                    SetField(prey, "<LogicalGridPos>k__BackingField", new Vector3Int(preyX, 1, 2));
                    SetField(prey, "<IsMoving>k__BackingField", true);
                    prey.transform.position = new Vector3(preyX + 0.25f, 1.5f, 2.5f);
                    tracker.ExecuteTracker(0.1f);
                    var expectedStep = new Vector3Int(2 + step, 1, 2);
                    Assert.That(pawn.LogicalGridPos, Is.EqualTo(expectedStep),
                        "The hunter must continue taking steps as its route is refreshed.");
                    Assert.That(pawn.IsMoving, Is.True);
                    tracker.ExecuteTracker(0.05f);
                    SetField(pawn, "<IsMoving>k__BackingField", false);
                    pawn.transform.position = new Vector3(expectedStep.x + 0.5f, 1.5f, 2.5f);
                }

                return;
            }

            var zone = new PawnZone(PawnZoneKind.Hunting, new Vector3Int(3, 0, 2), new Vector3Int(3, 0, 2));
            typeof(VoxelWorld).GetMethod("RegisterHuntingZone", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { zone });
            pawn.AddZone(zone);
            var zoneJob = new Job(JobDef.Hunt);
            SetField(zoneJob, "HuntTarget", prey);
            var zoneDriver = (JobDriver)System.Activator.CreateInstance(typeof(Job).Assembly.GetType("JobDriver_Hunt"));
            zoneDriver.Bind(pawn, zoneJob);
            zoneDriver.Execute(0.1f);
            Assert.That(pawn.LogicalGridPos, Is.EqualTo(new Vector3Int(2, 1, 2)), "The hunter approaches its prey.");
            Assert.That(pawn.IsMoving, Is.True);
            SetField(pawn, "<IsMoving>k__BackingField", false);
            pawn.transform.position = new Vector3(2.5f, 1.5f, 2.5f);
            zoneDriver.Execute(0.5f);
            prey.transform.position = new Vector3(4.5f, 1.5f, 2.5f);
            zoneDriver.Execute(1f);
            Assert.That(zoneDriver.IsFinished, Is.True);
            Assert.That(prey.stats.dead, Is.False, "Leaving the zone cancels the attack immediately.");
            prey.transform.position = new Vector3(3.5f, 1.5f, 2.5f);
            zone.Delete();
            Assert.That(prey.SetManualHunter(pawn), Is.True);
            tracker.ExecuteTracker(0.4f);
            var state = tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>());
            state = JsonUtility.FromJson<ColonySave.TrackerState>(JsonUtility.ToJson(state));
            Assert.That(state.active.kind, Is.EqualTo(JobDef.Hunt));
            Assert.That(state.active.huntTarget, Is.EqualTo(prey.GetInstanceID()));
            Assert.That(state.progress, Is.EqualTo(0.4f).Within(0.001f));
            var savedPrey = prey.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>());
            Assert.That(savedPrey.manualHunter, Is.EqualTo(pawn.GetInstanceID()));
            prey.SetManualHunter(null);
            tracker.ExecuteTracker(0.5f);
            Assert.That(prey.stats.dead, Is.False, "Cancelling the manual mark stops the attack.");
            prey.SetManualHunter(pawn);
            tracker.RestoreState(state, new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>(),
                new Dictionary<int, Pawn> { { prey.GetInstanceID(), prey } });
            tracker.ExecuteTracker(0.5f);
            Assert.That(prey.stats.dead, Is.False);
            tracker.ExecuteTracker(0.2f);
            Assert.That(prey.stats.CurrentHealth, Is.EqualTo(20));
            Assert.That(prey.stats.dead, Is.False, "The first punch must not instantly kill full-health prey.");
            Assert.That(tracker.CaptureState(new Dictionary<ColonyWorkOrder, int>()).finished, Is.False);
        }
        finally
        {
            if (prey != null)
            {
                typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(prey, null);
                prey.JobTracker?.Dispose();
            }

            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(preyObject);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(floor);
            Object.DestroyImmediate(profile);
        }
    }

    [TestCase(PreySpecies.WhiteTailedDeer)]
    [TestCase(PreySpecies.BighornSheep)]
    [TestCase(PreySpecies.Jackrabbit)]
    public void StreamedWildPreyNeedsAnAllowedBiomeAndSpawnsOnlyOnceAcrossLoads(PreySpecies species)
    {
        var root = new GameObject("Wildlife streaming test");
        root.SetActive(false);
        var prefab = new GameObject("Wildlife prefab");
        var allowed = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        var excluded = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        var ground = ScriptableObject.CreateInstance<BlockData>();
        var profile = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        var previousSpawner = PawnSpawner.Instance;
        VoxelWorld world = null;
        Pawn spawned = null;
        string path = null;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, ground });
            ground.name = "WildlifeTestGround";
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(ground.name, 1);
            world = root.AddComponent<VoxelWorld>();
            world.saveFileName = "wildlife-test-" + System.Guid.NewGuid().ToString("N");
            path = Path.Combine(Application.persistentDataPath, world.saveFileName + ".chunk8.save");
            allowed.baseHeight = excluded.baseHeight = 7;
            allowed.preySpecies = species;
            allowed.baseHeightVariance = excluded.baseHeightVariance = 0;
            allowed.terrainAmplitude = excluded.terrainAmplitude = 0;
            allowed.terrainAmplitudeVariance = excluded.terrainAmplitudeVariance = 0;
            world.globalHeightOffset = 0;
            world.globalAmplitude = 0;
            world.biomes = new[] { excluded };
            prefab.AddComponent<Pawn>().data = profile;
            var spawner = root.AddComponent<PawnSpawner>();
            PawnSpawner.Instance = spawner;
            spawner.pawnPrefab = prefab;
            spawner.preySpawnBiomes = new[] { allowed };
            spawner.preySpawnChance = 1f;

            var createChunk =
                typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            var spawnPrey =
                typeof(VoxelWorld).GetMethod("TrySpawnPreyInChunk", BindingFlags.Instance | BindingFlags.NonPublic);
            Vector3Int floorChunk = new Vector3Int(-2, 0, 3);
            Vector3Int airChunk = floorChunk + Vector3Int.up;
            createChunk.Invoke(world, new object[] { floorChunk });
            createChunk.Invoke(world, new object[] { airChunk });
            var floor = world.GetChunkByCoord(floorChunk.x, floorChunk.y, floorChunk.z);
            var air = world.GetChunkByCoord(airChunk.x, airChunk.y, airChunk.z);
            var blocks = (byte[])GetField(floor, "blocks");
            for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
                blocks[x + z * 8 + 7 * 64] = 1;
            SetField(floor, "<MeshRevision>k__BackingField", 1);
            SetField(air, "<MeshRevision>k__BackingField", 1);

            spawnPrey.Invoke(world, new object[] { airChunk, spawner });
            var columns = (HashSet<Vector2Int>)GetField(world, "preySpawnColumns");
            Assert.That(columns, Is.Empty, "A loaded surface in an excluded biome must not spawn prey.");
            world.biomes[0] = allowed;
            SetField(air, "<MeshRevision>k__BackingField", 0);
            spawnPrey.Invoke(world, new object[] { floorChunk, spawner });
            Assert.That(columns, Is.Empty, "The chunk containing the spawn cell must be meshed.");
            SetField(air, "<MeshRevision>k__BackingField", 1);
            spawnPrey.Invoke(world, new object[] { airChunk, spawner });
            spawnPrey.Invoke(world, new object[] { floorChunk, spawner });
            Assert.That(columns, Is.EquivalentTo(new[] { new Vector2Int(-2, 3) }));
            var pawns = System.Array.FindAll(Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None),
                candidate => candidate.World == world);
            Assert.That(pawns, Has.Length.EqualTo(1));
            spawned = pawns[0];
            // Edit Mode does not run the pawn's gameplay lifecycle.
            var onEnable = typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic);
            var onDisable = typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic);
            onEnable.Invoke(spawned, null);
            var snapshot = ColonySave.Capture(world, null);
            Assert.That(snapshot.pawns, Has.Count.EqualTo(1));
            Assert.That(snapshot.pawns[0].preySex, Is.Not.EqualTo(PreySex.None));
            Assert.That(snapshot.pawns[0].preySpecies, Is.EqualTo(species));
            Assert.That(snapshot.pawns[0].grid.y, Is.EqualTo(8));

            Assert.That(world.TrySaveWorld(out string message), Is.True, message);
            onDisable.Invoke(spawned, null);
            spawned.JobTracker.Dispose();
            Object.DestroyImmediate(spawned.gameObject);
            columns.Clear();
            typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            Assert.That(columns, Is.EquivalentTo(new[] { new Vector2Int(-2, 3) }));
            spawnPrey.Invoke(world, new object[] { airChunk, spawner });
            Assert.That(System.Array.Exists(Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None),
                candidate => candidate.World == world), Is.False);
        }
        finally
        {
            if (spawned != null)
                typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(spawned, null);
            foreach (var animal in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
                if (world != null && animal.World == world)
                {
                    animal.JobTracker?.Dispose();
                    Object.DestroyImmediate(animal.gameObject);
                }

            PawnSpawner.Instance = previousSpawner;
            BlockManager.Instance = previousManager;
            if (path != null && File.Exists(path)) File.Delete(path);
            if (path != null && File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
            Object.DestroyImmediate(prefab);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(allowed);
            Object.DestroyImmediate(excluded);
            Object.DestroyImmediate(ground);
            Object.DestroyImmediate(profile);
        }
    }

    [TestCase("Forest", PreySpecies.WhiteTailedDeer, "white-tailed deer", "WhiteTailedDeerMeat")]
    [TestCase("Mountain", PreySpecies.BighornSheep, "bighorn sheep", "BighornSheepMeat")]
    [TestCase("Desert", PreySpecies.Jackrabbit, "jackrabbit", "JackrabbitMeat")]
    public void BiomeSpeciesHaveDistinctNamesAndRegisteredStackableMeat(
        string biomeName, PreySpecies species, string animalName, string itemKey)
    {
        var root = new GameObject("Wildlife items");
        root.SetActive(false);
        var previousManager = BlockManager.Instance;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(manager, null);
            Assert.That(Resources.Load<VoxelBiomeSO>(biomeName).preySpecies, Is.EqualTo(species));

            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(pawn, new object[] { PreySex.Female, species });
            Assert.That(pawn.DisplayName, Is.EqualTo($"Female {animalName}"));
            var meat = (BlockData)typeof(Pawn)
                .GetProperty("WildlifeMeat", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(pawn);
            Assert.That(meat, Is.SameAs(Resources.Load<BlockData>($"Blocks/{itemKey}")));
            Assert.That(meat, Is.Not.Null);
            Assert.That(meat.CanPlace, Is.False);
            var item = ColonySave.Item.Capture(new InventorySlot { block = meat, count = 2 });
            Assert.That(item.Restore().block, Is.SameAs(meat));
            Assert.That(item.Restore().MaxStack, Is.EqualTo(64));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WildPreyIgnoresOrdersAndResumesWanderingAfterSave(bool obstructed)
    {
        var root = new GameObject("Wildlife terrain");
        root.SetActive(false);
        var restoredObject = new GameObject("Restored wildlife");
        var floor = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        var previousManager = BlockManager.Instance;
        var randomState = Random.state;
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, floor });
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunk = root.AddComponent<Chunk>();
            typeof(Chunk).GetMethod("InitializeStorage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(chunk, new object[] { 8 });
            var blocks = (byte[])GetField(chunk, "blocks");
            for (int x = 1; x <= 7; x++) blocks[x + 8 * 2] = 1;
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var start = new Vector3Int(1, 1, 2);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", start);
            if (pawn.stats == null) SetField(pawn, "<stats>k__BackingField", pawnObject.AddComponent<PlayerStats>());
            pawn.data = pawnData;
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(pawn, new object[] { PreySex.Female, PreySpecies.Jackrabbit });
            pawn.transform.position = pawn.GetVisualPosition(start);

            var order = new ColonyWorkOrder(world, JobDef.Mine, null, start + Vector3Int.down, start + Vector3Int.down);
            order.SetWorker(tracker, true);
            tracker.QueueJob(new Job(JobDef.Move, new Vector3Int(15, 1, 2)));
            pawn.AddZone(new PawnZone(PawnZoneKind.Home, start, start));
            pawn.Possess();
            Assert.That(order.IsAssigned(tracker), Is.False);
            Assert.That(pawn.Zones, Is.Empty);
            Assert.That(pawn.IsPossessed, Is.False);
            Assert.That(pawn.CanStoreItem(floor), Is.False);
            Assert.That(pawn.StoreItem(floor, 3), Is.EqualTo(3));
            Assert.That(pawn.inventory, Is.Empty);

            tracker.ExecuteTracker(4f);
            var destination = start + Vector3Int.right;
            Assert.That(pawn.LogicalGridPos, Is.EqualTo(destination));
            Assert.That(pawn.IsMoving, Is.True);

            var snapshot = new ColonySave();
            snapshot.pawns.Add(pawn.CaptureState(new Dictionary<PawnZone, int>(),
                new Dictionary<ColonyWorkOrder, int>()));
            Assert.That(snapshot.pawns[0].jobs.wanderDirection, Is.EqualTo(Vector3Int.right));
            Assert.That(snapshot.pawns[0].jobs.wanderStepsRemaining, Is.InRange(0, 4));
            snapshot.pawns[0].jobs.wanderStepsRemaining = 4; // Restore the longest possible trip.
            snapshot = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(snapshot));
            snapshot.Validate();
            var saved = snapshot.pawns[0];
            Assert.That(saved.jobs.queued, Is.Empty);
            Assert.That(saved.jobs.active.kind, Is.EqualTo(JobDef.Wander));
            var restored = restoredObject.AddComponent<Pawn>();
            if (restored.stats == null)
                SetField(restored, "<stats>k__BackingField", restoredObject.AddComponent<PlayerStats>());
            restored.data = pawnData;
            restored.RestoreState(saved, world);
            restored.JobTracker.RestoreState(saved.jobs, new Dictionary<int, ColonyWorkOrder>(),
                new Dictionary<int, VoxelItemDrop>());
            Assert.That(restored.WildlifeSex, Is.EqualTo(PreySex.Female));
            Assert.That(restored.WildlifeSpecies, Is.EqualTo(PreySpecies.Jackrabbit));
            Assert.That(restored.IsControllable, Is.False);
            Assert.That(restored.IsMoving, Is.True);
            Assert.That(restored.LogicalGridPos, Is.EqualTo(destination));
            Assert.That(restored.inventory, Is.Empty);
            pawnObject.SetActive(false);
            if (obstructed)
            {
                blocks[4 + 8 * (2 + 8)] = 1;
                blocks[4 + 8 * (2 + 16)] = 1;
            }

            int length = obstructed ? 2 : 5;
            for (int step = 2; step <= length; step++)
            {
                SetField(restored, "<IsMoving>k__BackingField", false);
                restored.JobTracker.ExecuteTracker(0.1f);
                Assert.That(restored.IsMoving, Is.True, "The next step starts without a wander pause.");
                Assert.That(restored.LogicalGridPos, Is.EqualTo(start + Vector3Int.right * step));
            }

            SetField(restored, "<IsMoving>k__BackingField", false);
            restored.JobTracker.ExecuteTracker(0.1f);
            Assert.That(restored.IsMoving, Is.False);
            Assert.That(restored.LogicalGridPos, Is.EqualTo(start + Vector3Int.right * length));
        }
        finally
        {
            Random.state = randomState;
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(restoredObject);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(floor);
            Object.DestroyImmediate(pawnData);
        }
    }

    [TestCase(PreySpecies.WhiteTailedDeer, "ready")]
    [TestCase(PreySpecies.BighornSheep, "ready")]
    [TestCase(PreySpecies.Jackrabbit, "ready")]
    [TestCase(PreySpecies.Jackrabbit, "female-hungry")]
    [TestCase(PreySpecies.Jackrabbit, "male-hungry")]
    [TestCase(PreySpecies.Jackrabbit, "female-hurt")]
    [TestCase(PreySpecies.Jackrabbit, "male-hurt")]
    [TestCase(PreySpecies.Jackrabbit, "same-sex")]
    [TestCase(PreySpecies.Jackrabbit, "different-species")]
    [TestCase(PreySpecies.Jackrabbit, "different-world")]
    [TestCase(PreySpecies.Jackrabbit, "distant")]
    [TestCase(PreySpecies.Jackrabbit, "moving")]
    [TestCase(PreySpecies.Jackrabbit, "dead")]
    [TestCase(PreySpecies.Jackrabbit, "disabled")]
    [TestCase(PreySpecies.Jackrabbit, "cooldown")]
    [TestCase(PreySpecies.Jackrabbit, "blocked-birth")]
    [TestCase(PreySpecies.Jackrabbit, "unloaded")]
    [TestCase(PreySpecies.Jackrabbit, "world-loading")]
    [TestCase(PreySpecies.Jackrabbit, "paused")]
    public void WildlifeBreedsOnlyWithEligibleMateAndFreeLoadedBirthCell(PreySpecies species, string condition)
    {
        var root = new GameObject("Wildlife breeding world");
        root.SetActive(false);
        var maleObject = new GameObject("Breeding male");
        var prefab = new GameObject("Breeding prefab");
        var profile = ScriptableObject.CreateInstance<PawnDataSO>();
        var ground = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        var previousSpawner = PawnSpawner.Instance;
        var randomState = Random.state;
        VoxelWorld world = null;
        try
        {
            ground.name = "BreedingGround";
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, ground });
            ((Dictionary<string, byte>)GetField(manager, "nameToId")).Add(ground.name, 1);
            world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            for (int x = 0; x < 8; x++)
            for (int z = 0; z < 8; z++)
                chunk.SetBlock(x, 0, z, ground);
            var spawner = root.AddComponent<PawnSpawner>();
            PawnSpawner.Instance = spawner;
            var template = prefab.AddComponent<Pawn>();
            typeof(Pawn).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(template, null);
            template.data = profile;
            spawner.pawnPrefab = prefab;
            var initialize =
                typeof(Pawn).GetMethod("InitializeWildPrey", BindingFlags.Instance | BindingFlags.NonPublic);
            pawn.data = profile;
            var motherCell = new Vector3Int(3, 1, 3);
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(pawn, new object[] { PreySex.Female, species });
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", motherCell);
            pawn.transform.position = pawn.GetVisualPosition(motherCell);
            var male = maleObject.AddComponent<Pawn>();
            typeof(Pawn).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(male, null);
            male.data = profile;
            var fatherCell = motherCell + Vector3Int.right;
            initialize.Invoke(male, new object[]
            {
                world, fatherCell,
                condition == "same-sex" ? PreySex.Female : PreySex.Male,
                condition == "different-species" ? PreySpecies.WhiteTailedDeer : species
            });
            male.transform.position = male.GetVisualPosition(fatherCell);
            var enable = typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic);
            enable.Invoke(pawn, null);
            enable.Invoke(male, null);
            foreach (var parent in new[] { pawn, male })
            {
                parent.stats.CurrentHealth = 24;
                parent.stats.MaxHealth = 30;
                parent.stats.CurrentHunger = 80;
                parent.stats.MaxHunger = 100;
            }

            if (condition == "female-hungry") pawn.stats.CurrentHunger = 79;
            if (condition == "male-hungry") male.stats.CurrentHunger = 79;
            if (condition == "female-hurt") pawn.stats.CurrentHealth = 23;
            if (condition == "male-hurt") male.stats.CurrentHealth = 23;
            if (condition == "dead") male.stats.dead = true;
            if (condition == "disabled") maleObject.SetActive(false);
            if (condition == "moving") SetField(male, "<IsMoving>k__BackingField", true);
            if (condition == "cooldown") SetField(male, "<BreedingCooldownSeconds>k__BackingField", 5f);
            if (condition == "different-world")
                SetField(male, "<World>k__BackingField", root.AddComponent<VoxelWorld>());
            if (condition == "world-loading") SetField(world, "spawnPending", true);
            if (condition == "distant")
                SetField(male, "<LogicalGridPos>k__BackingField", motherCell + Vector3Int.right * 3);
            if (condition == "blocked-birth")
                foreach (var cell in new[]
                         {
                             motherCell + Vector3Int.forward, motherCell + Vector3Int.back,
                             motherCell + Vector3Int.left
                         })
                {
                    chunk.SetBlock(cell.x, 1, cell.z, ground);
                    chunk.SetBlock(cell.x, 2, cell.z, ground);
                }

            var chunks = (Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks");
            if (condition == "unloaded") chunks.Clear();
            var tick = typeof(PawnSpawner).GetMethod("TickWildlifeBreeding",
                BindingFlags.Instance | BindingFlags.NonPublic);
            tick.Invoke(spawner, new object[] { condition == "paused" ? 0f : 1f });
            var offspring = new List<Pawn>();
            foreach (var candidate in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
                if (candidate != pawn && candidate != male && candidate.World == world)
                    offspring.Add(candidate);
            if (condition != "ready")
            {
                Assert.That(offspring, Is.Empty);
                Assert.That(pawn.stats.CurrentHunger, Is.EqualTo(condition == "female-hungry" ? 79 : 80));
                Assert.That(male.stats.CurrentHunger, Is.EqualTo(condition == "male-hungry" ? 79 : 80));
                return;
            }

            Assert.That(offspring, Has.Count.EqualTo(1));
            var child = offspring[0];
            typeof(Pawn).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(child, null);
            Assert.That(child.WildlifeSpecies, Is.EqualTo(species));
            Assert.That(child.WildlifeSex, Is.EqualTo(PreySex.Male).Or.EqualTo(PreySex.Female));
            Assert.That(child.IsControllable, Is.False);
            Assert.That(child.inventory, Is.Empty);
            Assert.That(child.stats.CurrentHealth, Is.EqualTo(child.stats.MaxHealth));
            Assert.That(child.stats.CurrentHunger, Is.EqualTo(child.stats.MaxHunger));
            Assert.That(child.LogicalGridPos, Is.Not.EqualTo(motherCell).And.Not.EqualTo(fatherCell));
            Assert.That(VoxelPathHelper.IsWalkable(world, child.LogicalGridPos, checkPawns: false), Is.True);
            Assert.That(pawn.stats.CurrentHunger, Is.EqualTo(60));
            Assert.That(male.stats.CurrentHunger, Is.EqualTo(60));
            Assert.That(GetField(pawn, "<BreedingCooldownSeconds>k__BackingField"), Is.EqualTo(120f));
            Assert.That(GetField(male, "<BreedingCooldownSeconds>k__BackingField"), Is.EqualTo(120f));
            Assert.That(GetField(child, "<BreedingCooldownSeconds>k__BackingField"), Is.EqualTo(300f));
            enable.Invoke(child, null);
            tick.Invoke(spawner, new object[] { 0f });
            Assert.That(GetField(child, "<BreedingCooldownSeconds>k__BackingField"), Is.EqualTo(300f));
            chunks.Clear();
            tick.Invoke(spawner, new object[] { 10f });
            Assert.That(GetField(child, "<BreedingCooldownSeconds>k__BackingField"), Is.EqualTo(300f));
            chunks.Add(Vector3Int.zero, chunk);
            tick.Invoke(spawner, new object[] { 10f });
            Assert.That(GetField(child, "<BreedingCooldownSeconds>k__BackingField"), Is.EqualTo(290f));
            pawn.stats.CurrentHunger = male.stats.CurrentHunger = 100;
            tick.Invoke(spawner, new object[] { 1f });
            Assert.That(System.Array.FindAll(Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None),
                    candidate => candidate.World == world), Has.Length.EqualTo(3),
                "Refilling hunger must not bypass cooldowns.");
            var ready = typeof(Pawn).GetProperty("IsReadyToBreed", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(ready.GetValue(child), Is.False, "Offspring cannot breed before maturing.");
            SetField(child, "<BreedingCooldownSeconds>k__BackingField", 0f);
            Assert.That(ready.GetValue(child), Is.True);
            SetField(child, "<BreedingCooldownSeconds>k__BackingField", 289f);
            var snapshot = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(ColonySave.Capture(world, null)));
            snapshot.Validate();
            foreach (var state in snapshot.pawns)
            {
                var restored = spawner.RestorePawn(state, world);
                if (restored.stats == null)
                {
                    typeof(Pawn).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(restored, null);
                    restored.stats.RestoreState(state.vitals);
                }

                Assert.That(GetField(restored, "<BreedingCooldownSeconds>k__BackingField"),
                    Is.EqualTo(state.breedingCooldownSeconds));
                Assert.That(restored.stats.CurrentHunger, Is.EqualTo(state.vitals.hunger));
                Assert.That(restored.WildlifeSex, Is.EqualTo(state.preySex));
                Assert.That(restored.WildlifeSpecies, Is.EqualTo(state.preySpecies));
            }

            Assert.That(snapshot.pawns, Has.Count.EqualTo(3));
        }
        finally
        {
            var disable = typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic);
            disable.Invoke(pawn, null);
            foreach (var candidate in Object.FindObjectsByType<Pawn>(FindObjectsSortMode.None))
                if (candidate != pawn && world != null && candidate.World == world)
                {
                    disable.Invoke(candidate, null);
                    candidate.JobTracker?.Dispose();
                    Object.DestroyImmediate(candidate.gameObject);
                }

            if (maleObject != null)
            {
                var male = maleObject.GetComponent<Pawn>();
                if (male != null)
                {
                    disable.Invoke(male, null);
                    male.JobTracker?.Dispose();
                }
            }

            Random.state = randomState;
            PawnSpawner.Instance = previousSpawner;
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(maleObject);
            Object.DestroyImmediate(prefab);
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(ground);
            Object.DestroyImmediate(profile);
        }
    }

    [TestCase(-1f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    public void ColonySaveRejectsInvalidBreedingCooldown(float seconds)
    {
        var snapshot = new ColonySave();
        var state = pawn.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>());
        state.breedingCooldownSeconds = seconds;
        snapshot.pawns.Add(state);
        Assert.Throws<InvalidDataException>(() => snapshot.Validate());
    }

    [Test]
    public void OlderWildlifeSaveDefaultsToNoBreedingCooldown()
    {
        var state = JsonUtility.FromJson<ColonySave.PawnState>("{\"preySex\":2,\"preySpecies\":3}");
        Assert.That(state.breedingCooldownSeconds, Is.Zero);
    }

    [Test]
    public void InitialPawnSpawnsAboveTheWorldRatherThanAboveOneChunk()
    {
        var worldObject = new GameObject("Pawn spawn height test");
        worldObject.SetActive(false);
        var prefab = new GameObject("Pawn spawn prefab");
        prefab.SetActive(false);
        GameObject spawned = null;
        try
        {
            prefab.AddComponent<Pawn>();
            var spawner = worldObject.AddComponent<PawnSpawner>();
            spawner.pawnPrefab = prefab;
            spawned = spawner.SpawnPawnAt(new Vector3(5, 80, 9)).gameObject;
            Assert.That(spawned.transform.position, Is.EqualTo(new Vector3(5, Chunk.WORLD_HEIGHT - 1, 9)));
        }
        finally
        {
            if (spawned != null) Object.DestroyImmediate(spawned);
            Object.DestroyImmediate(prefab);
            Object.DestroyImmediate(worldObject);
        }
    }

    [Test]
    public void MiningDropSettlesAndCanBeCollectedWithoutLoadingTheBottomOfTheWorld()
    {
        var root = new GameObject("Drop streaming test");
        root.SetActive(false);
        var block = ScriptableObject.CreateInstance<BlockData>();
        var previousManager = BlockManager.Instance;
        var previousClock = SimulationClock.Instance;
        var clockInstance = typeof(SimulationClock).GetProperty(nameof(SimulationClock.Instance));
        try
        {
            var manager = root.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            block.boundsMax = Vector3.one;
            SetField(manager, "idToBlock", new[] { null, block });
            var world = root.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
            var chunk = root.AddComponent<Chunk>();
            typeof(Chunk).GetMethod("InitializeStorage", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(chunk, new object[] { 8 });
            ((byte[])GetField(chunk, "blocks"))[2 + 8 * 2] = 1;
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(new Vector3Int(0, 5, 0), chunk);

            var clock = root.AddComponent<SimulationClock>();
            clockInstance.SetValue(null, clock);
            clock.RestoreState(1f, SimulationClock.Speed.Normal);
            typeof(SimulationClock).GetProperty(nameof(SimulationClock.SimulationDeltaTime)).SetValue(clock, 0.02f);

            var drop = root.AddComponent<VoxelItemDrop>();
            SetField(drop, "world", world);
            SetField(drop, "miner", pawn);
            SetField(drop, "restHeight", 0.25f);
            drop.blockData = block;
            drop.itemCount = 2;
            drop.transform.position = new Vector3(2.5f, 42f, 2.5f);
            pawn.transform.position = new Vector3(2.5f, 41f, 2.5f);
            for (int i = 0; i < pawn.inventory.Length; i++)
                pawn.inventory[i] = new InventorySlot { block = block, count = 64 };
            pawn.inventory[0].count = 63;

            var update = typeof(VoxelItemDrop).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            for (int i = 0; i < 50 && !drop.IsReady; i++) update.Invoke(drop, null);

            Assert.That(drop.IsReady, Is.True);
            Assert.That(drop.transform.position.y, Is.EqualTo(41.25f).Within(0.001f));
            Assert.That(drop.TryCollectMiningDrop(pawn), Is.True);
            Assert.That(pawn.inventory[0].count, Is.EqualTo(64));
            Assert.That(drop.itemCount, Is.EqualTo(1));
        }
        finally
        {
            clockInstance.SetValue(null, previousClock);
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(root);
            Object.DestroyImmediate(block);
        }
    }

    [Test]
    public void PawnRetriesGroundPlacementWhenItsTerrainArrives()
    {
        var worldObject = new GameObject("Delayed spawn terrain test");
        worldObject.SetActive(false);
        var floor = ScriptableObject.CreateInstance<BlockData>();
        var pawnData = ScriptableObject.CreateInstance<PawnDataSO>();
        BlockManager previousManager = BlockManager.Instance;
        try
        {
            var manager = worldObject.AddComponent<BlockManager>();
            BlockManager.Instance = manager;
            SetField(manager, "idToBlock", new[] { null, floor });
            var world = worldObject.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Medium);
            SetField(pawn, "<World>k__BackingField", world);
            pawn.data = pawnData;
            pawn.transform.position = new Vector3(2, Chunk.WORLD_HEIGHT - 1, 3);
            SetField(pawn, "waitingForSpawnGround", true);
            var update = typeof(Pawn).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            update.Invoke(pawn, null);
            Assert.That(GetField(pawn, "waitingForSpawnGround"), Is.True);

            var chunk = worldObject.AddComponent<Chunk>();
            var cells = new byte[16 * 16 * 16];
            cells[2 + (3 << 4) + (4 << 8)] = 1;
            SetField(chunk, "blocks", cells);
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(new Vector3Int(0, 5, 0), chunk);
            update.Invoke(pawn, null);

            Assert.That(GetField(pawn, "waitingForSpawnGround"), Is.False);
            Assert.That(pawn.LogicalGridPos, Is.EqualTo(new Vector3Int(2, 85, 3)));
            Assert.That(pawn.transform.position, Is.EqualTo(pawn.GetVisualPosition(pawn.LogicalGridPos)));
        }
        finally
        {
            BlockManager.Instance = previousManager;
            Object.DestroyImmediate(worldObject);
            Object.DestroyImmediate(floor);
            Object.DestroyImmediate(pawnData);
        }
    }

    private static void SetField(object target, string name, object value)
    {
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
    }

    private static object GetField(object target, string name)
    {
        return target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }

    private class RecordingDriver : JobDriver
    {
        public float Progress { get; private set; }
        public bool HasPath => currentPath != null;

        public void SetPath()
        {
            currentPath = new List<Vector3Int> { Vector3Int.right };
            pathIndex = 1;
        }

        public override void Execute(float simDeltaTime)
        {
            Progress += simDeltaTime;
        }
    }

    public class WildlifeLootTests
    {
        [UnityTest]
        public System.Collections.IEnumerator LethalPunchCollectsSpeciesMeatOrDropsItWhenNoHunterCanStoreIt()
        {
            yield return new EnterPlayMode();
            var root = new GameObject("Wildlife loot test");
            root.SetActive(false);
            var previousManager = BlockManager.Instance;
            var animals = new List<GameObject>();
            var drops = new List<VoxelItemDrop>();
            try
            {
                var manager = root.AddComponent<BlockManager>();
                BlockManager.Instance = manager;
                typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(manager, null);
                var world = root.AddComponent<VoxelWorld>();
                var expected = new Dictionary<PreySpecies, string>
                {
                    { PreySpecies.WhiteTailedDeer, "WhiteTailedDeerMeat" },
                    { PreySpecies.BighornSheep, "BighornSheepMeat" },
                    { PreySpecies.Jackrabbit, "JackrabbitMeat" }
                };
                var initialize =
                    typeof(Pawn).GetMethod("InitializeWildPrey", BindingFlags.Instance | BindingFlags.NonPublic);
                var huntPunch =
                    typeof(Pawn).GetMethod("PunchPreyForHunt", BindingFlags.Instance | BindingFlags.NonPublic);
                var die = typeof(Pawn).GetMethod("Die", BindingFlags.Instance | BindingFlags.NonPublic);
                var hunterObject = new GameObject("Assigned hunter");
                animals.Add(hunterObject);
                var hunter = hunterObject.AddComponent<Pawn>();
                foreach (var pair in expected)
                {
                    var animalObject = new GameObject(pair.Key.ToString());
                    animals.Add(animalObject);
                    var animal = animalObject.AddComponent<Pawn>();
                    initialize.Invoke(animal, new object[] { world, Vector3Int.up, PreySex.Female, pair.Key });
                    var meat = manager.FindByKey(pair.Value);
                    if (pair.Key == PreySpecies.WhiteTailedDeer)
                    {
                        var tick = typeof(PlayerStats).GetMethod("TickVitals",
                            BindingFlags.Instance | BindingFlags.NonPublic);
                        for (int i = 0; i < 3; i++)
                        {
                            tick.Invoke(animal.stats, new object[] { 1f });
                            huntPunch.Invoke(animal, new object[] { hunter });
                            Assert.That(animal.stats.CurrentHealth, Is.EqualTo(20 - i * 10));
                        }
                    }
                    else if (pair.Key == PreySpecies.BighornSheep)
                    {
                        foreach (var slot in hunter.inventory)
                        {
                            slot.block = manager.FindByKey("Stone");
                            slot.count = slot.MaxStack;
                        }

                        animal.stats.RestoreState(
                            new ColonySave.Vitals { health = 10, maxHealth = 30, maxHunger = 100 });
                        huntPunch.Invoke(animal, new object[] { hunter });
                    }
                    else
                    {
                        animal.stats.RestoreState(
                            new ColonySave.Vitals { health = 10, maxHealth = 30, maxHunger = 100 });
                        animal.stats.TakeDamage(10);
                    }

                    Assert.That(animal.stats.dead, Is.True);
                    die.Invoke(animal, new object[] { null });
                    die.Invoke(animal, new object[] { null });
                    drops.Clear();
                    foreach (var drop in VoxelItemDrop.ActiveDrops)
                        if (drop.World == world && drop.blockData.name == pair.Value)
                            drops.Add(drop);
                    bool collected = pair.Key == PreySpecies.WhiteTailedDeer;
                    Assert.That(hunter.CountItem(meat), Is.EqualTo(collected ? 1 : 0));
                    Assert.That(drops, Has.Count.EqualTo(collected ? 0 : 1));
                    if (!collected) Assert.That(drops[0].itemCount, Is.EqualTo(1));
                }
            }
            finally
            {
                BlockManager.Instance = previousManager;
                foreach (var drop in new List<VoxelItemDrop>(VoxelItemDrop.ActiveDrops))
                    if (drop.World != null && drop.World.gameObject == root)
                        Object.Destroy(drop.gameObject);
                foreach (var animal in animals) Object.Destroy(animal);
                Object.Destroy(root);
            }

            yield return new ExitPlayMode();
        }
    }
}