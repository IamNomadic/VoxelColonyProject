using System;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

public class WorldLibraryTests
{
    private string root;
    private WorldLibrary library;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Application.temporaryCachePath, "world-library-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        library = new WorldLibrary(root);
        WorldSession.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        WorldSession.Clear();
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    [Test]
    public void CreatedWorldsHaveSeparatePersistentSlotsAndSafeNames()
    {
        WorldSlot first = library.CreateWorld("../First World");
        WorldSlot second = library.CreateWorld("Second World");
        Assert.That(first.savePath, Is.Not.EqualTo(second.savePath));
        Assert.That(Path.GetDirectoryName(first.savePath), Does.StartWith(Path.Combine(root, "Worlds")));
        Assert.That(library.ListWorlds(), Has.Count.EqualTo(2));
        Assert.Throws<ArgumentException>(() => library.CreateWorld("  second world  "));
        Assert.Throws<ArgumentException>(() => library.CreateWorld(" "));
    }

    [Test]
    public void WorldSaveWritesOnlySelectedSlotAndPersistsSavedStatus()
    {
        WorldSlot first = library.CreateWorld("First");
        WorldSlot second = library.CreateWorld("Second");
        var rootObject = new GameObject("World save test");
        rootObject.SetActive(false);
        try
        {
            var world = rootObject.AddComponent<VoxelWorld>();
            FieldInfo seed = typeof(VoxelWorld).GetField("seedOffset", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo read =
                typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.NonPublic | BindingFlags.Instance);
            seed.SetValue(world, 123);
            WorldSession.Select(first);
            Assert.That(world.TrySaveWorld(out string message), Is.True, message);
            Assert.That(File.Exists(first.savePath), Is.True);
            Assert.That(File.Exists(second.savePath), Is.False);
            Assert.That(library.ListWorlds().Find(slot => slot.id == first.id).hasBeenSaved, Is.True);
            Assert.That(library.ListWorlds().Find(slot => slot.id == second.id).hasBeenSaved, Is.False);

            WorldSession.Select(second);
            seed.SetValue(world, 456);
            Assert.That(world.TrySaveWorld(out message), Is.True, message);
            Assert.That(File.Exists(second.savePath), Is.True);
            Assert.That(File.Exists(first.savePath), Is.True);
            read.Invoke(world, new object[] { first.savePath });
            Assert.That(seed.GetValue(world), Is.EqualTo(123));
            read.Invoke(world, new object[] { second.savePath });
            Assert.That(seed.GetValue(world), Is.EqualTo(456));
        }
        finally
        {
            Object.DestroyImmediate(rootObject);
        }
    }

    [Test]
    public void RecreatedWorldKeepsSeedAcrossReloadAndDoesNotChangeOriginal()
    {
        WorldSlot original = library.CreateWorld("Original");
        using (var writer = new BinaryWriter(File.Create(original.savePath)))
        {
            writer.Write(12.5f);
            writer.Write(999f);
            writer.Write(31415);
        }

        byte[] source = File.ReadAllBytes(original.savePath);
        WorldSeed seed = WorldLibrary.ReadWorldSeed(original);
        WorldSlot recreated = library.CreateWorld("Recreated", seed);
        WorldSlot reloaded = library.ListWorlds().Find(slot => slot.id == recreated.id);
        Assert.That(reloaded.hasInitialSeed, Is.True);
        Assert.That(reloaded.initialWarp, Is.EqualTo(12.5f));
        Assert.That(reloaded.initialBiome, Is.EqualTo(999f));
        Assert.That(reloaded.initialSeed, Is.EqualTo(31415));
        Assert.That(File.Exists(reloaded.savePath), Is.False);
        Assert.That(File.ReadAllBytes(original.savePath), Is.EqualTo(source));
        WorldSeed pending = WorldLibrary.ReadWorldSeed(reloaded);
        Assert.That(pending.seed, Is.EqualTo(31415));
        reloaded.hasBeenSaved = true;
        Assert.Throws<InvalidDataException>(() => WorldLibrary.ReadWorldSeed(reloaded));
    }

    [Test]
    public void RecreateRejectsMissingOrTruncatedSeeds()
    {
        WorldSlot slot = library.CreateWorld("Original");
        Assert.Throws<InvalidDataException>(() => WorldLibrary.ReadWorldSeed(slot));
        File.WriteAllBytes(slot.savePath, new byte[] { 1, 2, 3 });
        Assert.Throws<EndOfStreamException>(() => WorldLibrary.ReadWorldSeed(slot));
    }

    [Test]
    public void SaveFailureDoesNotMarkWorldSaved()
    {
        WorldSlot slot = library.CreateWorld("First");
        var rootObject = new GameObject("World save failure test");
        rootObject.SetActive(false);
        try
        {
            var world = rootObject.AddComponent<VoxelWorld>();
            typeof(VoxelWorld).GetField("spawnPending", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(world, true);
            WorldSession.Select(slot);
            Assert.That(world.TrySaveWorld(out string message), Is.False);
            Assert.That(message, Does.Contain("finish loading"));
            Assert.That(File.Exists(slot.savePath), Is.False);
            Assert.That(library.ListWorlds()[0].hasBeenSaved, Is.False);
        }
        finally
        {
            Object.DestroyImmediate(rootObject);
        }
    }

    [Test]
    public void PendingInitialSpawnSurvivesSaveAndReloadWithoutRevivingCompletedColonies()
    {
        WorldSlot slot = library.CreateWorld("Pending pawns");
        var rootObject = new GameObject("Pending pawn save test");
        var prefab = new GameObject("Pawn template");
        rootObject.SetActive(false);
        prefab.SetActive(false);
        PawnSpawner previousSpawner = PawnSpawner.Instance;
        try
        {
            var world = rootObject.AddComponent<VoxelWorld>();
            var spawner = rootObject.AddComponent<PawnSpawner>();
            prefab.AddComponent<Pawn>();
            spawner.pawnPrefab = prefab;
            PawnSpawner.Instance = spawner;
            var pending = typeof(PawnSpawner).GetField("<InitialPawnsPending>k__BackingField",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var read = typeof(VoxelWorld).GetMethod("ReadWorldSave", BindingFlags.NonPublic | BindingFlags.Instance);
            var restore =
                typeof(VoxelWorld).GetField("pendingColonyRestore", BindingFlags.NonPublic | BindingFlags.Instance);
            WorldSession.Select(slot);

            pending.SetValue(spawner, true);
            Assert.That(world.TrySaveWorld(out string message), Is.True, message);
            pending.SetValue(spawner, false);
            read.Invoke(world, new object[] { slot.savePath });
            Assert.That(((ColonySave)restore.GetValue(world)).initialPawnsPending, Is.True);

            Assert.That(world.TrySaveWorld(out message), Is.True, message);
            read.Invoke(world, new object[] { slot.savePath });
            Assert.That(((ColonySave)restore.GetValue(world)).initialPawnsPending, Is.False);
            Assert.That(JsonUtility.FromJson<ColonySave>("{}").initialPawnsPending, Is.False);
        }
        finally
        {
            PawnSpawner.Instance = previousSpawner;
            Object.DestroyImmediate(rootObject);
            Object.DestroyImmediate(prefab);
        }
    }

    [Test]
    public void ArrivalMilestoneRemembersItemsWalkingAndDayAcrossSaves()
    {
        var rootObject = new GameObject("Arrival test");
        rootObject.SetActive(false);
        var item = ScriptableObject.CreateInstance<BlockData>();
        PawnSpawner previousSpawner = PawnSpawner.Instance;
        try
        {
            var world = rootObject.AddComponent<VoxelWorld>();
            var spawner = rootObject.AddComponent<PawnSpawner>();
            PawnSpawner.Instance = spawner;
            var controller = rootObject.AddComponent<GameModeController>();
            world.player = rootObject.transform;
            controller.inventory[0] = new InventorySlot { block = item, count = 3 };
            spawner.maxColonists = 0;
            spawner.arrivalRules = new[]
            {
                new PawnSpawner.ArrivalRule
                {
                    id = "supplies", requireItem = true, item = item, itemCount = 3,
                    requireDays = true, days = 2, requireWalkingDistance = true, walkingDistance = 10
                }
            };
            spawner.RestoreArrivalState(null, 0, world);
            var tick = typeof(PawnSpawner).GetMethod("TickArrivals", BindingFlags.NonPublic | BindingFlags.Instance);
            tick.Invoke(spawner, new object[] { 0f });
            Assert.That(spawner.CaptureArrivalState().observedItems, Does.Contain("supplies"));
            controller.inventory[0].Clear();
            spawner.RecordWalkingDistance(10);

            var snapshot = ColonySave.Capture(world, null);
            snapshot.pawnArrivals = JsonUtility.FromJson<PawnSpawner.ArrivalState>(
                JsonUtility.ToJson(snapshot.pawnArrivals));
            spawner.RestoreArrivalState(snapshot.pawnArrivals, 0, world);
            tick.Invoke(spawner, new object[] { world.SecondsPerDay });
            Assert.That(spawner.CaptureArrivalState().pendingRules, Is.Empty);
            tick.Invoke(spawner, new object[] { 2 * world.SecondsPerDay });
            var state = spawner.CaptureArrivalState();
            Assert.That(state.walkingDistance, Is.EqualTo(10));
            Assert.That(state.pendingRules, Has.Count.EqualTo(1));
            Assert.That(state.pendingRules[0].remaining, Is.EqualTo(1));
            Assert.That(state.lastDailyInterval, Is.EqualTo(2));
            Assert.That(state.completedRules, Is.Empty);
            var reloaded = JsonUtility.FromJson<PawnSpawner.ArrivalState>(JsonUtility.ToJson(state));
            Assert.That(reloaded.pendingRules[0].id, Is.EqualTo("supplies"));
            Assert.That(reloaded.pendingRules[0].remaining, Is.EqualTo(1));
            reloaded.pendingRules.Clear();
            reloaded.completedRules.Add("supplies");
            spawner.RestoreArrivalState(reloaded, 2 * world.SecondsPerDay, world);
            tick.Invoke(spawner, new object[] { 3 * world.SecondsPerDay });
            Assert.That(spawner.CaptureArrivalState().pendingRules, Is.Empty);
        }
        finally
        {
            PawnSpawner.Instance = previousSpawner;
            Object.DestroyImmediate(rootObject);
            Object.DestroyImmediate(item);
        }
    }

    [Test]
    public void LegacyArrivalStateStartsAtCurrentDayWithoutRetroactiveDailySpawns()
    {
        var rootObject = new GameObject("Arrival legacy test");
        rootObject.SetActive(false);
        try
        {
            var world = rootObject.AddComponent<VoxelWorld>();
            var spawner = rootObject.AddComponent<PawnSpawner>();
            spawner.daysBetweenArrivals = 2;
            spawner.RestoreArrivalState(null, world.SecondsPerDay * 7, world);
            Assert.That(spawner.CaptureArrivalState().lastDailyInterval, Is.EqualTo(3));
        }
        finally
        {
            Object.DestroyImmediate(rootObject);
        }
    }

    [Test]
    public void BiomeDiscoveryIsRememberedAfterLeavingAndReloading()
    {
        var rootObject = new GameObject("Biome arrival test");
        rootObject.SetActive(false);
        var biome = ScriptableObject.CreateInstance<VoxelBiomeSO>();
        try
        {
            var world = rootObject.AddComponent<VoxelWorld>();
            world.biomes = new[] { biome };
            world.player = rootObject.transform;
            var spawner = rootObject.AddComponent<PawnSpawner>();
            spawner.maxColonists = 0;
            spawner.arrivalRules = new[]
            {
                new PawnSpawner.ArrivalRule
                {
                    id = "discovery", requireBiome = true, biome = biome,
                    requireDays = true, days = 1
                }
            };
            spawner.RestoreArrivalState(null, 0, world);
            var tick = typeof(PawnSpawner).GetMethod("TickArrivals", BindingFlags.NonPublic | BindingFlags.Instance);
            tick.Invoke(spawner, new object[] { 0f });
            Assert.That(spawner.CaptureArrivalState().discoveredBiomes, Is.Empty);

            typeof(VoxelWorld).GetMethod("CreateChunkObject", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(world, new object[] { Vector3Int.zero });
            tick.Invoke(spawner, new object[] { 0f });
            var state = JsonUtility.FromJson<PawnSpawner.ArrivalState>(
                JsonUtility.ToJson(spawner.CaptureArrivalState()));
            Assert.That(state.discoveredBiomes, Does.Contain("discovery"));
            world.player.position = new Vector3(world.ChunkSize * 2, 0, 0);
            spawner.RestoreArrivalState(state, 0, world);
            tick.Invoke(spawner, new object[] { world.SecondsPerDay });
            Assert.That(spawner.CaptureArrivalState().pendingRules[0].id, Is.EqualTo("discovery"));
        }
        finally
        {
            Object.DestroyImmediate(rootObject);
            Object.DestroyImmediate(biome);
        }
    }

    [Test]
    public void LegacySavesAppearWithoutBeingMoved()
    {
        string legacy = Path.Combine(root, "World1.chunk8.save");
        File.WriteAllText(legacy, "legacy");
        File.WriteAllText(Path.Combine(root, "World10.save"), "unrelated");
        var worlds = library.ListWorlds();
        Assert.That(worlds, Has.Count.EqualTo(1));
        Assert.That(worlds[0].legacy, Is.True);
        Assert.That(worlds[0].savePath, Is.EqualTo(legacy));
        Assert.That(File.ReadAllText(legacy), Is.EqualTo("legacy"));
    }

    [Test]
    public void DeleteRemovesOnlySelectedWorldAndItsScreenshot()
    {
        WorldSlot first = library.CreateWorld("First");
        WorldSlot second = library.CreateWorld("Second");
        File.WriteAllText(first.savePath, "first");
        File.WriteAllText(WorldLibrary.ThumbnailPath(first), "image");
        File.WriteAllText(second.savePath, "second");
        File.WriteAllText(WorldLibrary.ThumbnailPath(second), "other image");
        library.DeleteWorld(first);
        Assert.That(Directory.Exists(Path.GetDirectoryName(first.savePath)), Is.False);
        Assert.That(File.ReadAllText(second.savePath), Is.EqualTo("second"));
        Assert.That(File.ReadAllText(WorldLibrary.ThumbnailPath(second)), Is.EqualTo("other image"));
        Assert.That(library.ListWorlds(), Has.Count.EqualTo(1));
    }

    [Test]
    public void DeleteLegacyWorldPreservesOtherSaves()
    {
        string first = Path.Combine(root, "World1.chunk8.save");
        string second = Path.Combine(root, "World1.save");
        File.WriteAllText(first, "first");
        File.WriteAllText(first + ".png", "image");
        File.WriteAllText(second, "second");
        WorldSlot slot = library.ListWorlds().Find(item => item.savePath == first);
        library.DeleteWorld(slot);
        Assert.That(File.Exists(first), Is.False);
        Assert.That(File.Exists(first + ".png"), Is.False);
        Assert.That(File.ReadAllText(second), Is.EqualTo("second"));
    }

    [Test]
    public void DeleteRejectsUnexpectedContentsAndForgedPathsWithoutDeletingData()
    {
        WorldSlot slot = library.CreateWorld("First");
        File.WriteAllText(slot.savePath, "save");
        string extra = Path.Combine(Path.GetDirectoryName(slot.savePath), "important.txt");
        File.WriteAllText(extra, "keep");
        Assert.Throws<IOException>(() => library.DeleteWorld(slot));
        Assert.That(File.ReadAllText(slot.savePath), Is.EqualTo("save"));
        File.Delete(extra);

        slot.savePath = Path.Combine(root, "other.save");
        File.WriteAllText(slot.savePath, "keep");
        Assert.Throws<ArgumentException>(() => library.DeleteWorld(slot));
        Assert.That(File.ReadAllText(slot.savePath), Is.EqualTo("keep"));
    }

    [Test]
    public void DeleteRejectsActiveWorld()
    {
        WorldSlot slot = library.CreateWorld("First");
        WorldSession.Select(slot);
        Assert.Throws<InvalidOperationException>(() => library.DeleteWorld(slot));
        WorldSlot listed = library.ListWorlds()[0];
        Assert.Throws<InvalidOperationException>(() => library.DeleteWorld(listed));
        Assert.That(File.Exists(slot.metadataPath), Is.True);
    }
}