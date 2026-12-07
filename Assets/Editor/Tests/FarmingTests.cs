using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

public class FarmingTests
{
    private GameObject root;
    private VoxelWorld world;
    private BlockManager manager;
    private BlockManager previousManager;
    private PawnSpawner previousSpawner;
    private readonly List<Pawn> pawns = new List<Pawn>();
    private PawnDataSO profile;

    private static object Field(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

    private static void Set(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);

    [SetUp]
    public void SetUp()
    {
        previousManager = BlockManager.Instance;
        previousSpawner = PawnSpawner.Instance;
        root = new GameObject("Farming test world");
        root.SetActive(false);
        manager = root.AddComponent<BlockManager>();
        BlockManager.Instance = manager;
        typeof(BlockManager).GetMethod("InitializeRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(manager, null);
        world = root.AddComponent<VoxelWorld>();
        Set(world, "chunkDimensions", VoxelWorld.ChunkDimensions.Small);
        typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(world, new object[] { Vector3Int.zero });
        profile = ScriptableObject.CreateInstance<PawnDataSO>();
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var pawn in pawns)
        {
            if (pawn == null) continue;
            typeof(Pawn).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
            pawn.JobTracker?.Dispose();
            Object.DestroyImmediate(pawn.gameObject);
        }
        pawns.Clear();
        foreach (var drop in Object.FindObjectsByType<VoxelItemDrop>(FindObjectsSortMode.None))
            if (drop.World == world) Object.DestroyImmediate(drop.gameObject);
        Object.DestroyImmediate(root);
        Object.DestroyImmediate(profile);
        BlockManager.Instance = previousManager;
        PawnSpawner.Instance = previousSpawner;
    }

    private BlockData Block(string key) => manager.FindByKey(key);

    private InventorySlot Slot(string key, int count = 1)
    {
        var block = Block(key);
        return new InventorySlot { block = block, count = count, durability = block.maxToolUses };
    }

    private void Put(Vector3Int cell, string key)
    {
        Assert.That(world.TryModifyBlock(cell, key == null ? null : Block(key), out var error), Is.True, error);
    }

    private Pawn Worker(Vector3Int cell)
    {
        var pawn = new GameObject("Farmer").AddComponent<Pawn>();
        pawns.Add(pawn);
        typeof(Pawn).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
        pawn.data = profile;
        Set(pawn, "<World>k__BackingField", world);
        Set(pawn, "<LogicalGridPos>k__BackingField", cell);
        Set(pawn, "<JobTracker>k__BackingField", new PawnJobTracker(pawn));
        pawn.transform.position = pawn.GetVisualPosition(cell);
        typeof(Pawn).GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pawn, null);
        return pawn;
    }

    private bool StartGrowing(Pawn pawn)
        => (bool)typeof(PawnJobTracker).GetMethod("TryStartGrowJob", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(pawn.JobTracker, null);

    private static void ExpectDropLogs(BlockData item)
    {
        LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("Destroy may not be called from edit mode"));
        var visuals = (System.Collections.IDictionary)typeof(VoxelItemDrop)
            .GetField("dropVisuals", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        if (!visuals.Contains(item))
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("Instantiating mesh due to calling MeshFilter.mesh during edit mode"));
    }

    [TestCase("Grass", 1)]
    [TestCase("Dirt", 0)]
    public void HoeTillsSoilOnceConsumesDurabilityAndGrassGivesAllCropSeeds(string soilKey, int seeds)
    {
        var cell = new Vector3Int(3, 0, 3);
        Put(cell, soilKey);
        var inventory = new[] { Slot("Hoe"), new InventorySlot(), new InventorySlot(), new InventorySlot() };
        Assert.That(Farming.TryTill(world, cell, inventory[0], inventory, out string error), Is.True, error);
        Assert.That(world.GetBlock(cell), Is.SameAs(Block("TilledDirt")));
        Assert.That(inventory[0].durability, Is.EqualTo(63));
        Assert.That(inventory[1].count, Is.EqualTo(seeds));
        Assert.That(inventory[2].count, Is.EqualTo(seeds));
        Assert.That(inventory[3].count, Is.EqualTo(seeds));
        if (seeds > 0)
        {
            Assert.That(inventory[1].block, Is.SameAs(Block("WheatSeeds")));
            Assert.That(inventory[2].block, Is.SameAs(Block("CarrotSeeds")));
            Assert.That(inventory[3].block, Is.SameAs(Block("LettuceSeeds")));
        }
        Assert.That(Farming.TryTill(world, cell, inventory[0], inventory, out error), Is.False);
        Assert.That(error, Is.Not.Empty);
        Assert.That(inventory[0].durability, Is.EqualTo(63));
    }

    [TestCase("Stone")]
    [TestCase("blocked")]
    [TestCase("unloaded")]
    [TestCase("wrong-tool")]
    [TestCase("broken-tool")]
    public void InvalidTillingDoesNotConsumeToolsOrAwardSeeds(string reason)
    {
        var cell = new Vector3Int(3, 0, 3);
        Put(cell, reason == "Stone" ? "Stone" : "Grass");
        if (reason == "blocked") Put(cell + Vector3Int.up, "Stone");
        if (reason == "unloaded") cell = new Vector3Int(40, 0, 40);
        var hoe = Slot(reason == "wrong-tool" ? "Shovel" : "Hoe");
        if (reason == "broken-tool") hoe.durability = 0;
        int before = hoe.durability;
        var inventory = new[] { hoe, new InventorySlot() };
        Assert.That(Farming.TryTill(world, cell, hoe, inventory, out string error), Is.False);
        Assert.That(error, Is.Not.Empty);
        Assert.That(hoe.durability, Is.EqualTo(before));
        Assert.That(inventory[1].IsEmpty, Is.True);
    }

    [Test]
    public void LastHoeUseBreaksToolAndOverflowSeedsBecomeDrops()
    {
        var cell = new Vector3Int(3, 0, 3);
        Put(cell, "Grass");
        var hoe = Slot("Hoe");
        hoe.durability = 1;
        var inventory = new[] { hoe, Slot("Stone", 64) };
        ExpectDropLogs(Block("CarrotSeeds"));
        ExpectDropLogs(Block("LettuceSeeds"));
        Assert.That(Farming.TryTill(world, cell, hoe, inventory, out string error), Is.True, error);
        Assert.That(hoe.block, Is.SameAs(Block("WheatSeeds")), "A freed tool slot can receive the seeds.");
        var drops = Object.FindObjectsByType<VoxelItemDrop>(FindObjectsSortMode.None);
        Assert.That(drops, Has.Length.EqualTo(2));
        Assert.That(System.Array.ConvertAll(drops, drop => drop.blockData),
            Is.EquivalentTo(new[] { Block("CarrotSeeds"), Block("LettuceSeeds") }));
        foreach (var drop in drops) Assert.That(drop.itemCount, Is.EqualTo(1));
    }

    [TestCase("WheatSeeds", "WheatSprout", "WheatCrop")]
    [TestCase("CarrotSeeds", "CarrotSprout", "CarrotCrop")]
    [TestCase("LettuceSeeds", "LettuceSprout", "LettuceCrop")]
    public void PlantingConsumesOneSeedAndRandomTicksMatureTheCrop(string seedKey, string sproutKey, string matureKey)
    {
        var cell = new Vector3Int(3, 0, 3);
        Put(cell, "TilledDirt");
        var seed = Slot(seedKey, 2);
        Assert.That(Farming.TryPlant(world, cell, seed, out string error), Is.True, error);
        Assert.That(seed.count, Is.EqualTo(1));
        Assert.That(world.GetBlock(cell + Vector3Int.up), Is.SameAs(Block(sproutKey)));
        Assert.That(typeof(Chunk).GetProperty("HasTickingBlocks", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(world.GetChunkByCoord(0, 0, 0)), Is.True);
        Assert.That(Farming.TryPlant(world, cell, seed, out error), Is.False);
        Assert.That(seed.count, Is.EqualTo(1));
        var ticking = root.AddComponent<VoxelTickManager>();
        ticking.world = world;
        var sprout = Block(sproutKey);
        float chance = sprout.growthChance;
        try
        {
            sprout.growthChance = 1f;
            typeof(VoxelTickManager).GetMethod("AttemptGrowth", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(ticking, new object[] { world.GetChunkByCoord(0, 0, 0), 3, 1, 3, sprout });
        }
        finally { sprout.growthChance = chance; }
        var middle = sprout.growsIntoBlock;
        Assert.That(world.GetBlock(cell + Vector3Int.up), Is.SameAs(middle));
        Assert.That(middle.isGrowable, Is.True);
        Assert.That(middle.boundsMax.y, Is.GreaterThan(sprout.boundsMax.y));
        Assert.That(middle.boundsMax.y, Is.LessThan(Block(matureKey).boundsMax.y));
        Assert.That(Farming.IsMatureCrop(middle, Block(seedKey)), Is.False);
        Assert.That(middle.growsOn, Is.SameAs(Block("TilledDirt")));
        chance = middle.growthChance;
        try
        {
            middle.growthChance = 1f;
            typeof(VoxelTickManager).GetMethod("AttemptGrowth", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(ticking, new object[] { world.GetChunkByCoord(0, 0, 0), 3, 1, 3, middle });
        }
        finally { middle.growthChance = chance; }
        Assert.That(world.GetBlock(cell + Vector3Int.up), Is.SameAs(Block(matureKey)));
        Assert.That(Block(matureKey).cropHarvest.IsFood, Is.True);
        Assert.That(Block(matureKey).cropSeed, Is.SameAs(Block(seedKey)));
    }

    [TestCase("Grass")]
    [TestCase("Dirt")]
    [TestCase("Stone")]
    [TestCase("unloaded")]
    [TestCase("occupied")]
    public void SeedsCannotPlantOnUntilledUnloadedOrOccupiedSoil(string reason)
    {
        var cell = new Vector3Int(3, 0, 3);
        Put(cell, reason == "unloaded" || reason == "occupied" ? "TilledDirt" : reason);
        if (reason == "unloaded") cell = new Vector3Int(40, 0, 40);
        if (reason == "occupied") Worker(cell + Vector3Int.up);
        var seed = Slot("WheatSeeds");
        Assert.That(Farming.TryPlant(world, cell, seed, out string error), Is.False);
        Assert.That(error, Is.Not.Empty);
        Assert.That(seed.count, Is.EqualTo(1));
    }

    [TestCase("WheatSeeds", "WheatSprout", true)]
    [TestCase("CarrotSeeds", "CarrotSprout", true)]
    [TestCase("WheatSeeds", "WheatSprout", false)]
    [TestCase("CarrotSeeds", "CarrotSprout", false)]
    [TestCase("LettuceSeeds", "LettuceSprout", true)]
    [TestCase("LettuceSeeds", "LettuceSprout", false)]
    public void GrowZoneWorkerTillsGrassCollectsSeedsAndPlantsSelectedCrop(string seedKey, string plantKey, bool hasHoe)
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "Grass");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        if (hasHoe) farmer.inventory[0] = Slot("Hoe");
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil) { PlantSeed = Block(seedKey) };
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.True);
        var driver = (JobDriver)Field(farmer.JobTracker, "currentDriver");
        float tillingSeconds = hasHoe ? 1f : Farming.TillingWorkSeconds;
        driver.Execute(tillingSeconds - 0.25f);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("Grass")));
        Assert.That(farmer.CountItem(Block(seedKey)), Is.Zero);
        driver.Execute(0.25f);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("TilledDirt")));
        if (hasHoe) Assert.That(farmer.inventory[0].durability, Is.EqualTo(63));
        Assert.That(farmer.CountItem(Block(seedKey)), Is.EqualTo(1));
        driver.Execute(0.5f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block(plantKey)));
        Assert.That(farmer.CountItem(Block(seedKey)), Is.Zero);
        Assert.That(zone.IsDeleted, Is.False);
        var trackerState = farmer.JobTracker.CaptureState(new Dictionary<ColonyWorkOrder, int>());
        Assert.That(trackerState.active, Is.Null, "Automatic grow work is rediscovered from the saved zone.");
    }

    [Test]
    public void NewGrowZoneDefaultsToWheatAndStartsWithoutToolsOrSeeds()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "Grass");
        var farmer = Worker(new Vector3Int(2, 1, 3));
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil);
        farmer.AddZone(zone);
        Assert.That(zone.PlantSeed, Is.SameAs(Block("WheatSeeds")));
        Assert.That(StartGrowing(farmer), Is.True);
    }

    [Test]
    public void BrokenHoeFallsBackToHandTillingAndDoesNotConsumeTool()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "Grass");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.inventory[0] = Slot("Hoe");
        farmer.inventory[0].durability = 0;
        farmer.AddZone(new PawnZone(PawnZoneKind.Grow, soil, soil));
        Assert.That(StartGrowing(farmer), Is.True);
        var driver = (JobDriver)Field(farmer.JobTracker, "currentDriver");
        driver.Execute(1f);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("Grass")));
        driver.Execute(2f);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("TilledDirt")));
        Assert.That(farmer.inventory[0].block, Is.SameAs(Block("Hoe")));
        Assert.That(farmer.inventory[0].durability, Is.Zero);
        Assert.That(farmer.CountItem(Block("WheatSeeds")), Is.EqualTo(1));
    }

    [Test]
    public void HandTillingDirtWithoutSeedsPreparesSoilButCannotStartPlanting()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "Dirt");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.AddZone(new PawnZone(PawnZoneKind.Grow, soil, soil));
        Assert.That(StartGrowing(farmer), Is.True);
        var driver = (JobDriver)Field(farmer.JobTracker, "currentDriver");
        driver.Execute(Farming.TillingWorkSeconds);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("TilledDirt")));
        Assert.That(farmer.CountItem(Block("WheatSeeds")), Is.Zero);
        Set(farmer.JobTracker, "nextGrowPoll", 0f);
        Assert.That(StartGrowing(farmer), Is.False);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
    }

    [Test]
    public void GrowZonesSkipBlockedWrongSoilAndUnloadedTilesAndWaitForResources()
    {
        Put(new Vector3Int(2, 0, 2), "Grass");
        Put(new Vector3Int(3, 0, 2), "Stone");
        Put(new Vector3Int(4, 0, 2), "Dirt");
        Put(new Vector3Int(4, 1, 2), "Stone");
        var farmer = Worker(new Vector3Int(1, 1, 2));
        var zone = new PawnZone(PawnZoneKind.Grow, Vector3Int.zero, new Vector3Int(40, 0, 40))
            { PlantSeed = Block("WheatSeeds") };
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.True);
        Assert.That(((Job)Field(farmer.JobTracker, "currentJob")).TargetGrid, Is.EqualTo(new Vector3Int(2, 0, 2)));
        Assert.That((List<Vector3Int>)Field(zone, "growingTiles"), Is.EquivalentTo(new[] { new Vector3Int(2, 0, 2) }));
    }

    [Test]
    public void TwoFarmersDoNotClaimTheSameTileAndDeletingZoneStopsWork()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "Grass");
        var first = Worker(new Vector3Int(2, 1, 3));
        var second = Worker(new Vector3Int(4, 1, 3));
        first.inventory[0] = Slot("Hoe");
        second.inventory[0] = Slot("Hoe");
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil) { PlantSeed = Block("WheatSeeds") };
        first.AddZone(zone);
        second.AddZone(zone);
        Assert.That(StartGrowing(first), Is.True);
        Assert.That(StartGrowing(second), Is.False);
        zone.Delete();
        var driver = (JobDriver)Field(first.JobTracker, "currentDriver");
        driver.Execute(2f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("Grass")));
        Assert.That(first.inventory[0].durability, Is.EqualTo(64));
    }

    [TestCase("WheatCrop", "Wheat", "WheatSeeds", 1)]
    [TestCase("CarrotCrop", "Carrot", "CarrotSeeds", 1)]
    [TestCase("WheatSprout", "WheatSeeds", "WheatSeeds", 0)]
    [TestCase("CarrotSprout", "CarrotSeeds", "CarrotSeeds", 0)]
    [TestCase("WheatGrowing", "WheatSeeds", "WheatSeeds", 0)]
    [TestCase("CarrotGrowing", "CarrotSeeds", "CarrotSeeds", 0)]
    public void MiningCropsDropsHarvestAndLeavesTilledSoil(string crop, string food, string seed, int recoveredSeeds)
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, crop);
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        var driver = new JobDriver_Mine();
        driver.Bind(farmer, new Job(JobDef.Mine, soil + Vector3Int.up));
        ExpectDropLogs(Block(food));
        driver.Execute(2f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("TilledDirt")));
        Assert.That(farmer.CountItem(Block(seed)), Is.EqualTo(recoveredSeeds));
        var drops = Object.FindObjectsByType<VoxelItemDrop>(FindObjectsSortMode.None);
        Assert.That(drops, Has.Length.EqualTo(1));
        Assert.That(drops[0].blockData, Is.SameAs(Block(food)));
    }

    [Test]
    public void ChangingCropSelectionOrPausingDoesNotConsumeOldJobResources()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.inventory[0] = Slot("WheatSeeds");
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil) { PlantSeed = Block("WheatSeeds") };
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.True, "A hoe is not needed to plant already-tilled soil.");
        var driver = (JobDriver)Field(farmer.JobTracker, "currentDriver");
        driver.Execute(0f);
        Assert.That(farmer.inventory[0].count, Is.EqualTo(1));
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
        zone.PlantSeed = Block("CarrotSeeds");
        driver.Execute(1f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(farmer.inventory[0].count, Is.EqualTo(1));
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
    }

    [Test]
    public void GrowWorkerHarvestsMatureCropCollectsProduceAndReplants()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "WheatCrop");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.AddZone(new PawnZone(PawnZoneKind.Grow, soil, soil));
        Assert.That(StartGrowing(farmer), Is.True);
        var driver = (JobDriver)Field(farmer.JobTracker, "currentDriver");
        driver.Execute(0.75f);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block("WheatCrop")));
        driver.Execute(0.25f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil), Is.SameAs(Block("TilledDirt")));
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
        Assert.That(farmer.CountItem(Block("Wheat")), Is.EqualTo(1));
        Assert.That(farmer.CountItem(Block("WheatSeeds")), Is.EqualTo(1));
        Set(farmer.JobTracker, "nextGrowPoll", 0f);
        Assert.That(StartGrowing(farmer), Is.True);
        ((JobDriver)Field(farmer.JobTracker, "currentDriver")).Execute(0.5f);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block("WheatSprout")));
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void HarvestPolicyControlsMixedMaturityPlot(bool wait, bool starts)
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "WheatCrop");
        Put(soil + Vector3Int.right, "TilledDirt");
        Put(soil + Vector3Int.right + Vector3Int.up, "WheatSprout");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.AddZone(new PawnZone(PawnZoneKind.Grow, soil, soil + Vector3Int.right)
            { WaitForFullGrowth = wait });
        Assert.That(StartGrowing(farmer), Is.EqualTo(starts));
    }

    [Test]
    public void FullPlotBatchContinuesAfterFirstHarvestAndResetsForNextGrowth()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "WheatCrop");
        Put(soil + Vector3Int.right, "TilledDirt");
        Put(soil + Vector3Int.right + Vector3Int.up, "WheatCrop");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil + Vector3Int.right)
            { WaitForFullGrowth = true };
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.True);
        ((JobDriver)Field(farmer.JobTracker, "currentDriver")).Execute(1f);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
        Set(farmer.JobTracker, "nextGrowPoll", 0f);
        Assert.That(StartGrowing(farmer), Is.True);
        Assert.That(Field(Field(farmer.JobTracker, "currentJob"), "HarvestCrop"), Is.True);
        Assert.That(((Job)Field(farmer.JobTracker, "currentJob")).TargetGrid, Is.EqualTo(soil + Vector3Int.right));
        Set(farmer, "<LogicalGridPos>k__BackingField", new Vector3Int(4, 1, 2));
        ((JobDriver)Field(farmer.JobTracker, "currentDriver")).Execute(1f);
        Assert.That(world.GetBlock(soil + Vector3Int.right + Vector3Int.up), Is.Null);
        Assert.That(farmer.CountItem(Block("Wheat")), Is.EqualTo(2));
        typeof(PawnZone).GetMethod("RefreshHarvestBatch", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(zone, new object[] { world });
        Assert.That(Field(zone, "HarvestBatchActive"), Is.False);
        Put(soil + Vector3Int.up, "WheatCrop");
        typeof(PawnZone).GetMethod("RefreshHarvestBatch", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(zone, new object[] { world });
        Assert.That(Field(zone, "HarvestBatchActive"), Is.False, "The empty tile delays the next batch.");
    }

    [Test]
    public void FullPlotStartsHarvestWhenLastCropMatures()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "CarrotCrop");
        Put(soil + Vector3Int.right, "TilledDirt");
        Put(soil + Vector3Int.right + Vector3Int.up, "CarrotGrowing");
        Put(soil + Vector3Int.left, "Dirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.AddZone(new PawnZone(PawnZoneKind.Grow, soil, soil + Vector3Int.right)
            { PlantSeed = Block("CarrotSeeds"), WaitForFullGrowth = true });
        Assert.That(StartGrowing(farmer), Is.False);
        Put(soil + Vector3Int.right + Vector3Int.up, "CarrotCrop");
        Set(farmer.JobTracker, "nextGrowPoll", 0f);
        Assert.That(StartGrowing(farmer), Is.True);
        ((JobDriver)Field(farmer.JobTracker, "currentDriver")).Execute(1f);
        Assert.That(farmer.CountItem(Block("Carrot")), Is.EqualTo(1));
        Assert.That(farmer.CountItem(Block("CarrotSeeds")), Is.EqualTo(1));
    }

    [Test]
    public void HarvestOverflowDropsProduceAndSeedsAndCannotHarvestTwice()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "WheatCrop");
        var inventory = new[] { Slot("Stone", 64) };
        ExpectDropLogs(Block("Wheat"));
        ExpectDropLogs(Block("WheatSeeds"));
        Assert.That(Farming.TryHarvest(world, soil, Block("WheatSeeds"), inventory, out var error), Is.True, error);
        var drops = Object.FindObjectsByType<VoxelItemDrop>(FindObjectsSortMode.None);
        Assert.That(drops, Has.Length.EqualTo(2));
        Assert.That(Farming.TryHarvest(world, soil, Block("WheatSeeds"), inventory, out error), Is.False);
        Assert.That(Object.FindObjectsByType<VoxelItemDrop>(FindObjectsSortMode.None), Has.Length.EqualTo(2));
        Assert.That(inventory[0].count, Is.EqualTo(64));
    }

    [Test]
    public void HarvestClaimIsExclusiveAndChangingPolicyCancelsPrematureHarvest()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "WheatCrop");
        Put(soil + Vector3Int.right, "TilledDirt");
        Put(soil + Vector3Int.right + Vector3Int.up, "WheatSprout");
        var first = Worker(soil + Vector3Int.left + Vector3Int.up);
        var second = Worker(new Vector3Int(3, 1, 2));
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil + Vector3Int.right);
        first.AddZone(zone);
        second.AddZone(zone);
        Assert.That(StartGrowing(first), Is.True);
        Assert.That(StartGrowing(second), Is.False);
        zone.WaitForFullGrowth = true;
        var driver = (JobDriver)Field(first.JobTracker, "currentDriver");
        driver.Execute(1f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block("WheatCrop")));
        Assert.That(first.CountItem(Block("Wheat")), Is.Zero);
    }

    [TestCase("WheatSprout")]
    [TestCase("CarrotCrop")]
    [TestCase("WheatGrowing")]
    public void HarvestRejectsImmatureOrDifferentCropWithoutAwardingItems(string crop)
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, crop);
        var inventory = new[] { new InventorySlot(), new InventorySlot() };
        Assert.That(Farming.TryHarvest(world, soil, Block("WheatSeeds"), inventory, out var error), Is.False);
        Assert.That(error, Is.Not.Empty);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block(crop)));
        Assert.That(inventory[0].IsEmpty, Is.True);
    }

    [Test]
    public void CropGrowthWaitsWhenRequiredSoilIsMissing()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "Dirt");
        Put(soil + Vector3Int.up, "WheatSprout");
        var ticking = root.AddComponent<VoxelTickManager>();
        ticking.world = world;
        var plant = Block("WheatSprout");
        float chance = plant.growthChance;
        try
        {
            plant.growthChance = 1f;
            typeof(VoxelTickManager).GetMethod("AttemptGrowth", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(ticking, new object[] { world.GetChunkByCoord(0, 0, 0), 3, 1, 3, plant });
        }
        finally { plant.growthChance = chance; }
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(plant));
    }

    [Test]
    public void GrowZoneCropChoiceToolsSeedsAndCropsSurviveWorldSaveRoundTrip()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "CarrotGrowing");
        var farmer = Worker(new Vector3Int(2, 1, 3));
        farmer.inventory[0] = Slot("Hoe");
        farmer.inventory[0].durability = 17;
        farmer.inventory[1] = Slot("CarrotSeeds", 9);
        var savedZone = new PawnZone(PawnZoneKind.Grow, soil, soil)
            { PlantSeed = Block("CarrotSeeds"), WaitForFullGrowth = true };
        Set(savedZone, "HarvestBatchActive", true);
        farmer.AddZone(savedZone);
        var path = Path.GetTempFileName();
        try
        {
            typeof(VoxelWorld).GetMethod("WriteWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            var spawner = root.AddComponent<PawnSpawner>();
            spawner.pawnPrefab = farmer.gameObject;
            PawnSpawner.Instance = spawner;
            typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(world, new object[] { path });
            var snapshot = (ColonySave)Field(world, "pendingColonyRestore");
            snapshot.Validate();
            Assert.That(snapshot.zones, Has.Count.EqualTo(1));
            var zone = snapshot.zones[0].Restore();
            Assert.That(zone.kind, Is.EqualTo(PawnZoneKind.Grow));
            Assert.That(zone.PlantSeed, Is.SameAs(Block("CarrotSeeds")));
            Assert.That(zone.WaitForFullGrowth, Is.True);
            Assert.That(Field(zone, "HarvestBatchActive"), Is.True);
            Assert.That(zone.TintEdgesOnly, Is.True);
            Assert.That(snapshot.pawns[0].inventory[0].block, Is.EqualTo("Hoe"));
            Assert.That(snapshot.pawns[0].inventory[0].durability, Is.EqualTo(17));
            Assert.That(snapshot.pawns[0].inventory[1].count, Is.EqualTo(9));
            var restoredData = ((Dictionary<Vector3Int, Chunk.ChunkSaveData>)Field(world, "savedChunkData"))[Vector3Int.zero];
            world.GetChunkByCoord(0, 0, 0).LoadSaveData(restoredData);
            Assert.That(world.GetBlock(soil), Is.SameAs(Block("TilledDirt")));
            Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block("CarrotGrowing")));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void PartiallyGrownTileDelaysFullPlotHarvestAndRemainsDiscoverable()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "WheatCrop");
        Put(soil + Vector3Int.right, "TilledDirt");
        Put(soil + Vector3Int.right + Vector3Int.up, "WheatGrowing");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil + Vector3Int.right)
            { WaitForFullGrowth = true };
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.False);
        Assert.That((List<Vector3Int>)Field(zone, "growingTiles"),
            Is.EquivalentTo(new[] { soil, soil + Vector3Int.right }));
    }

    [TestCase("Wheat", 2)]
    [TestCase("Carrot", 3)]
    [TestCase("Lettuce", 4)]
    public void RawCropsAreWeakFoodWithoutSaturationOrDrainBonuses(string key, int hunger)
    {
        var food = Block(key);
        Assert.That(food.IsFood, Is.True);
        Assert.That(food.hungerRestored, Is.EqualTo(hunger));
        Assert.That(food.hungerSaturationBonus, Is.Zero);
        Assert.That(food.hungerDrainDuration, Is.Zero);
        Assert.That(food.hungerDrainMultiplier, Is.EqualTo(1f));
    }

    [Test]
    public void HoeRecipeAndAllFarmingAssetsAreRegistered()
    {
        Assert.That(Block("Hoe").toolType, Is.EqualTo(ToolType.Hoe));
        Assert.That(Block("Hoe").CanPlace, Is.False);
        var recipe = CraftingRecipe.Resolve("StoneHoe");
        Assert.That(recipe.output, Is.SameAs(Block("Hoe")));
        Assert.That(recipe.IsValid(out _), Is.True);
        foreach (string key in new[] { "WheatSeeds", "CarrotSeeds", "LettuceSeeds" })
        {
            var seed = Block(key);
            Assert.That(seed.CanPlace, Is.False);
            Assert.That(seed.seedPlant.growsOn, Is.SameAs(Block("TilledDirt")));
            Assert.That(manager.GetBlockId(seed.seedPlant), Is.Not.Zero);
            Assert.That(manager.GetBlockId(seed.seedPlant.growsIntoBlock), Is.Not.Zero);
        }
    }

    [TestCase(0, "WheatSeeds", "WheatSprout")]
    [TestCase(1, "CarrotSeeds", "CarrotSprout")]
    [TestCase(2, "LettuceSeeds", "LettuceSprout")]
    public void MixedZonePlantsEachSelectedCropAcrossColumns(int offset, string seedKey, string plantKey)
    {
        var min = new Vector3Int(3, 0, 3);
        var soil = min + Vector3Int.right * offset;
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.back, "Dirt");
        var farmer = Worker(soil + Vector3Int.back + Vector3Int.up);
        farmer.inventory[0] = Slot("WheatSeeds");
        farmer.inventory[1] = Slot("CarrotSeeds");
        farmer.inventory[2] = Slot("LettuceSeeds");
        var zone = new PawnZone(PawnZoneKind.Grow, min, min + Vector3Int.right * 2);
        zone.SetPlantSeeds(new[] { Block("WheatSeeds"), Block("CarrotSeeds"), Block("LettuceSeeds") });
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.True);
        Assert.That(((Job)Field(farmer.JobTracker, "currentJob")).BlockToPlace, Is.SameAs(Block(seedKey)));
        ((JobDriver)Field(farmer.JobTracker, "currentDriver")).Execute(0.5f);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.SameAs(Block(plantKey)));
        Assert.That(farmer.CountItem(Block(seedKey)), Is.Zero);
    }

    [Test]
    public void MixedZoneUsesAvailableSeedsAndDeselectingCancelsOnlyRemovedCrop()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        farmer.inventory[0] = Slot("LettuceSeeds");
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil);
        zone.SetSeedSelected(Block("LettuceSeeds"), true);
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.True);
        Assert.That(((Job)Field(farmer.JobTracker, "currentJob")).BlockToPlace, Is.SameAs(Block("LettuceSeeds")));
        zone.SetSeedSelected(Block("LettuceSeeds"), false);
        var driver = (JobDriver)Field(farmer.JobTracker, "currentDriver");
        driver.Execute(1f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(world.GetBlock(soil + Vector3Int.up), Is.Null);
        Assert.That(farmer.CountItem(Block("LettuceSeeds")), Is.EqualTo(1));
        zone.SetSeedSelected(Block("WheatSeeds"), false);
        Assert.That(zone.PlantSeeds, Is.Empty);
    }

    [Test]
    public void MixedHarvestWaitsForEveryCropAndRecoversTheHarvestedCropsOwnSeed()
    {
        var soil = new Vector3Int(3, 0, 3);
        Put(soil, "TilledDirt");
        Put(soil + Vector3Int.up, "LettuceCrop");
        Put(soil + Vector3Int.right, "TilledDirt");
        Put(soil + Vector3Int.right + Vector3Int.up, "CarrotGrowing");
        var farmer = Worker(soil + Vector3Int.left + Vector3Int.up);
        var zone = new PawnZone(PawnZoneKind.Grow, soil, soil + Vector3Int.right)
            { WaitForFullGrowth = true };
        zone.SetPlantSeeds(new[] { Block("CarrotSeeds"), Block("LettuceSeeds") });
        farmer.AddZone(zone);
        Assert.That(StartGrowing(farmer), Is.False);
        Put(soil + Vector3Int.right + Vector3Int.up, "CarrotCrop");
        Set(farmer.JobTracker, "nextGrowPoll", 0f);
        Assert.That(StartGrowing(farmer), Is.True);
        ((JobDriver)Field(farmer.JobTracker, "currentDriver")).Execute(1f);
        Assert.That(farmer.CountItem(Block("Lettuce")), Is.EqualTo(1));
        Assert.That(farmer.CountItem(Block("LettuceSeeds")), Is.EqualTo(1));
        Assert.That(farmer.CountItem(Block("CarrotSeeds")), Is.Zero);
        Assert.That(Field(zone, "HarvestBatchActive"), Is.True);
    }

    [Test]
    public void CropSelectionsRoundTripAndLegacySingleCropSavesStillRestore()
    {
        var zone = new PawnZone(PawnZoneKind.Grow, Vector3Int.zero, Vector3Int.one)
            { WaitForFullGrowth = true };
        zone.SetPlantSeeds(new[] { Block("WheatSeeds"), Block("LettuceSeeds") });
        Set(zone, "HarvestBatchActive", true);
        var save = new ColonySave();
        save.CaptureZone(zone, new Dictionary<PawnZone, int>());
        var restored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save));
        restored.Validate();
        Assert.That(restored.zones[0].Restore().PlantSeeds, Is.EqualTo(zone.PlantSeeds));
        Assert.That(Field(restored.zones[0].Restore(), "HarvestBatchActive"), Is.True);
        var legacy = JsonUtility.FromJson<ColonySave.ZoneState>(
            "{\"kind\":6,\"plantSeed\":\"CarrotSeeds\"}");
        Assert.That(legacy.Restore().PlantSeeds, Is.EqualTo(new[] { Block("CarrotSeeds") }));
        zone.SetPlantSeeds(System.Array.Empty<BlockData>());
        save = new ColonySave();
        save.CaptureZone(zone, new Dictionary<PawnZone, int>());
        restored = JsonUtility.FromJson<ColonySave>(JsonUtility.ToJson(save));
        restored.Validate();
        Assert.That(restored.zones[0].Restore().PlantSeeds, Is.Empty);
        restored.zones[0].plantSeeds = new[] { "LettuceSeeds", "LettuceSeeds" };
        Assert.Throws<InvalidDataException>(() => restored.Validate());
    }

    [TestCase("Bread", "Wheat", "CraftingStation")]
    [TestCase("RoastedCarrot", "Carrot", "Campfire")]
    [TestCase("RoastedJackrabbitMeat", "JackrabbitMeat", "Campfire")]
    [TestCase("RoastedWhiteTailedDeerMeat", "WhiteTailedDeerMeat", "Campfire")]
    [TestCase("RoastedBighornSheepMeat", "BighornSheepMeat", "Campfire")]
    public void FoodRecipesRequireCorrectStationAndCraftEdibleOutputs(string recipeKey, string inputKey, string stationKey)
    {
        var recipe = CraftingRecipe.Resolve(recipeKey);
        var station = Block(stationKey);
        Assert.That(recipe.CanCraftAt(station), Is.True);
        Assert.That(recipe.CanCraftAt(Block(stationKey == "Campfire" ? "CraftingStation" : "Campfire")), Is.False);
        Assert.That(recipe.CanCraftAt(null), Is.False);
        Assert.That(recipe.output.IsFood, Is.True);
        Assert.That(recipe.output.CanPlace, Is.False);
        Assert.That(recipe.output.hungerRestored, Is.GreaterThan(Block(inputKey).hungerRestored));
        var cell = new Vector3Int(3, 1, 3);
        Put(cell, stationKey);
        var farmer = Worker(cell + Vector3Int.left);
        farmer.inventory[0] = Slot(inputKey, recipe.ingredients[0].count);
        var job = new Job(JobDef.Craft, cell);
        Set(job, "Recipe", recipe);
        Set(job, "CraftStation", station);
        var driver = (JobDriver)System.Activator.CreateInstance(typeof(Pawn).Assembly.GetType("JobDriver_Craft"), true);
        driver.Bind(farmer, job);
        driver.Execute(recipe.craftSeconds);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(farmer.CountItem(Block(inputKey)), Is.Zero);
        Assert.That(farmer.CountItem(recipe.output), Is.EqualTo(recipe.outputCount));
    }

    [Test]
    public void CookingAtTableIsRejectedWithoutConsumingIngredients()
    {
        var cell = new Vector3Int(3, 1, 3);
        Put(cell, "CraftingStation");
        var farmer = Worker(cell + Vector3Int.left);
        farmer.inventory[0] = Slot("Carrot");
        var job = new Job(JobDef.Craft, cell);
        Set(job, "Recipe", CraftingRecipe.Resolve("RoastedCarrot"));
        Set(job, "CraftStation", Block("CraftingStation"));
        var driver = (JobDriver)System.Activator.CreateInstance(typeof(Pawn).Assembly.GetType("JobDriver_Craft"), true);
        driver.Bind(farmer, job);
        LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("station or recipe is invalid"));
        driver.Execute(10f);
        Assert.That(driver.IsFinished, Is.True);
        Assert.That(farmer.CountItem(Block("Carrot")), Is.EqualTo(1));
        Assert.That(farmer.CountItem(Block("RoastedCarrot")), Is.Zero);
    }

    [TestCase("CampfireOak", "OakWood")]
    [TestCase("CampfireSpruce", "SpruceWood")]
    public void CampfireCanBeHandCraftedAndHasValidLitModel(string recipeKey, string logKey)
    {
        var recipe = CraftingRecipe.Resolve(recipeKey);
        Assert.That(recipe.CanCraftAt(null), Is.True);
        Assert.That(recipe.RequiredItems()[Block(logKey)], Is.EqualTo(3));
        Assert.That(recipe.RequiredItems()[Block("Stone")], Is.EqualTo(3));
        Assert.That(recipe.output, Is.SameAs(Block("Campfire")));
        Assert.That(recipe.output.CanPlace, Is.True);
        Assert.That(recipe.output.lightIntensity, Is.EqualTo(10));
        Assert.That(recipe.output.voxelModel.TryGetResolution(out int resolution, out string error), Is.True, error);
        Assert.That(resolution, Is.EqualTo(3));
        foreach (var existing in CraftingRecipe.LoadAll())
            if (existing.tier > 0 && existing.stationType == CraftingStationType.CraftingTable)
                Assert.That(existing.CanCraftAt(Block("Campfire")), Is.False);
    }
}
