using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public class CraftingBillTests
{
    private GameObject root;
    private VoxelWorld world;
    private BlockManager manager, previousManager;
    private PawnDataSO profile;
    private readonly List<Pawn> workers = new List<Pawn>();
    private readonly List<VoxelItemDrop> testDrops = new List<VoxelItemDrop>();
    private static readonly Vector3Int Station = new Vector3Int(3, 1, 3);
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static object Field(object target, string name) => target.GetType().GetField(name, Private).GetValue(target);
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, Private).SetValue(target, value);

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        root = new GameObject("Bill test world");
        root.SetActive(false);
        manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        typeof(BlockManager).GetMethod("InitializeRegistry", Private).Invoke(manager, null);
        world = root.AddComponent<VoxelWorld>();
        Set(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
        typeof(VoxelWorld).GetMethod("CreateChunkObject", Private).Invoke(world, new object[] { Vector3Int.zero });
        profile = ScriptableObject.CreateInstance<PawnDataSO>();
        Put(Station, "CraftingStation");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var worker in workers)
        {
            worker.JobTracker.Dispose();
            Object.DestroyImmediate(worker.gameObject);
        }
        workers.Clear();
        foreach (var drop in testDrops)
        {
            typeof(VoxelItemDrop).GetMethod("OnDisable", Private).Invoke(drop, null);
            Object.DestroyImmediate(drop.gameObject);
        }
        testDrops.Clear();
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(profile);
        BlockManager.Instance = previousManager;
    }

    private BlockData Block(string key) => manager.FindByKey(key);
    private void Put(Vector3Int cell, string key)
        => Assert.That(world.TryModifyBlock(cell, key == null ? null : Block(key), out string error), Is.True, error);

    private Pawn Worker(Vector3Int? at = null)
    {
        var worker = new GameObject("Bill worker").AddComponent<Pawn>();
        workers.Add(worker);
        typeof(Pawn).GetMethod("Awake", Private).Invoke(worker, null);
        worker.data = profile;
        var cell = at ?? Station + Vector3Int.left;
        Set(worker, "<World>k__BackingField", world);
        Set(worker, "<LogicalGridPos>k__BackingField", cell);
        Set(worker, "<JobTracker>k__BackingField", new PawnJobTracker(worker));
        worker.transform.position = worker.GetVisualPosition(cell);
        typeof(Pawn).GetMethod("OnEnable", Private).Invoke(worker, null);
        return worker;
    }

    private void Give(Pawn worker, string key, int count, int slot = 0)
        => worker.inventory[slot] = new InventorySlot { block = Block(key), count = count, durability = Block(key).maxToolUses };

    private CraftingBill Bill(string recipe = "Bread", CraftingBillMode mode = CraftingBillMode.MakeQuantity,
        int quantity = 1, int resumeAt = 0, Vector3Int? station = null)
        => world.Crafting.Add(station ?? Station, CraftingRecipe.Resolve(recipe), mode, quantity, resumeAt);

    private bool Start(Pawn worker, bool prioritized = false)
    {
        Set(worker.JobTracker, "nextCraftPoll", 0f);
        return (bool)typeof(PawnJobTracker).GetMethod(
            prioritized ? "TryStartPrioritizedWork" : "TryStartCraftBill", Private).Invoke(worker.JobTracker, null);
    }

    private JobDriver Driver(Pawn worker) => (JobDriver)Field(worker.JobTracker, "currentDriver");
    private Job Current(Pawn worker) => (Job)Field(worker.JobTracker, "currentJob");
    private void Finish(Pawn worker) => Driver(worker).Execute(100f);

    private ColonySave Snapshot() => JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(ColonySave.Capture(world, null)));

    [Test]
    public void SurvivalIngredientsAreCheckedBeforeConsumptionAndSplitAcrossSlots()
    {
        var recipe = ScriptableObject.CreateInstance<CraftingRecipe>();
        try
        {
            recipe.tier = 0;
            recipe.output = Block("CraftingStation");
            BlockData ingredient = Block("CraftingStation");
            recipe.ingredients = new[]
            {
                new CraftingRecipe.Ingredient { item = ingredient, count = 2 },
                new CraftingRecipe.Ingredient { item = ingredient, count = 1 }
            };
            var inventory = new[]
            {
                new InventorySlot { block = ingredient, count = 2 },
                new InventorySlot()
            };
            Assert.That(recipe.CanCraftAt(null), Is.True);
            Assert.That(recipe.TryTakeInventoryIngredients(inventory, true), Is.False);
            Assert.That(inventory[0].count, Is.EqualTo(2));
            inventory[1].block = ingredient;
            inventory[1].count = 2;
            Assert.That(recipe.TryTakeInventoryIngredients(inventory, false), Is.True);
            Assert.That(inventory[0].count, Is.EqualTo(2));
            Assert.That(recipe.TryTakeInventoryIngredients(inventory, true), Is.True);
            Assert.That(inventory[0].IsEmpty, Is.True);
            Assert.That(inventory[1].count, Is.EqualTo(1));
        }
        finally { Object.DestroyImmediate(recipe); }
    }

    [TestCase(false, 1f)]
    [TestCase(true, 2f)]
    public void SurvivalCraftSpeedDoublesOnlyWhilePossessing(bool possessing, float expected)
    {
        var speed = typeof(Mode_Survival).GetMethod("CraftingSpeed", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(speed.Invoke(null, new object[] { possessing }), Is.EqualTo(expected));
    }

    [TestCase("CampfireOak", false)]
    [TestCase("CampfireOak", true)]
    [TestCase("Bread", false)]
    [TestCase("Bread", true)]
    public void SurvivalCraftingProducesOneBatchAndUsesPossessionSpeed(string recipeKey, bool possessed)
    {
        var previousClock = SimulationClock.Instance;
        var playerRoot = new GameObject("Survival crafting test");
        playerRoot.SetActive(false);
        Mode_Survival mode = null;
        try
        {
            var clock = playerRoot.AddComponent<SimulationClock>();
            typeof(SimulationClock).GetProperty("Instance").SetValue(null, clock);
            var controller = playerRoot.AddComponent<GameModeController>();
            controller.world = world;
            controller.movement = playerRoot.GetComponent<PlayerMovement>();
            controller.mainCamera = playerRoot.AddComponent<Camera>();
            Pawn worker = possessed ? Worker() : null;
            Set(controller, "<PossessedPawn>k__BackingField", worker);
            var inventory = new InventorySlot[36];
            for (int i = 0; i < inventory.Length; i++) inventory[i] = new InventorySlot();
            if (possessed) worker.inventory = inventory;
            else Set(controller, "ghostInventory", inventory);
            var recipe = CraftingRecipe.Resolve(recipeKey);
            foreach (var ingredient in recipe.RequiredItems())
                Assert.That(InventorySlot.Store(inventory, ingredient.Key, ingredient.Value), Is.Zero);
            mode = new Mode_Survival(controller);
            typeof(Mode_Survival).GetMethod("OpenCrafting", Private)
                .Invoke(mode, new object[] { recipe.tier == 0 ? (Vector3Int?)null : Station });
            Set(mode, "activeRecipe", recipe);
            if (recipe.tier > 0)
            {
                typeof(StationCrafting).GetMethod("TryReserveManualStation", Private)
                    .Invoke(world.Crafting, new object[] { Station });
                Set(mode, "reservedCraftingStation", true);
            }
            var update = typeof(Mode_Survival).GetMethod("UpdateCrafting", Private);
            Set(clock, "<SimulationDeltaTime>k__BackingField", 0f);
            update.Invoke(mode, null);
            Assert.That(recipe.TryTakeInventoryIngredients(inventory, false), Is.True);
            Set(clock, "<SimulationDeltaTime>k__BackingField", recipe.craftSeconds / 2f);
            update.Invoke(mode, null);
            if (!possessed)
            {
                Assert.That(Field(mode, "activeRecipe"), Is.SameAs(recipe));
                Assert.That(recipe.TryTakeInventoryIngredients(inventory, false), Is.True);
                update.Invoke(mode, null);
            }
            Assert.That(Field(mode, "activeRecipe"), Is.Null);
            int count = 0;
            foreach (var slot in inventory)
                if (!slot.IsEmpty && slot.block == recipe.output) count += slot.count;
            Assert.That(count, Is.EqualTo(recipe.outputCount));
            Assert.That(recipe.TryTakeInventoryIngredients(inventory, false), Is.False);
            Assert.That(typeof(StationCrafting).GetMethod("IsManualStationOccupied", Private)
                .Invoke(world.Crafting, new object[] { Station }), Is.False);
        }
        finally
        {
            if (mode != null) typeof(Mode_Survival).GetMethod("CloseCrafting", Private).Invoke(mode, null);
            Object.DestroyImmediate(playerRoot);
            typeof(SimulationClock).GetProperty("Instance").SetValue(null, previousClock);
        }
    }

    [Test]
    public void ManualStationReservationBlocksOtherCraftersUntilReleased()
    {
        Pawn worker = Worker();
        var reserve = typeof(StationCrafting).GetMethod("TryReserveManualStation", Private);
        var release = typeof(StationCrafting).GetMethod("ReleaseManualStation", Private);
        var occupied = typeof(PawnJobTracker).GetMethod("IsCraftStationOccupied", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(reserve.Invoke(world.Crafting, new object[] { Station }), Is.True);
        Assert.That(reserve.Invoke(world.Crafting, new object[] { Station }), Is.False);
        Assert.That(occupied.Invoke(null, new object[] { worker.JobTracker, Station }), Is.True);
        release.Invoke(world.Crafting, new object[] { Station });
        Assert.That(occupied.Invoke(null, new object[] { worker.JobTracker, Station }), Is.False);
        Assert.That(reserve.Invoke(world.Crafting, new object[] { Station }), Is.True);
        world.Crafting.Clear();
        Assert.That(typeof(StationCrafting).GetMethod("IsManualStationOccupied", Private)
            .Invoke(world.Crafting, new object[] { Station }), Is.False);
    }

    [Test]
    public void FixedQuantityCountsDownOnlySuccessfulProductsAndStopsAtZero()
    {
        var worker = Worker();
        Give(worker, "Wheat", 12);
        var bill = Bill(quantity: 3);
        for (int remaining = 2; remaining >= 0; remaining--)
        {
            Assert.That(Start(worker), Is.True);
            Driver(worker).Execute(1f);
            Assert.That(bill.Quantity, Is.EqualTo(remaining + 1));
            Finish(worker);
            Assert.That(bill.Quantity, Is.EqualTo(remaining));
            Finish(worker);
            Assert.That(bill.Quantity, Is.EqualTo(remaining), "A finished driver must never produce twice.");
        }
        Assert.That(bill.IsComplete, Is.True);
        Assert.That(worker.CountItem(Block("Bread")), Is.EqualTo(3));
        Assert.That(worker.CountItem(Block("Wheat")), Is.EqualTo(3));
        Assert.That(Start(worker), Is.False);
        Assert.DoesNotThrow(() => Snapshot().Validate(), "Completed fixed bills are valid save data.");
    }

    [Test]
    public void TrackerAutomaticallyRepeatsBillsWithoutManualQueueing()
    {
        var worker = Worker();
        Give(worker, "Wheat", 15);
        var bill = Bill(quantity: 3);
        for (int i = 1; i <= 3; i++)
        {
            worker.JobTracker.ExecuteTracker(5f);
            Assert.That(worker.CountItem(Block("Bread")), Is.EqualTo(i));
            Assert.That(bill.Quantity, Is.EqualTo(3 - i));
        }
        worker.JobTracker.ExecuteTracker(5f);
        Assert.That(worker.CountItem(Block("Bread")), Is.EqualTo(3));
        Assert.That(worker.CountItem(Block("Wheat")), Is.EqualTo(6));
    }

    [Test]
    public void FailedAutomaticBillIsDeferredSoLaterBillsCanRun()
    {
        var worker = Worker();
        Give(worker, "Wheat", 6);
        Give(worker, "OakWood", 1, 1);
        var bread = Bill();
        var planks = Bill("OakPlanks");
        Assert.That(Start(worker), Is.True);
        worker.inventory[0].Clear();
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("nearby ingredients are missing"));
        Finish(worker);
        Give(worker, "Wheat", 6);
        worker.JobTracker.ExecuteTracker(5f);
        Assert.That(worker.CountItem(Block("Bread")), Is.Zero);
        Assert.That(worker.CountItem(Block("Planks")), Is.EqualTo(2));
        Assert.That(bread.Quantity, Is.EqualTo(1));
        Assert.That(planks.IsComplete, Is.True);
    }

    [Test]
    public void WholeRecipeBatchesReduceFixedItemQuantityWithoutGoingNegative()
    {
        var worker = Worker();
        Give(worker, "OakWood", 3);
        var bill = Bill("OakPlanks", quantity: 3);
        Assert.That(Start(worker), Is.True);
        Finish(worker);
        Assert.That(bill.Quantity, Is.EqualTo(1));
        Assert.That(Start(worker), Is.True);
        Finish(worker);
        Assert.That(bill.Quantity, Is.Zero);
        Assert.That(worker.CountItem(Block("Planks")), Is.EqualTo(4));
    }

    [Test]
    public void PersistentBillRefillsToTargetWaitsUntilLowerThresholdAndRepeats()
    {
        var worker = Worker();
        Give(worker, "Wheat", 60);
        var bill = Bill(mode: CraftingBillMode.MaintainStock, quantity: 5, resumeAt: 2);
        for (int i = 0; i < 5; i++)
        {
            Assert.That(Start(worker), Is.True);
            Finish(worker);
        }
        Assert.That(bill.Quantity, Is.EqualTo(5), "The target is not a countdown.");
        Assert.That(bill.Restocking, Is.False);
        Assert.That(bill.IsComplete, Is.False);
        Assert.That(Start(worker), Is.False);
        var bread = Array.Find(worker.inventory, slot => slot.block == Block("Bread"));
        bread.count = 3;
        Assert.That(Start(worker), Is.False, "Stock between restart and target must not restart a satisfied bill.");
        bread.count = 2;
        Assert.That(Start(worker), Is.True, "Restart exactly at the lower threshold.");
        Finish(worker);
        Assert.That(bill.Restocking, Is.True);
        Assert.That(Start(worker), Is.True, "Restocking must continue after passing the restart threshold.");
        Finish(worker);
        Assert.That(Start(worker), Is.True);
        Finish(worker);
        Assert.That(worker.CountItem(Block("Bread")), Is.EqualTo(5));
        Assert.That(Start(worker), Is.False);
    }

    [Test]
    public void StockAlreadyAboveTargetDoesNotCraftAndRestartsAtZero()
    {
        var worker = Worker();
        Give(worker, "Wheat", 12);
        Give(worker, "Bread", 4, 1);
        var bill = Bill(mode: CraftingBillMode.MaintainStock, quantity: 3);
        Assert.That(Start(worker), Is.False);
        worker.inventory[1].count = 1;
        Assert.That(Start(worker), Is.False);
        worker.inventory[1].Clear();
        Assert.That(Start(worker), Is.True);
        Finish(worker);
        Assert.That(bill.Quantity, Is.EqualTo(3));
    }

    [Test]
    public void ForeverBillDoesNotCountDownAndMissingIngredientsDoNotBlockLaterBills()
    {
        var worker = Worker();
        var unavailable = Bill(mode: CraftingBillMode.Forever);
        var available = Bill("OakPlanks", CraftingBillMode.Forever);
        Give(worker, "OakWood", 2);
        for (int i = 0; i < 2; i++)
        {
            Assert.That(Start(worker), Is.True);
            Assert.That(Field(Current(worker), "Bill"), Is.SameAs(available));
            Finish(worker);
        }
        Assert.That(Start(worker), Is.False);
        Assert.That(available.Quantity, Is.EqualTo(1));
        Assert.That(available.IsComplete, Is.False);
        Assert.That(unavailable.Quantity, Is.EqualTo(1));
    }

    [Test]
    public void ReorderingSuspensionAndSpecificWorkerControlBillSelection()
    {
        var firstWorker = Worker();
        var secondWorker = Worker(Station + Vector3Int.forward);
        Give(firstWorker, "Wheat", 12);
        Give(firstWorker, "OakWood", 2, 1);
        var bread = Bill();
        var planks = Bill("OakPlanks");
        world.Crafting.Move(planks, -1);
        world.Crafting.AssignWorker(planks, secondWorker);
        Assert.That(Start(firstWorker), Is.True);
        Assert.That(Field(Current(firstWorker), "Bill"), Is.SameAs(bread));
        firstWorker.JobTracker.ClearJobs();
        bread.Suspended = true;
        Assert.That(Start(firstWorker), Is.False);
        Assert.That(Start(secondWorker), Is.True);
        Assert.That(Field(Current(secondWorker), "Bill"), Is.SameAs(planks));
        world.Crafting.AssignWorker(planks, firstWorker);
        Assert.That(Current(secondWorker), Is.Null);
        Assert.That(Start(firstWorker), Is.True);
        world.Crafting.Delete(planks);
        Assert.That(Current(firstWorker), Is.Null);
        Assert.That(firstWorker.CountItem(Block("OakWood")), Is.EqualTo(2));
    }

    [Test]
    public void TravellingCrafterClaimsStationExclusivelyAndCancellationReleasesIt()
    {
        var first = Worker(new Vector3Int(7, 1, 7));
        var second = Worker(Station + Vector3Int.forward);
        Give(first, "Wheat", 6);
        var bill = Bill(quantity: 2);
        Assert.That(Start(first), Is.True, "The arriving worker can carry ingredients from outside station range.");
        Assert.That(Start(second), Is.False, "A travelling bill worker already owns the station.");
        first.JobTracker.ClearJobs();
        Give(second, "Wheat", 6);
        Assert.That(Start(second), Is.True);
        Finish(second);
        Assert.That(bill.Quantity, Is.EqualTo(1));
    }

    [Test]
    public void TwoStationsDoNotBothReserveTheLastNeededStockItem()
    {
        var otherStation = Station + Vector3Int.right * 3;
        Put(otherStation, "CraftingStation");
        var first = Worker();
        var second = Worker(otherStation + Vector3Int.right);
        Give(first, "Wheat", 12);
        Give(second, "Wheat", 12);
        Bill(mode: CraftingBillMode.MaintainStock, quantity: 1);
        Bill(mode: CraftingBillMode.MaintainStock, quantity: 1, station: otherStation);
        Assert.That(Start(first), Is.True);
        Assert.That(Start(second), Is.False);
        Finish(first);
        Assert.That(Start(second), Is.False);
        Assert.That(world.Crafting.CountStock(Block("Bread")), Is.EqualTo(1));
    }

    [Test]
    public void CancellationSuspensionAndIngredientLossNeverDecreaseRemainingQuantity()
    {
        var worker = Worker();
        Give(worker, "Wheat", 12);
        var bill = Bill(quantity: 5);
        Assert.That(Start(worker), Is.True);
        Driver(worker).Execute(2f);
        worker.JobTracker.CancelCraft(Station);
        Assert.That(bill.Quantity, Is.EqualTo(5));
        Assert.That(worker.CountItem(Block("Wheat")), Is.EqualTo(12));
        Assert.That(Start(worker), Is.True);
        bill.Suspended = true;
        Finish(worker);
        Assert.That(Driver(worker).IsFinished, Is.True);
        Assert.That(bill.Quantity, Is.EqualTo(5));
        bill.Suspended = false;
        Assert.That(Start(worker), Is.True);
        worker.inventory[0].Clear();
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("nearby ingredients are missing"));
        Finish(worker);
        Assert.That(bill.Quantity, Is.EqualTo(5));
    }

    [Test]
    public void StationRemovalDeletesItsBillsAndCancelsWorkWithoutConsumingInputs()
    {
        var worker = Worker();
        Give(worker, "Wheat", 3);
        Bill();
        Assert.That(Start(worker), Is.True);
        Driver(worker).Execute(1f);
        Put(Station, null);
        Assert.That(world.Crafting.Bills, Is.Empty);
        Assert.That(Current(worker), Is.Null);
        Assert.That(worker.CountItem(Block("Wheat")), Is.EqualTo(3));
        Put(Station, "CraftingStation");
        Assert.That(Start(worker), Is.False);
    }

    [Test]
    public void UnloadedStationsWaitAndAreNotDeleted()
    {
        var bill = Bill();
        var worker = Worker();
        Give(worker, "Wheat", 3);
        var chunk = world.GetChunkByCoord(0, 0, 0);
        var chunks = (Dictionary<Vector3Int, Chunk>)Field(world, "activeChunks");
        chunks.Remove(Vector3Int.zero);
        try
        {
            Assert.That(Start(worker), Is.False);
            Assert.That(world.Crafting.Contains(bill), Is.True);
        }
        finally { chunks.Add(Vector3Int.zero, chunk); }
        Assert.That(Start(worker), Is.True);
    }

    [Test]
    public void BillStockCountsAllColonistInventoriesAndLooseItemsButNotBrokenTools()
    {
        var first = Worker();
        var distant = Worker(new Vector3Int(12, 1, 12));
        Give(first, "Bread", 2);
        Give(distant, "Bread", 3);
        var drop = new GameObject("Bill stock").AddComponent<VoxelItemDrop>();
        testDrops.Add(drop);
        typeof(VoxelItemDrop).GetMethod("OnEnable", Private).Invoke(drop, null);
        Set(drop, "world", world);
        drop.blockData = Block("Bread");
        drop.itemCount = 4;
        Assert.That(world.Crafting.CountStock(Block("Bread")), Is.EqualTo(9));
        Give(first, "Hoe", 1, 1);
        Give(distant, "Hoe", 1, 1);
        distant.inventory[1].durability = 0;
        Assert.That(world.Crafting.CountStock(Block("Hoe")), Is.EqualTo(1));
    }

    [Test]
    public void CraftingWorkPriorityOffDisablesAutomaticBillsAndLegacyPrioritiesMigrate()
    {
        var worker = Worker();
        Give(worker, "Wheat", 3);
        Bill();
        worker.JobTracker.SetWorkPriority(PawnWorkType.Craft, 0);
        Assert.That(Start(worker, true), Is.False);
        worker.JobTracker.SetWorkPriority(PawnWorkType.Craft, 1);
        Assert.That(Start(worker, true), Is.True);
        worker.JobTracker.ClearJobs();
        var state = new ColonySave.TrackerState { hasWorkPriorities = true, workPriorities = new[] { 0, 1, 2, 3, 4 } };
        worker.JobTracker.RestoreState(state, new Dictionary<int, ColonyWorkOrder>(), new Dictionary<int, VoxelItemDrop>());
        Assert.That(worker.JobTracker.GetWorkPriority(PawnWorkType.Grow), Is.EqualTo(4));
        Assert.That(worker.JobTracker.GetWorkPriority(PawnWorkType.Craft), Is.EqualTo(3));
        Assert.That(PawnJobTracker.ValidWorkPriorities(new[] { 1, 2, 3 }), Is.False);
        Assert.That(PawnJobTracker.ValidWorkPriorities(new[] { 0, 1, 2, 3, 4, 5 }), Is.False);
    }

    [Test]
    public void BillOrderWorkerThresholdLatchAndActiveProgressSurviveSaveRoundTrip()
    {
        var worker = Worker();
        Give(worker, "Wheat", 30);
        var paused = Bill(mode: CraftingBillMode.MaintainStock, quantity: 5, resumeAt: 2);
        Give(worker, "Bread", 5, 1);
        Assert.That(Start(worker), Is.False);
        worker.inventory[1].count = 3;
        var fixedBill = Bill(quantity: 4);
        world.Crafting.AssignWorker(fixedBill, worker);
        Assert.That(Start(worker), Is.True);
        Driver(worker).Execute(2f);
        var saved = Snapshot();
        saved.Validate();
        Assert.That(saved.craftingBills[0].restocking, Is.False);
        Assert.That(saved.craftingBills[1].worker, Is.EqualTo(worker.GetInstanceID()));
        Assert.That(saved.pawns[0].jobs.active.craftingBill, Is.EqualTo(fixedBill.Id));
        world.Crafting.Clear();
        typeof(StationCrafting).GetMethod("Restore", Private).Invoke(world.Crafting,
            new object[] { saved.craftingBills, new Dictionary<int, Pawn> { { worker.GetInstanceID(), worker } } });
        worker.JobTracker.RestoreState(saved.pawns[0].jobs, new Dictionary<int, ColonyWorkOrder>(),
            new Dictionary<int, VoxelItemDrop>());
        var restored = world.Crafting.Bills[1];
        Assert.That(world.Crafting.Bills[0].Id, Is.EqualTo(paused.Id));
        Assert.That(world.Crafting.Bills[0].Restocking, Is.False);
        Driver(worker).Execute(2f);
        Assert.That(restored.Quantity, Is.EqualTo(4));
        Driver(worker).Execute(1f);
        Assert.That(restored.Quantity, Is.EqualTo(3));
        Assert.That(worker.CountItem(Block("Bread")), Is.EqualTo(4));
        Assert.That(world.Crafting.Bills[0].Restocking, Is.False);
    }

    [TestCase(0, 0)]
    [TestCase(-1, 0)]
    [TestCase(10, -1)]
    [TestCase(10, 10)]
    [TestCase(10, 11)]
    public void InvalidBillThresholdsAreRejectedWithoutAddingAnOrder(int target, int resume)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Bill(mode: CraftingBillMode.MaintainStock,
            quantity: target, resumeAt: resume));
        Assert.That(world.Crafting.Bills, Is.Empty);
    }

    [Test]
    public void LargeQuantitiesAreSupportedAndMalformedSavedBillsAreRejected()
    {
        Bill(mode: CraftingBillMode.MaintainStock, quantity: int.MaxValue, resumeAt: int.MaxValue - 1);
        var saved = Snapshot();
        Assert.DoesNotThrow(saved.Validate);
        saved.craftingBills[0].resumeAt = int.MaxValue;
        Assert.Throws<InvalidDataException>(saved.Validate);
        saved.craftingBills[0].resumeAt = 1;
        saved.craftingBills[0].worker = 123456;
        Assert.Throws<InvalidDataException>(saved.Validate);
        saved.craftingBills[0].worker = 0;
        saved.craftingBills.Add(saved.craftingBills[0]);
        Assert.Throws<InvalidDataException>(saved.Validate);
    }

    [Test]
    public void SaveRejectsMissingBillsAndDuplicateActiveStationClaims()
    {
        var worker = Worker();
        var other = Worker(Station + Vector3Int.forward);
        Give(worker, "Wheat", 3);
        Bill();
        Assert.That(Start(worker), Is.True);
        var saved = Snapshot();
        var firstState = saved.pawns.Find(pawn => pawn.id == worker.GetInstanceID());
        var otherState = saved.pawns.Find(pawn => pawn.id == other.GetInstanceID());
        otherState.jobs.active = firstState.jobs.active;
        Assert.Throws<InvalidDataException>(saved.Validate);
        otherState.jobs.active = null;
        Assert.DoesNotThrow(saved.Validate);
        saved.craftingBills.Clear();
        Assert.Throws<InvalidDataException>(saved.Validate);
    }

    [Test]
    public void LegacySavesWithoutBillsAreValidAndCampfiresOnlyAcceptCookingBills()
    {
        var legacy = JsonUtility.FromJson<ColonySave>("{\"pawns\":[],\"zones\":[],\"orders\":[],\"drops\":[]}");
        Assert.DoesNotThrow(legacy.Validate);
        Assert.Throws<InvalidOperationException>(() => Bill("RoastedCarrot"));
        Put(Station, "Campfire");
        Assert.Throws<InvalidOperationException>(() => Bill());
        var bill = Bill("RoastedCarrot", CraftingBillMode.MaintainStock, 10, 3);
        Assert.That(bill.Recipe.output, Is.SameAs(Block("RoastedCarrot")));
    }
}
