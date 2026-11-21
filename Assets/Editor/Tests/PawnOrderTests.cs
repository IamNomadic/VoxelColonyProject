using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public class PawnOrderTests
{
    private GameObject pawnObject;
    private Pawn pawn;
    private PawnJobTracker tracker;

    [TestCase(PawnZoneKind.Home, 0.20f, 0.90f, 0.35f)]
    [TestCase(PawnZoneKind.Allowed, 0.15f, 0.70f, 1f)]
    [TestCase(PawnZoneKind.Avoid, 1f, 0.75f, 0.16f)]
    [TestCase(PawnZoneKind.Forbidden, 1f, 0.24f, 0.25f)]
    [TestCase(PawnZoneKind.Hunting, 0.90f, 0.30f, 0.75f)]
    public void NewZonesUseDistinctMatchingColorsAndQuarterOpacity(PawnZoneKind kind, float red, float green, float blue)
    {
        var zone = new PawnZone(kind, Vector3Int.zero, Vector3Int.one);
        Assert.That(zone.Tint, Is.EqualTo(new Color(red, green, blue, 0.095f)));
        Assert.That(zone.OutlineColor, Is.EqualTo(new Color(red, green, blue)));
        var previewColor = typeof(Mode_Commander).GetMethod("GetZoneColor", BindingFlags.Static | BindingFlags.NonPublic)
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

    [Test]
    public void CraftingSaveRejectsMissingRecipes()
    {
        var savedJob = new ColonySave.JobState { kind = JobDef.Craft, craftRecipe = "missing-recipe" };
        Assert.That(() => savedJob.Restore(), Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("Unknown crafting recipe"));
    }

    [SetUp]
    public void SetUp()
    {
        pawnObject = new GameObject("Pawn order test");
        pawn = pawnObject.AddComponent<Pawn>();
        tracker = new PawnJobTracker(pawn);
        SetField(pawn, "<JobTracker>k__BackingField", tracker);
    }

    [TearDown]
    public void TearDown()
    {
        tracker.Dispose();
        Object.DestroyImmediate(pawnObject);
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
            var completed = typeof(PawnJobTracker).GetMethod("IsMiningOrderComplete", BindingFlags.Static | BindingFlags.NonPublic);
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

        Assert.That(GetField(tracker, "currentJob"), Is.Null);
        Assert.That(pawn.IsMoving, Is.False);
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

    [TestCase(true, false)]
    [TestCase(false, true)]
    public void ZoneAppearanceSurvivesSaving(bool showTint, bool showOutline)
    {
        var zone = new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.one)
        {
            Tint = new Color(0.25f, 0.5f, 0.75f, 0.25f),
            OutlineColor = Color.black,
            ShowTint = showTint,
            ShowOutline = showOutline
        };
        var save = new ColonySave();
        save.CaptureZone(zone, new Dictionary<PawnZone, int>());
        var restored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save)).zones[0].Restore();

        Assert.That(restored.Tint, Is.EqualTo(zone.Tint));
        Assert.That(restored.OutlineColor, Is.EqualTo(zone.OutlineColor));
        Assert.That(restored.ShowTint, Is.EqualTo(showTint));
        Assert.That(restored.ShowOutline, Is.EqualTo(showOutline));
    }

    [Test]
    public void ZonesDefaultToTintWithoutOutline()
    {
        Assert.That(new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.one).ShowOutline, Is.False);
        var zone = JsonUtility.FromJson<ColonySave.ZoneState>(
            "{\"tint\":{\"r\":0.25,\"g\":0.5,\"b\":0.75,\"a\":0.25}}").Restore();
        Assert.That(zone.ShowTint, Is.True);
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
            AddTestFace(terrain, new Vector3(1, 1, 1), Vector3.right, Vector3.back);

            var zone = new PawnZone(PawnZoneKind.Home, Vector3Int.zero, Vector3Int.zero);
            var createTint = typeof(Chunk).GetMethod("CreateAreaTintMesh", BindingFlags.Instance | BindingFlags.NonPublic);
            mesh = (Mesh)createTint.Invoke(chunk, new object[] { zone.Name, zone.min, zone.max, true });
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

            var createTint = typeof(Chunk).GetMethod("CreateAreaTintMesh", BindingFlags.Instance | BindingFlags.NonPublic);
            mesh = (Mesh)createTint.Invoke(chunk, new object[] { "Mine", Vector3Int.zero, Vector3Int.zero, false });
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
        finally { Object.DestroyImmediate(root); }
    }

    [Test]
    public void PawnUiIdentitySurvivesAColonySaveRoundTrip()
    {
        var state = new ColonySave.PawnState { displayName = pawn.DisplayName, uiColor = pawn.UiColor };
        var restored = JsonUtility.FromJson<ColonySave.PawnState>(JsonUtility.ToJson(state));
        Assert.That(restored.displayName, Is.EqualTo(state.displayName));
        Assert.That(restored.uiColor, Is.EqualTo(state.uiColor));
    }

    [TestCase(1600f, 1000f)]
    [TestCase(640f, 480f)]
    public void CommanderManagementOpensOnTheLeftBetweenTheRosterAndBottomBar(float width, float height)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(Mode_Commander);
        var bar = (Rect)type.GetMethod("GetCommandBarRect", flags).Invoke(null, new object[] { width, height });
        var roster = (Rect)type.GetMethod("GetRosterRect", flags).Invoke(null, new object[] { width, 10 });
        var management = (Rect)type.GetMethod("GetManagementRect", flags).Invoke(null, new object[] { width, roster, bar });
        Assert.That(bar.yMax, Is.EqualTo(height - 10f));
        Assert.That(bar.center.x, Is.EqualTo(width / 2f));
        Assert.That(management.xMin, Is.EqualTo(10f));
        Assert.That(management.xMax, Is.LessThan(width));
        Assert.That(management.yMin, Is.GreaterThan(roster.yMax));
        Assert.That(management.yMax, Is.LessThan(bar.yMin));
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
        var size = typeof(Mode_Commander).GetMethod("GetPawnInventoryGridSize", BindingFlags.Static | BindingFlags.NonPublic);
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
            finally { Random.state = randomState; }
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
    public void DrawingPlacementAreaOpensOrdersAndAssignsOnlySelectedActivePawns()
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
            Assert.That(GetField(commander, "managementTab").ToString(), Is.EqualTo("Orders"));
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

    [TestCase(0, 5, -5, 0)]
    [TestCase(1, 5, 0, 5)]
    [TestCase(0, -10, 0, 0)]
    [TestCase(1, 20000, 0, 16383)]
    public void ResizingAnAreaMovesOnlyTheChosenFaceAndClampsTheSize(int face, int cells, int expectedMin, int expectedMax)
    {
        var moveFace = typeof(Mode_Commander).GetMethod("MoveAreaFace", BindingFlags.Static | BindingFlags.NonPublic);
        object[] args = { Vector3Int.zero, Vector3Int.zero, face, cells, false };
        moveFace.Invoke(null, args);
        Assert.That(args[0], Is.EqualTo(Vector3Int.right * expectedMin));
        Assert.That(args[1], Is.EqualTo(Vector3Int.right * expectedMax));
    }

    [Test]
    public void ClickingAnAreaOpensTheMatchingManagementTab()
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
                kind = JobDef.Mine, min = Vector3Int.right * 4, max = Vector3Int.right * 4
            }, new Dictionary<int, Pawn>());
            commander.RestoreDesignations(new[] { zone }, new[] { order });
            var select = typeof(Mode_Commander).GetMethod("TrySelectArea", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(select.Invoke(commander, new object[] { new Ray(new Vector3(0.5f, 4f, 0.5f), Vector3.down), false, default(RaycastHit) }), Is.True);
            Assert.That(GetField(commander, "selectedZone"), Is.SameAs(zone));
            Assert.That(GetField(commander, "managementTab").ToString(), Is.EqualTo("Zones"));
            Assert.That(select.Invoke(commander, new object[] { new Ray(new Vector3(4.5f, 4f, 0.5f), Vector3.down), false, default(RaycastHit) }), Is.True);
            Assert.That(GetField(commander, "selectedOrder"), Is.SameAs(order));
            Assert.That(GetField(commander, "managementTab").ToString(), Is.EqualTo("Orders"));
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

            var resize = typeof(ColonyWorkOrder).GetMethod("ResizeArea", BindingFlags.Instance | BindingFlags.NonPublic);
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
        foreach (var direction in new[] { Vector3Int.zero, Vector3Int.left, Vector3Int.right, Vector3Int.forward, Vector3Int.back })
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
            group.structures = new List<StructureGroupSO.StructureEntry> { new StructureGroupSO.StructureEntry { structure = structure } };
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
            var create = typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            var generate = typeof(VoxelWorld).GetMethod("GenerateStructuresForChunk", BindingFlags.Instance | BindingFlags.NonPublic);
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
        string path = null;
        try
        {
            var world = worldObject.AddComponent<VoxelWorld>();
            SetField(world, "chunkDimensions", dimensions);
            world.saveFileName = "world-test-" + System.Guid.NewGuid().ToString("N");
            path = Path.Combine(Application.persistentDataPath, world.saveFileName +
                (dimensions == VoxelWorld.ChunkDimensions.Medium ? ".save" : $".chunk{(int)dimensions}.save"));
            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { Vector3Int.zero });
            var chunk = world.GetChunkByCoord(0, 0, 0);
            SetField(world, "seedOffset", 123);
            SetField(world, "warpNoiseOffset", 12f);
            world.biomeOffset = 34f;
            var state = chunk.GetSaveData();
            state.blocks[7] = 3;
            state.fluidLevels[7] = 27;
            state.waterBodyIDs[7] = 5;
            chunk.LoadSaveData(state);
            Assert.That(world.TrySaveWorld(out string message), Is.True, message);
            typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            var saved = ((Dictionary<Vector3Int, Chunk.ChunkSaveData>)GetField(world, "savedChunkData"))[Vector3Int.zero];
            Assert.That(saved.blocks, Has.Length.EqualTo(world.ChunkSize * world.ChunkSize * world.ChunkSize));
            Assert.That(saved.blocks[7], Is.EqualTo(3));
            Assert.That(saved.fluidLevels[7], Is.EqualTo(27));
            Assert.That(saved.waterBodyIDs[7], Is.EqualTo(5));
        }
        finally
        {
            if (path != null && File.Exists(path)) File.Delete(path);
            if (path != null && File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
            Object.DestroyImmediate(worldObject);
        }
    }

    [Test]
    public void LegacyTerrainSaveLoadsWithoutColonySnapshot()
    {
        var worldObject = new GameObject("Legacy save test");
        worldObject.SetActive(false);
        var world = worldObject.AddComponent<VoxelWorld>();
        string path = Path.Combine(Application.persistentDataPath, "legacy-test-" + System.Guid.NewGuid().ToString("N"));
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
            var chunk = worldObject.AddComponent<Chunk>();
            var cells = new byte[Chunk.CHUNK_SIZE * Chunk.CHUNK_HEIGHT * Chunk.CHUNK_SIZE];
            for (int i = 0; i < Chunk.CHUNK_SIZE * Chunk.CHUNK_SIZE; i++) cells[i] = 1;
            SetField(chunk, "blocks", cells);
            ((Dictionary<Vector2Int, Chunk>)GetField(world, "activeChunks")).Add(Vector2Int.zero, chunk);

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
            var isInRange = typeof(VoxelWorld).GetMethod("IsChunkInLoadRange", BindingFlags.Instance | BindingFlags.NonPublic);
            foreach (Vector3Int direction in new[] { Vector3Int.left, Vector3Int.right, Vector3Int.down, Vector3Int.up, Vector3Int.back, Vector3Int.forward })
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
            var rebuild = typeof(VoxelWorld).GetMethod("EnsureLoadChunkOffsets", BindingFlags.Instance | BindingFlags.NonPublic);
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
            var rebuild = typeof(VoxelWorld).GetMethod("EnsureLoadChunkOffsets", BindingFlags.Instance | BindingFlags.NonPublic);
            rebuild.Invoke(world, null);
            var offsets = (List<Vector3Int>)GetField(world, "loadChunkOffsets");
            var originalLowerOffsets = offsets.FindAll(offset => offset.y <= 0);

            var center = new Vector3Int(-2, 8, 3);
            ((HashSet<Vector3Int>)GetField(world, "lastPawnChunkCoords")).Add(center);
            var isInRange = typeof(VoxelWorld).GetMethod("IsChunkInLoadRange", BindingFlags.Instance | BindingFlags.NonPublic);
            void AssertRange(Vector3Int offset, bool expected)
            {
                Assert.That(offsets.Contains(offset), Is.EqualTo(expected), $"Queued offset {offset}");
                Assert.That(isInRange.Invoke(world, new object[] { center + offset }), Is.EqualTo(expected), $"Load check for {offset}");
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
                .Invoke(world, new object[] { new Vector3Int(0, savedHeight / 16, 0) });

            var finishSpawn = typeof(VoxelWorld).GetMethod("TryFinishPlayerSpawn", BindingFlags.Instance | BindingFlags.NonPublic);
            finishSpawn.Invoke(world, null);
            Assert.That(world.IsPlayerSpawnPending, Is.True, "Unmeshed terrain must not release the player.");

            var spawnChunk = world.GetChunkByCoord(0, savedHeight / 16, 0);
            typeof(Chunk).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(spawnChunk, null);
            spawnChunk.RegenerateMesh();
            Assert.That(spawnChunk.GetComponent<MeshFilter>().sharedMesh, Is.Null, "Air should not allocate a mesh.");
            Assert.That(spawnChunk.transform.childCount, Is.Zero, "Air should not create render layers.");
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
                if (pawn.inventory[i] == null) pawn.inventory[i] = new InventorySlot();
            pawn.data = profile;
            prey = preyObject.AddComponent<Pawn>();
            if (prey.stats == null) SetField(prey, "<stats>k__BackingField", preyObject.AddComponent<PlayerStats>());
            SetField(prey, "<World>k__BackingField", world);
            SetField(prey, "<JobTracker>k__BackingField", new PawnJobTracker(prey));
            prey.data = profile;
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(prey, new object[] { PreySex.Female });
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
            Assert.That(restoredPrey.IsMarkedForHunting, Is.True, "Restored zones mark prey without a manual assignment.");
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
                .Invoke(prey, new object[] { PreySex.Male });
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

    [Test]
    public void HuntingTracksTheAssignedPreyAndPreservesAttackProgress()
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
            blocks[1 + 8 * 2] = blocks[2 + 8 * 2] = blocks[3 + 8 * 2] = 1;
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
                .Invoke(prey, new object[] { PreySex.Female });
            typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(prey, null);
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
            Assert.That(prey.stats.dead, Is.True);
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

    [Test]
    public void StreamedWildPreyNeedsAnAllowedBiomeAndSpawnsOnlyOnceAcrossLoads()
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

            var createChunk = typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic);
            var spawnPrey = typeof(VoxelWorld).GetMethod("TrySpawnPreyInChunk", BindingFlags.Instance | BindingFlags.NonPublic);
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
                typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(spawned, null);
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

    [Test]
    public void WildPreyIgnoresOrdersAndResumesWanderingAfterSave()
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
            blocks[2 + 8 * 2] = blocks[3 + 8 * 2] = blocks[4 + 8 * 2] = 1;
            ((Dictionary<Vector3Int, Chunk>)GetField(world, "activeChunks")).Add(Vector3Int.zero, chunk);
            var start = new Vector3Int(2, 1, 2);
            SetField(pawn, "<World>k__BackingField", world);
            SetField(pawn, "<LogicalGridPos>k__BackingField", start);
            if (pawn.stats == null) SetField(pawn, "<stats>k__BackingField", pawnObject.AddComponent<PlayerStats>());
            pawn.data = pawnData;
            typeof(Pawn).GetMethod("ConfigurePrey", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(pawn, new object[] { PreySex.Female });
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
            snapshot.pawns.Add(pawn.CaptureState(new Dictionary<PawnZone, int>(), new Dictionary<ColonyWorkOrder, int>()));
            snapshot = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(snapshot));
            snapshot.Validate();
            var saved = snapshot.pawns[0];
            Assert.That(saved.jobs.queued, Is.Empty);
            Assert.That(saved.jobs.active.kind, Is.EqualTo(JobDef.Wander));
            var restored = restoredObject.AddComponent<Pawn>();
            if (restored.stats == null) SetField(restored, "<stats>k__BackingField", restoredObject.AddComponent<PlayerStats>());
            restored.data = pawnData;
            restored.RestoreState(saved, world);
            restored.JobTracker.RestoreState(saved.jobs, new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>());
            Assert.That(restored.WildlifeSex, Is.EqualTo(PreySex.Female));
            Assert.That(restored.IsControllable, Is.False);
            Assert.That(restored.IsMoving, Is.True);
            Assert.That(restored.LogicalGridPos, Is.EqualTo(destination));
            Assert.That(restored.inventory, Is.Empty);
            pawnObject.SetActive(false);
            SetField(restored, "<IsMoving>k__BackingField", false);
            restored.JobTracker.ExecuteTracker(4f); // Finish the restored wander step.
            restored.JobTracker.ExecuteTracker(4f);
            Assert.That(restored.IsMoving, Is.True);
            Assert.That(Mathf.Abs(restored.LogicalGridPos.x - destination.x), Is.EqualTo(1));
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
}
