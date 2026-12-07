using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

[Serializable]
public sealed class ColonySave
{
    public const int FormatMarker = -1;
    public const int Version = 9;
    public List<PawnState> pawns = new List<PawnState>();
    public List<Vector2Int> preySpawnColumns = new List<Vector2Int>();
    public List<ZoneState> zones = new List<ZoneState>();
    public List<OrderState> orders = new List<OrderState>();
    public List<DropState> drops = new List<DropState>();
    public List<CraftingBillState> craftingBills = new List<CraftingBillState>();
    public PlayerState player;
    public bool hasPlayer;
    public bool initialPawnsPending;
    public PawnSpawner.ArrivalState pawnArrivals;
    public string[] terrainBlockKeys;
    public float simulationTime;
    public SimulationClock.Speed speed;

    [Serializable]
    public sealed class Item
    {
        public string block;
        public int count, durability;

        public static Item Capture(InventorySlot slot) => new Item
        {
            block = Key(slot.block), count = slot.count, durability = slot.durability
        };

        public InventorySlot Restore() => new InventorySlot
            { block = Block(block), count = count, durability = durability };
    }

    [Serializable]
    public sealed class Vitals
    {
        public int health, maxHealth, hunger, maxHunger, hungerInterval;
        public float hungerTimer, invulnerability, invulnerabilityDuration;
        public float hungerSaturationSeconds, hungerDrainSeconds, hungerDrainMultiplier;
        public bool dead, targetable;
    }

    [Serializable]
    public sealed class PlayerState
    {
        public Vector3 position;
        public Quaternion look;
        public int mode, slot, possessed;
        public bool emptyHandSelected;
        public Item[] inventory;
        public Item cursorItem;
        public Vitals vitals;
    }

    [Serializable]
    public sealed class PawnState
    {
        public int id;
        public string name;
        public string displayName;
        public Color uiColor;
        public PreySex preySex;
        public PreySpecies preySpecies;
        public int manualHunter;
        public bool waitingForSpawnGround;
        public float breedingCooldownSeconds;
        public Vector3 position, moveFrom, moveTo;
        public Quaternion rotation;
        public Vector3Int grid, yieldTarget;
        public bool moving, yieldRequested, returnHome, collectVisible;
        public bool hasCurrentIdleAndPickupDefaults;
        public bool hasPathBuildingSetting, buildPaths;
        public bool hasAutoEatSetting;
        public int autoEatHungerPercent;
        public float moveProgress;
        public MiningPickupMode miningPickup;
        public Item[] inventory;
        public Vitals vitals;
        public List<int> zones = new List<int>();
        public TrackerState jobs;
    }

    [Serializable]
    public sealed class TreeGroupState
    {
        public List<Vector3Int> cells = new List<Vector3Int>();
    }

    [Serializable]
    public sealed class ZoneState
    {
        public int id;
        public string name;
        public PawnZoneKind kind;
        public string plantSeed;
        public string[] plantSeeds;

        public string[] SeedKeys => plantSeeds ?? (string.IsNullOrEmpty(plantSeed)
            ? Array.Empty<string>()
            : new[] { plantSeed });

        public bool waitForFullGrowth, harvestBatchActive;
        public Vector3Int min, max;
        public Color tint, outlineColor;
        public bool hasOutlineColor, hideTint, hideOutline, tintEdgesOnly;
        public bool treeWorkStarted;
        public List<Vector3Int> pendingTreeDiscovery = new List<Vector3Int>();
        public List<Vector3Int> treeTargets = new List<Vector3Int>();
        public List<TreeGroupState> treeGroups = new List<TreeGroupState>();

        public PawnZone Restore()
        {
            var zone = new PawnZone(kind, min, max)
            {
                Name = name,
                Tint = tint,
                OutlineColor = hasOutlineColor ? outlineColor : new Color(tint.r, tint.g, tint.b),
                ShowTint = !hideTint,
                TintEdgesOnly = tintEdgesOnly,
                WaitForFullGrowth = waitForFullGrowth,
                ShowOutline = hasOutlineColor && !hideOutline
            };
            var seeds = new List<BlockData>();
            foreach (var key in SeedKeys) seeds.Add(Block(key));
            zone.SetPlantSeeds(seeds);
            zone.HarvestBatchActive = harvestBatchActive;
            if (treeTargets != null && kind == PawnZoneKind.ChopTrees)
            {
                zone.treeTargets.UnionWith(treeTargets);
                zone.treeWorkStarted = treeWorkStarted || treeTargets.Count > 0;
                if (pendingTreeDiscovery != null) zone.pendingTreeDiscovery.UnionWith(pendingTreeDiscovery);
            }

            if (treeGroups != null && kind == PawnZoneKind.ChopTrees)
                foreach (var group in treeGroups)
                    if (group?.cells != null)
                        zone.treeGroups.Add(new HashSet<Vector3Int>(group.cells));
            return zone;
        }
    }

    [Serializable]
    public sealed class JobState
    {
        public JobDef kind;
        public Vector3Int target;
        public string material, miningBlock, craftRecipe, craftStation;
        public int tradeRecipient, tradeSourceSlot, tradeTargetSlot;
        public int huntTarget, craftingBill;
        public bool manualHunt;
        public Item tradeStack;
        public int failures, sequence, plan, phase, miningOrder;
        public float miningProgress;

        public static JobState Capture(Job job) => new JobState
        {
            kind = job.Def, target = job.TargetGrid, material = Key(job.BlockToPlace),
            failures = job.FailCount, sequence = job.BuildOrder, plan = job.BuildPlanId,
            phase = job.BuildPhase, miningOrder = job.MiningOrderId, miningProgress = job.MiningProgress,
            miningBlock = Key(job.MiningProgressBlock),
            craftRecipe = job.Recipe != null ? job.Recipe.name : null,
            craftStation = Key(job.CraftStation),
            craftingBill = job.Bill?.Id ?? 0,
            huntTarget = job.HuntTarget != null && job.HuntTarget.isActiveAndEnabled &&
                         (job.HuntTarget.stats == null || !job.HuntTarget.stats.dead)
                ? job.HuntTarget.GetInstanceID()
                : 0,
            manualHunt = job.ManualHunt,
            tradeRecipient = job.TradeRecipient != null ? job.TradeRecipient.GetInstanceID() : 0,
            tradeSourceSlot = job.TradeSourceSlot, tradeTargetSlot = job.TradeTargetSlot,
            tradeStack = job.TradeStack != null ? Item.Capture(job.TradeStack) : null
        };

        public Job Restore(Dictionary<int, Pawn> pawns = null, VoxelWorld world = null)
        {
            CraftingRecipe recipe = kind == JobDef.Craft ? CraftingRecipe.Resolve(craftRecipe) : null;
            return new Job(kind, target, Block(material), sequence, plan, phase)
            {
                FailCount = failures, MiningOrderId = miningOrder, MiningProgress = miningProgress,
                MiningProgressBlock = Block(miningBlock),
                Recipe = recipe,
                Bill = craftingBill != 0 && world != null
                    ? world.Crafting.Find(craftingBill) ??
                      throw new InvalidDataException("A crafting job references a missing bill.")
                    : null,
                CraftStation = recipe != null && recipe.tier > 0
                    ? Block(craftStation) ??
                      throw new InvalidDataException("A crafting job is missing its station block.")
                    : null,
                HuntTarget = pawns != null && pawns.TryGetValue(huntTarget, out Pawn targetPawn) ? targetPawn : null,
                ManualHunt = manualHunt,
                TradeRecipient = pawns != null && pawns.TryGetValue(tradeRecipient, out Pawn recipient)
                    ? recipient
                    : null,
                TradeSourceSlot = tradeSourceSlot, TradeTargetSlot = tradeTargetSlot,
                TradeStack = kind == JobDef.Trade ? tradeStack?.Restore() : null
            };
        }
    }

    [Serializable]
    public sealed class TaskState
    {
        public JobState job;
        public bool done;
        public List<int> retryWorkers = new List<int>();
        public List<float> retryTimes = new List<float>();
    }

    [Serializable]
    public sealed class OrderState
    {
        public int id;
        public bool hasPriority;
        public int priority;
        public string name, material;
        public JobDef kind;
        public Vector3Int min, max;
        public bool cancelled, hideTint, showOutline;
        public List<TaskState> tasks = new List<TaskState>();
    }

    [Serializable]
    public sealed class TrackerState
    {
        public bool hasWorkPriorities;
        public int[] workPriorities;
        public JobState active;
        public int activeOrder, activeTask;
        public bool finished;
        public bool wanderMoving;
        public Vector3Int wanderDirection;
        public int wanderStepsRemaining;
        public bool craftWorking;
        public float progress, blockedTime;
        public List<JobState> queued = new List<JobState>();
        public List<PickupState> pickups = new List<PickupState>();
        public List<int> assignedOrders = new List<int>();
    }

    [Serializable]
    public sealed class PickupState
    {
        public int drop, legacyOrder, order;
    }

    [Serializable]
    public sealed class CraftingBillState
    {
        public int id, quantity, resumeAt, worker;
        public Vector3Int station;
        public string stationBlock, recipe;
        public CraftingBillMode mode;
        public bool restocking, suspended;
    }

    [Serializable]
    public sealed class DropState
    {
        public int id, miner;
        public Item item;
        public Vector3 position, velocity;
        public bool settled;
        public float age;
    }

    public static string Key(BlockData block) => block != null ? block.name : null;

    public static BlockData Block(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        BlockData block = BlockManager.Instance?.FindByKey(key);
        if (block == null) throw new InvalidDataException($"Save references unknown block '{key}'.");
        return block;
    }

    public static Item[] CaptureInventory(InventorySlot[] slots) => Array.ConvertAll(slots, Item.Capture);

    public static void RestoreInventory(Item[] source, InventorySlot[] target)
    {
        for (int i = 0; i < target.Length; i++)
            target[i] = source != null && i < source.Length ? source[i].Restore() : new InventorySlot();
    }

    public static ColonySave Capture(VoxelWorld world, GameModeController controller)
    {
        var result = new ColonySave();
        result.initialPawnsPending = PawnSpawner.Instance != null && PawnSpawner.Instance.InitialPawnsPending;
        if (PawnSpawner.Instance != null) result.pawnArrivals = PawnSpawner.Instance.CaptureArrivalState();
        world.CapturePreySpawnColumns(result.preySpawnColumns);
        if (BlockManager.Instance != null)
            result.terrainBlockKeys = BlockManager.Instance.CaptureBlockKeys();
        if (SimulationClock.Instance != null)
        {
            result.simulationTime = SimulationClock.Instance.SimulationTime;
            result.speed = SimulationClock.Instance.GetCurrentSpeed();
        }

        var zoneIds = new Dictionary<PawnZone, int>();
        var orderIds = new Dictionary<ColonyWorkOrder, int>();
        controller?.Commander?.CaptureDesignations(result, zoneIds, orderIds);
        foreach (Pawn pawn in Pawn.ActivePawns)
        {
            if (pawn.World != world || pawn.JobTracker == null) continue;
            foreach (var zone in pawn.Zones) result.CaptureZone(zone, zoneIds);
            result.pawns.Add(pawn.CaptureState(zoneIds, orderIds));
        }

        foreach (var drop in VoxelItemDrop.ActiveDrops)
            if (drop.World == world && drop.itemCount > 0)
                result.drops.Add(drop.CaptureState());
        foreach (var bill in world.Crafting.Bills)
            result.craftingBills.Add(bill.Capture());
        result.player = controller?.CapturePlayer();
        result.hasPlayer = controller != null;
        return result;
    }

    public void CaptureZone(PawnZone zone, Dictionary<PawnZone, int> ids)
    {
        if (ids.ContainsKey(zone)) return;
        int id = zones.Count + 1;
        ids.Add(zone, id);
        var state = new ZoneState
        {
            id = id, name = zone.Name, kind = zone.kind, min = zone.min, max = zone.max,
            plantSeed = Key(zone.PlantSeed),
            plantSeeds = new List<BlockData>(zone.PlantSeeds).ConvertAll(Key).ToArray(),
            waitForFullGrowth = zone.WaitForFullGrowth, harvestBatchActive = zone.HarvestBatchActive,
            tint = zone.Tint, outlineColor = zone.OutlineColor, hasOutlineColor = true,
            hideTint = !zone.ShowTint, hideOutline = !zone.ShowOutline, tintEdgesOnly = zone.TintEdgesOnly,
            treeTargets = new List<Vector3Int>(zone.treeTargets), treeWorkStarted = zone.treeWorkStarted,
            pendingTreeDiscovery = new List<Vector3Int>(zone.pendingTreeDiscovery)
        };
        foreach (var group in zone.treeGroups)
            state.treeGroups.Add(new TreeGroupState { cells = new List<Vector3Int>(group) });
        zones.Add(state);
    }

    public void Validate()
    {
        if (pawns == null || zones == null || orders == null || drops == null)
            throw new InvalidDataException("Missing colony collections.");
        var pawnIds = new HashSet<int>();
        var preyIds = new HashSet<int>();
        var zoneIds = new HashSet<int>();
        var orderIds = new Dictionary<int, int>();
        var dropIds = new HashSet<int>();
        foreach (var zone in zones)
        {
            if (zone.id == 0 || !zoneIds.Add(zone.id)) throw new InvalidDataException("Duplicate zone ID.");
            if (!Enum.IsDefined(typeof(PawnZoneKind), zone.kind)) throw new InvalidDataException("Invalid zone kind.");
            if ((zone.waitForFullGrowth && zone.kind != PawnZoneKind.Grow) ||
                (zone.harvestBatchActive && (!zone.waitForFullGrowth || zone.SeedKeys.Length == 0)))
                throw new InvalidDataException("Invalid grow-zone harvesting state.");
            var seedKeys = new HashSet<string>();
            foreach (var key in zone.SeedKeys)
                if (string.IsNullOrEmpty(key) || !seedKeys.Add(key) || zone.kind != PawnZoneKind.Grow ||
                    Block(key).seedPlant == null || Block(key).seedPlant.growsOn == null)
                    throw new InvalidDataException("Invalid grow-zone seed.");
        }

        foreach (var order in orders)
        {
            if (order.id == 0 || orderIds.ContainsKey(order.id)) throw new InvalidDataException("Duplicate order ID.");
            orderIds.Add(order.id, order.tasks.Count);
            if ((order.kind != JobDef.Mine && order.kind != JobDef.Place) ||
                (order.kind == JobDef.Place && Block(order.material) == null) ||
                (order.hasPriority && (order.priority < 1 || order.priority > 4)))
                throw new InvalidDataException("Invalid work order.");
            foreach (var task in order.tasks)
            {
                if (task.job.kind != order.kind || task.retryWorkers.Count != task.retryTimes.Count)
                    throw new InvalidDataException("Invalid work task.");
                task.job.Restore();
            }
        }

        var claims = new HashSet<(int order, int task)>();
        foreach (var pawn in pawns)
        {
            if (pawn.id == 0 || !pawnIds.Add(pawn.id)) throw new InvalidDataException("Duplicate pawn ID.");
            if (pawn.jobs.hasWorkPriorities)
            {
                if (!PawnJobTracker.ValidWorkPriorities(pawn.jobs.workPriorities))
                    throw new InvalidDataException("Invalid pawn work priorities.");
            }

            if (pawn.breedingCooldownSeconds < 0f || float.IsNaN(pawn.breedingCooldownSeconds) ||
                float.IsInfinity(pawn.breedingCooldownSeconds))
                throw new InvalidDataException("Invalid wildlife breeding cooldown.");
            if (!Enum.IsDefined(typeof(PreySpecies), pawn.preySpecies) ||
                (pawn.preySex == PreySex.None && pawn.preySpecies != PreySpecies.None))
                throw new InvalidDataException("Invalid wildlife species.");
            if (pawn.preySex != PreySex.None)
            {
                if ((pawn.preySex != PreySex.Male && pawn.preySex != PreySex.Female) ||
                    pawn.inventory.Length != 0 || pawn.zones.Count != 0 || pawn.yieldRequested ||
                    pawn.jobs.queued.Count != 0 || pawn.jobs.assignedOrders.Count != 0 ||
                    pawn.jobs.activeOrder != 0 || pawn.jobs.pickups.Count != 0 ||
                    (pawn.jobs.active != null && pawn.jobs.active.kind != JobDef.None &&
                     pawn.jobs.active.kind != JobDef.Wander))
                    throw new InvalidDataException("Invalid wildlife pawn state.");
                preyIds.Add(pawn.id);
            }

            foreach (var slot in pawn.inventory) Block(slot.block);
            foreach (int zone in pawn.zones)
                if (!zoneIds.Contains(zone))
                    throw new InvalidDataException("Missing pawn zone.");
            foreach (var job in pawn.jobs.queued) job.Restore();
            pawn.jobs.active?.Restore();
            foreach (int order in pawn.jobs.assignedOrders)
                if (!orderIds.ContainsKey(order))
                    throw new InvalidDataException("Missing assigned order.");
            if (pawn.jobs.activeOrder != 0 && (!orderIds.TryGetValue(pawn.jobs.activeOrder, out int tasks) ||
                                               pawn.jobs.activeTask < 0 || pawn.jobs.activeTask >= tasks ||
                                               !pawn.jobs.assignedOrders.Contains(pawn.jobs.activeOrder) ||
                                               !claims.Add((pawn.jobs.activeOrder, pawn.jobs.activeTask))))
                throw new InvalidDataException("Missing active work task.");
        }

        foreach (var drop in drops)
        {
            if (drop.id == 0 || !dropIds.Add(drop.id) || Block(drop.item.block) == null || drop.item.count <= 0)
                throw new InvalidDataException("Invalid item drop.");
        }

        foreach (var pawn in pawns)
        {
            if (pawn.manualHunter != 0 &&
                (!preyIds.Contains(pawn.id) || !pawnIds.Contains(pawn.manualHunter) ||
                 preyIds.Contains(pawn.manualHunter)))
                throw new InvalidDataException("Invalid wildlife hunter.");
            foreach (var job in pawn.jobs.queued)
                if (job.kind == JobDef.Hunt && job.huntTarget != 0 && !preyIds.Contains(job.huntTarget))
                    throw new InvalidDataException("Invalid hunt target.");
            if (pawn.jobs.active != null && pawn.jobs.active.kind == JobDef.Hunt &&
                pawn.jobs.active.huntTarget != 0 && !preyIds.Contains(pawn.jobs.active.huntTarget))
                throw new InvalidDataException("Invalid hunt target.");
        }

        var billIds = new Dictionary<int, CraftingBillState>();
        if (craftingBills != null)
            foreach (var bill in craftingBills)
            {
                if (bill == null || bill.id <= 0 || bill.id == int.MaxValue || billIds.ContainsKey(bill.id) ||
                    (bill.worker != 0 && (!pawnIds.Contains(bill.worker) || preyIds.Contains(bill.worker))))
                    throw new InvalidDataException("Invalid crafting bill ID or worker.");
                var recipe = CraftingRecipe.Resolve(bill.recipe);
                if (recipe.tier == 0 || !recipe.CanCraftAt(Block(bill.stationBlock)) ||
                    bill.station.y < 0 || bill.station.y >= Chunk.WORLD_HEIGHT)
                    throw new InvalidDataException("Invalid crafting bill station or recipe.");
                try
                {
                    CraftingBill.ValidateSettings(bill.mode, bill.quantity, bill.resumeAt, true);
                }
                catch (ArgumentOutOfRangeException exception)
                {
                    throw new InvalidDataException("Invalid crafting bill quantities or mode.", exception);
                }

                billIds.Add(bill.id, bill);
            }

        var billClaims = new HashSet<int>();
        var stationClaims = new HashSet<Vector3Int>();
        foreach (var pawn in pawns)
        {
            foreach (var queuedJob in pawn.jobs.queued)
                if (queuedJob.craftingBill != 0)
                    throw new InvalidDataException("A station bill cannot be manually queued.");
            var job = pawn.jobs.active;
            if (job == null || job.craftingBill == 0) continue;
            if (job.kind != JobDef.Craft || !billIds.TryGetValue(job.craftingBill, out var bill) ||
                job.target != bill.station || job.craftRecipe != bill.recipe ||
                job.craftStation != bill.stationBlock ||
                (bill.worker != 0 && bill.worker != pawn.id) ||
                !billClaims.Add(bill.id) || !stationClaims.Add(bill.station))
                throw new InvalidDataException("Invalid or duplicate active crafting bill.");
        }

        if (hasPlayer)
        {
            foreach (var slot in player.inventory) Block(slot.block);
            if (player.cursorItem != null) Block(player.cursorItem.block);
            if (player.possessed != 0 && !pawnIds.Contains(player.possessed))
                throw new InvalidDataException("Missing possessed pawn.");
            if (preyIds.Contains(player.possessed))
                throw new InvalidDataException("The player cannot possess wildlife.");
        }
    }

    public void Restore(VoxelWorld world, GameModeController controller)
    {
        SimulationClock.Instance?.RestoreState(simulationTime, speed);
        PawnSpawner.Instance?.RestoreArrivalState(pawnArrivals, simulationTime, world);
        var restoredZones = new Dictionary<int, PawnZone>();
        foreach (var zone in zones)
        {
            PawnZone restored = zone.Restore();
            restoredZones.Add(zone.id, restored);
            world.RegisterHuntingZone(restored);
        }

        var restoredPawns = new Dictionary<int, Pawn>();
        foreach (var state in pawns)
        {
            Pawn pawn = PawnSpawner.Instance.RestorePawn(state, world);
            foreach (int zone in state.zones) pawn.AddZone(restoredZones[zone]);
            restoredPawns.Add(state.id, pawn);
        }

        foreach (var state in pawns)
            if (state.manualHunter != 0)
                restoredPawns[state.id].SetManualHunter(restoredPawns[state.manualHunter]);
        world.Crafting.Restore(craftingBills, restoredPawns);
        var restoredOrders = new Dictionary<int, ColonyWorkOrder>();
        foreach (var order in orders)
            restoredOrders.Add(order.id, ColonyWorkOrder.Restore(world, order, restoredPawns));
        var restoredDrops = new Dictionary<int, VoxelItemDrop>();
        foreach (var drop in drops)
        {
            restoredPawns.TryGetValue(drop.miner, out Pawn miner);
            restoredDrops.Add(drop.id, VoxelItemDrop.RestoreState(drop, world, miner));
        }

        foreach (var state in pawns)
            restoredPawns[state.id].JobTracker.RestoreState(state.jobs, restoredOrders, restoredDrops, restoredPawns);
        controller?.Commander?.RestoreDesignations(restoredZones.Values, restoredOrders.Values);
        if (hasPlayer && controller != null)
        {
            restoredPawns.TryGetValue(player.possessed, out Pawn possessed);
            controller.RestorePlayer(player, possessed);
        }
    }
}