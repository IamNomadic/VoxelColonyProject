using System.Collections.Generic;
using System;
using UnityEngine;

public class PawnJobTracker
{
    private static readonly Unity.Profiling.ProfilerMarker AllowedPathMarker =
        new Unity.Profiling.ProfilerMarker("PawnPath.AllowedAreaRequest");

    private static readonly Unity.Profiling.ProfilerMarker HomePathMarker =
        new Unity.Profiling.ProfilerMarker("PawnPath.HomeRequest");

    private static readonly HashSet<PawnJobTracker> activeTrackers = new HashSet<PawnJobTracker>();

    private Pawn pawn;
    internal Pawn Pawn => pawn;
    private Job currentJob;
    private JobDriver currentDriver;

    private List<Job> pendingJobs = new List<Job>();

    private readonly List<(VoxelItemDrop drop, int order, ColonyWorkOrder shared)> miningDrops =
        new List<(VoxelItemDrop, int, ColonyWorkOrder)>();

    private readonly List<ColonyWorkOrder> workOrders = new List<ColonyWorkOrder>();
    private readonly int[] workPriorities = { 3, 3, 3, 3, 3, 3 };
    private float nextCraftPoll;
    private readonly Dictionary<CraftingBill, float> deferredCraftBills = new Dictionary<CraftingBill, float>();
    private float nextWorkPoll;
    private VoxelItemDrop visibleTarget;
    private List<Vector3Int> visiblePath;
    private VoxelPathHelper.PathSearch visibleSearch;
    private Vector3 visibleSearchPosition;
    private Vector3Int visibleSearchStart;
    private VoxelWorld visibleSearchWorld;
    private int visiblePathIndex;
    private float nextVisibleScan;
    private readonly Dictionary<VoxelItemDrop, float> unreachableDrops = new Dictionary<VoxelItemDrop, float>();
    private VoxelItemDrop pickupTarget;
    private readonly Dictionary<VoxelItemDrop, float> deferredMiningDrops = new Dictionary<VoxelItemDrop, float>();
    private readonly HashSet<string> warnedMiningPickupReasons = new HashSet<string>();
    private List<Vector3Int> idlePath;
    private VoxelPathHelper.PathSearch pickupSearch;
    private Vector3 pickupSearchPosition;
    private Vector3Int pickupSearchStart;
    private VoxelWorld pickupSearchWorld;
    private int idlePathIndex;
    private float idleRetry;
    private List<Vector3Int> allowedEntryPath;
    private int allowedEntryStep;
    private float allowedEntryRetry;
    private VoxelPathHelper.PathSearch allowedSearch, homeSearch;
    private Vector3Int allowedSearchStart, homeSearchStart;
    private VoxelWorld allowedSearchWorld, homeSearchWorld;
    private PawnZone homeSearchZone;
    private float pickupWait;
    private readonly HashSet<int> unfinishedPickupOrders = new HashSet<int>();
    private float nextHuntPoll;
    private float nextTreePoll;
    private readonly Dictionary<Vector3Int, float> deferredTreeTargets = new Dictionary<Vector3Int, float>();
    private readonly Dictionary<Vector3Int, float> deferredGrowingTiles = new Dictionary<Vector3Int, float>();
    private float nextGrowPoll;
    private PawnZone preferredTreeZone;
    private HashSet<Vector3Int> preferredTreeGroup;
    private readonly Dictionary<Pawn, float> deferredHunts = new Dictionary<Pawn, float>();

    public bool IsCraftingAtStation => currentJob?.Def == JobDef.Craft &&
                                       currentDriver is JobDriver_Craft craft && !craft.IsFinished && craft.AtStation;

    internal bool IsHunting => currentJob?.Def == JobDef.Hunt && currentDriver != null && !currentDriver.IsFinished;
    internal BlockData MiningTool => currentDriver is JobDriver_Mine mine && !pawn.IsMoving
        ? mine.SelectedTool : null;
    internal Vector3Int MiningTarget => currentJob.TargetGrid;

    public string CraftStatus(Vector3Int station, bool handCrafting = false) =>
        currentJob?.Def == JobDef.Craft &&
        (handCrafting
            ? currentJob.Recipe != null && currentJob.Recipe.tier == 0
            : currentJob.Recipe != null && currentJob.Recipe.tier > 0 && currentJob.TargetGrid == station) &&
        currentDriver is JobDriver_Craft craft && !craft.IsFinished
            ? craft.Status
            : null;

    internal static bool IsCraftStationOccupied(PawnJobTracker worker, Vector3Int station)
        => worker.pawn.World.Crafting.IsManualStationOccupied(station) ||
           IsCraftStationOccupiedInWorld(worker.pawn.World, station, worker);

    internal static bool IsCraftStationOccupiedInWorld(VoxelWorld world, Vector3Int station, PawnJobTracker worker = null)
    {
        foreach (var tracker in activeTrackers)
            if (tracker != worker && tracker.pawn != null && tracker.pawn.World == world &&
                tracker.pawn.isActiveAndEnabled && tracker.currentDriver is JobDriver_Craft craft &&
                !craft.IsFinished && craft.HasStation &&
                tracker.currentJob.TargetGrid == station)
                return true;
        return false;
    }

    internal static bool IsCraftStationClaimed(PawnJobTracker worker, Vector3Int station)
    {
        foreach (var tracker in activeTrackers)
            if (tracker != worker && tracker.pawn != null && tracker.pawn.World == worker.pawn.World &&
                tracker.pawn.isActiveAndEnabled && !tracker.pawn.IsPossessed &&
                (tracker.pawn.stats == null || !tracker.pawn.stats.dead) &&
                tracker.currentJob?.Def == JobDef.Craft && tracker.currentJob.Recipe?.tier > 0 &&
                tracker.currentJob.TargetGrid == station && tracker.currentDriver != null &&
                !tracker.currentDriver.IsFinished)
                return true;
        return false;
    }

    internal static long InFlightCraftOutput(VoxelWorld world, BlockData output, PawnJobTracker except)
    {
        long count = 0;
        foreach (var tracker in activeTrackers)
            if (tracker != except && tracker.pawn != null && tracker.pawn.World == world &&
                tracker.pawn.isActiveAndEnabled && !tracker.pawn.IsPossessed &&
                (tracker.pawn.stats == null || !tracker.pawn.stats.dead) &&
                tracker.currentJob?.Def == JobDef.Craft && tracker.currentJob.Recipe?.output == output &&
                tracker.currentDriver != null && !tracker.currentDriver.IsFinished)
                count += tracker.currentJob.Recipe.outputCount;
        return count;
    }

    public static bool ValidWorkPriorities(int[] values)
    {
        if (values == null || (values.Length != (int)PawnWorkType.Craft &&
                               values.Length != Enum.GetValues(typeof(PawnWorkType)).Length)) return false;
        foreach (int value in values)
            if (value < 0 || value > 4)
                return false;
        return true;
    }

    public bool CancelCraft(Vector3Int station, bool handCrafting = false)
    {
        bool Matches(Job job) => job?.Def == JobDef.Craft && job.Recipe != null &&
                                 (handCrafting
                                     ? job.Recipe.tier == 0
                                     : job.Recipe.tier > 0 && job.TargetGrid == station);

        int removed = pendingJobs.RemoveAll(Matches);
        if (Matches(currentJob) &&
            currentDriver != null && !currentDriver.IsFinished)
        {
            currentDriver.InvalidatePath();
            currentJob = null;
            currentDriver = null;
            removed++;
        }

        return removed > 0;
    }

    internal static void CancelBillWork(CraftingBill bill)
    {
        if (bill == null) return;
        foreach (var tracker in activeTrackers)
        {
            if (tracker.currentJob?.Bill != bill) continue;
            tracker.currentDriver?.InvalidatePath();
            tracker.currentJob = null;
            tracker.currentDriver = null;
            tracker.RefreshWorkPriorities();
        }
    }

    public PawnJobTracker(Pawn pawn)
    {
        this.pawn = pawn;
        activeTrackers.Add(this);
    }

    public int GetWorkPriority(PawnWorkType type)
    {
        int index = (int)type;
        if (index < 0 || index >= workPriorities.Length) throw new ArgumentOutOfRangeException(nameof(type));
        return workPriorities[index];
    }

    public void SetWorkPriority(PawnWorkType type, int priority)
    {
        int index = (int)type;
        if (index < 0 || index >= workPriorities.Length) throw new ArgumentOutOfRangeException(nameof(type));
        if (priority < 0 || priority > 4) throw new ArgumentOutOfRangeException(nameof(priority));
        workPriorities[index] = priority;
        RefreshWorkPriorities();
    }

    internal void RefreshWorkPriorities()
    {
        nextWorkPoll = nextHuntPoll = nextTreePoll = nextGrowPoll = nextCraftPoll = 0f;
    }

    public ColonySave.TrackerState CaptureState(Dictionary<ColonyWorkOrder, int> orderIds)
    {
        var state = new ColonySave.TrackerState
            { hasWorkPriorities = true, workPriorities = (int[])workPriorities.Clone() };
        foreach (var order in workOrders)
            if (orderIds.TryGetValue(order, out int id))
                state.assignedOrders.Add(id);
        foreach (var job in pendingJobs) state.queued.Add(ColonySave.JobState.Capture(job));
        if (currentJob != null && currentDriver != null && currentJob.TreeZone == null && currentJob.GrowZone == null)
        {
            if (currentJob.WorkOrder == null) state.active = ColonySave.JobState.Capture(currentJob);
            else if (orderIds.TryGetValue(currentJob.WorkOrder, out int orderId))
            {
                state.activeOrder = orderId;
                state.activeTask = currentJob.WorkOrder.TaskIndex(currentJob);
            }

            currentDriver.CaptureState(state);
        }

        foreach (var entry in miningDrops)
        {
            if (entry.drop == null || entry.drop.itemCount <= 0) continue;
            int order = 0;
            if (entry.shared != null) orderIds.TryGetValue(entry.shared, out order);
            state.pickups.Add(new ColonySave.PickupState
                { drop = entry.drop.GetInstanceID(), legacyOrder = entry.order, order = order });
        }

        return state;
    }

    public void RestoreState(ColonySave.TrackerState state, Dictionary<int, ColonyWorkOrder> orders,
        Dictionary<int, VoxelItemDrop> drops, Dictionary<int, Pawn> pawns = null)
    {
        if (state.hasWorkPriorities)
        {
            if (!ValidWorkPriorities(state.workPriorities))
                throw new System.IO.InvalidDataException("Invalid pawn work priorities.");
            for (int i = 0; i < workPriorities.Length; i++)
            {
                workPriorities[i] = i < state.workPriorities.Length ? state.workPriorities[i] : 3;
            }
        }

        foreach (int id in state.assignedOrders) orders[id].RestoreWorker(this);
        foreach (var job in state.queued) QueueJob(job.Restore(pawns, pawn.World));
        currentJob = state.activeOrder != 0
            ? orders[state.activeOrder].RestoreClaim(state.activeTask, this)
            : state.active?.Restore(pawns, pawn.World);
        if (currentJob != null && currentJob.Def != JobDef.None)
        {
            currentDriver = CreateDriver(currentJob.Def);
            currentDriver.Bind(pawn, currentJob);
            currentDriver.RestoreState(state);
        }

        foreach (var entry in state.pickups)
        {
            orders.TryGetValue(entry.order, out var order);
            if (drops.TryGetValue(entry.drop, out var drop)) TrackMiningDrop(drop, entry.legacyOrder, order);
        }
    }

    public void Dispose()
    {
        InvalidatePath();
        foreach (var order in workOrders.ToArray()) order.SetWorker(this, false);
        activeTrackers.Remove(this);
    }

    internal void AddWorkOrder(ColonyWorkOrder order)
    {
        workOrders.Add(order);
        nextWorkPoll = 0f;
    }

    internal void RemoveWorkOrder(ColonyWorkOrder order)
    {
        workOrders.Remove(order);
        if (currentJob?.WorkOrder == order) ReleaseSharedJob(false);
    }

    internal void ReleaseWorkOrderJob(Job job)
    {
        if (currentJob == job) ReleaseSharedJob(false);
    }

    private static float WorkTime =>
        SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime : Time.time;

    private void ReleaseSharedJob(bool attempted)
    {
        currentJob?.WorkOrder?.Release(this, currentJob, attempted, WorkTime);
        currentDriver?.InvalidatePath();
        currentJob = null;
        currentDriver = null;
        RefreshWorkPriorities();
        ResetIdlePath();
    }

    private bool TryStartSharedJob(JobDef kind, float now)
    {
        for (int priority = 1; priority <= 4; priority++)
            foreach (var order in workOrders)
            {
                if (order.Kind != kind || order.Priority != priority) continue;
                Job claim = order.TryClaim(this, now);
                if (claim == null) continue;
                ResetIdlePath();
                currentDriver?.InvalidatePath();
                currentJob = claim;
                currentDriver = CreateDriver(claim.Def);
                currentDriver.Bind(pawn, claim);
                return true;
            }

        return false;
    }

    private bool TryStartPrioritizedWork()
    {
        float now = WorkTime;
        bool pollOrders = workOrders.Count > 0 && now >= nextWorkPoll;
        if (pollOrders) nextWorkPoll = now + 0.35f;
        for (int priority = 1; priority <= 4; priority++)
        for (int type = 0; type < workPriorities.Length; type++)
        {
            if (workPriorities[type] != priority) continue;
            bool started;
            switch ((PawnWorkType)type)
            {
                case PawnWorkType.Hunt: started = TryStartHunt(); break;
                case PawnWorkType.Mine: started = pollOrders && TryStartSharedJob(JobDef.Mine, now); break;
                case PawnWorkType.Build: started = pollOrders && TryStartSharedJob(JobDef.Place, now); break;
                case PawnWorkType.ChopTrees: started = TryStartTreeJob(); break;
                case PawnWorkType.Grow: started = TryStartGrowJob(); break;
                case PawnWorkType.Craft: started = TryStartCraftBill(); break;
                default: throw new InvalidOperationException("Unknown pawn work type.");
            }

            if (started) return true;
        }

        return false;
    }

    private bool TryStartHunt()
    {
        float now = WorkTime;
        if (pawn.World == null || now < nextHuntPoll) return false;
        nextHuntPoll = now + 0.5f;
        Pawn best = null;
        bool bestManual = false;
        float distance = float.PositiveInfinity;
        foreach (Pawn prey in Pawn.ActivePawns)
        {
            if (prey == null || prey.World != pawn.World || prey.IsControllable ||
                !pawn.World.IsBlockPositionLoaded(prey.LogicalGridPos)) continue;
            if (deferredHunts.TryGetValue(prey, out float retryAt) && now < retryAt) continue;
            bool manual = prey.ManualHunter == pawn;
            if (!prey.CanBeHuntedBy(pawn, manual)) continue;
            bool claimed = false;
            foreach (var tracker in activeTrackers)
                if (tracker != this && tracker.currentJob?.Def == JobDef.Hunt &&
                    tracker.currentJob.HuntTarget == prey && tracker.currentDriver != null &&
                    !tracker.currentDriver.IsFinished && tracker.pawn != null &&
                    tracker.pawn.isActiveAndEnabled && !tracker.pawn.IsPossessed &&
                    prey.CanBeHuntedBy(tracker.pawn, tracker.currentJob.ManualHunt))
                {
                    claimed = true;
                    break;
                }

            if (claimed) continue;
            float candidateDistance = (prey.transform.position - pawn.transform.position).sqrMagnitude;
            if (best != null &&
                ((!manual && bestManual) || (manual == bestManual && candidateDistance >= distance))) continue;
            best = prey;
            bestManual = manual;
            distance = candidateDistance;
        }

        if (best == null) return false;
        ResetIdlePath();
        currentDriver?.InvalidatePath();
        currentJob = new Job(JobDef.Hunt) { HuntTarget = best, ManualHunt = bestManual };
        currentDriver = CreateDriver(JobDef.Hunt);
        currentDriver.Bind(pawn, currentJob);
        return true;
    }

    private bool TryStartCraftBill()
    {
        float now = WorkTime;
        if (pawn.World == null || now < nextCraftPoll) return false;
        nextCraftPoll = now + 0.5f;
        Job claim = pawn.World.Crafting.FindJob(pawn,
            bill => deferredCraftBills.TryGetValue(bill, out float retryAt) && now < retryAt);
        if (claim == null) return false;
        ResetIdlePath();
        currentDriver?.InvalidatePath();
        currentJob = claim;
        currentDriver = CreateDriver(JobDef.Craft);
        currentDriver.Bind(pawn, claim);
        return true;
    }

    private bool TryStartTreeJob()
    {
        float now = WorkTime;
        if (pawn.World == null || now < nextTreePoll) return false;
        using var marker = new Unity.Profiling.ProfilerMarker("PawnJobTracker.TryStartTreeJob").Auto();
        nextTreePoll = now + 0.5f;
        PawnZone bestZone = null;
        HashSet<Vector3Int> bestGroup = null;
        Vector3Int bestCell = default;
        float bestDistance = float.PositiveInfinity;
        bool bestPreferred = false;
        bool bestReachable = false;
        foreach (PawnZone zone in pawn.Zones)
        {
            if (zone.IsDeleted || zone.kind != PawnZoneKind.ChopTrees) continue;
            zone.DiscoverTrees(pawn.World, now);
            zone.RefreshTreeGroups(pawn.World);
            foreach (var group in zone.treeGroups)
            foreach (Vector3Int cell in group)
            {
                if (!pawn.World.IsBlockPositionLoaded(cell)) continue;
                float distance = (cell - pawn.LogicalGridPos).sqrMagnitude;
                bool preferred = zone == preferredTreeZone && group == preferredTreeGroup;
                if ((deferredTreeTargets.TryGetValue(cell, out float retry) && now < retry) ||
                    IsTreeTargetClaimed(cell)) continue;
                bool reachable = distance <= 64f &&
                                 VoxelPathHelper.CanReachForMining(pawn.World, pawn.LogicalGridPos, cell);
                if (bestZone != null)
                {
                    if (bestReachable != reachable)
                    {
                        if (!reachable) continue;
                    }
                    else
                    {
                        if (bestPreferred && !preferred) continue;
                        if (preferred == bestPreferred)
                        {
                            if (group == bestGroup && zone == bestZone)
                            {
                                if (cell.y < bestCell.y || (cell.y == bestCell.y && distance >= bestDistance)) continue;
                            }
                            else if (distance >= bestDistance) continue;
                        }
                    }
                }

                bestZone = zone;
                bestGroup = group;
                bestCell = cell;
                bestDistance = distance;
                bestPreferred = preferred;
                bestReachable = reachable;
            }
        }

        if (!bestReachable && TryFindReachableTreeLeaf(now, out PawnZone leafZone,
                out HashSet<Vector3Int> leafGroup, out Vector3Int bestLeaf))
        {
            bestZone = leafZone;
            bestGroup = leafGroup;
            bestCell = bestLeaf;
        }

        if (bestZone == null)
        {
            preferredTreeZone = null;
            preferredTreeGroup = null;
            return false;
        }

        preferredTreeZone = bestZone;
        preferredTreeGroup = bestGroup;
        ResetIdlePath();
        currentDriver?.InvalidatePath();
        currentJob = new Job(JobDef.Mine, bestCell) { TreeZone = bestZone };
        currentDriver = CreateDriver(JobDef.Mine);
        currentDriver.Bind(pawn, currentJob);
        return true;
    }

    private bool TryStartGrowJob()
    {
        if (pawn.World == null || WorkTime < nextGrowPoll) return false;
        nextGrowPoll = WorkTime + 0.5f;
        PawnZone bestZone = null;
        Vector3Int bestCell = default;
        float bestDistance = float.PositiveInfinity;
        bool bestHarvest = false;
        BlockData bestSeed = null;
        foreach (var zone in pawn.Zones)
        {
            if (zone.IsDeleted || zone.kind != PawnZoneKind.Grow || zone.PlantSeeds.Count == 0) continue;
            zone.DiscoverGrowingTiles(pawn.World, WorkTime);
            zone.RefreshHarvestBatch(pawn.World);
            foreach (var cell in zone.growingTiles)
            {
                if (!zone.Contains(cell) || !pawn.World.IsBlockPositionLoaded(cell) ||
                    !pawn.World.IsBlockPositionLoaded(cell + Vector3Int.up) ||
                    (deferredGrowingTiles.TryGetValue(cell, out float retry) && WorkTime < retry)) continue;
                bool harvest = zone.CanHarvest(pawn.World, cell);
                if (!harvest && !Farming.IsSoilExposed(pawn.World, cell)) continue;
                var soil = pawn.World.GetBlock(cell);
                var seed = harvest
                    ? pawn.World.GetBlock(cell + Vector3Int.up).cropSeed
                    : zone.PlantingSeed(soil, cell, pawn);
                if (seed == null || soil == null || (soil.tilledBlock != seed.seedPlant.growsOn &&
                                                     soil != seed.seedPlant.growsOn)) continue;
                bool claimed = false;
                foreach (var tracker in activeTrackers)
                    if (tracker != this && tracker.pawn != null && tracker.pawn.World == pawn.World &&
                        tracker.pawn.isActiveAndEnabled && tracker.currentJob?.GrowZone != null &&
                        tracker.currentDriver != null && !tracker.currentDriver.IsFinished &&
                        tracker.currentJob.TargetGrid == cell)
                    {
                        claimed = true;
                        break;
                    }

                float distance = (cell - pawn.LogicalGridPos).sqrMagnitude;
                if (claimed || (bestHarvest && !harvest) ||
                    (harvest == bestHarvest && distance >= bestDistance)) continue;
                bestDistance = distance;
                bestHarvest = harvest;
                bestZone = zone;
                bestCell = cell;
                bestSeed = seed;
            }
        }

        if (bestZone == null) return false;
        ResetIdlePath();
        currentDriver?.InvalidatePath();
        currentJob = new Job(JobDef.Grow, bestCell, bestSeed)
            { GrowZone = bestZone, HarvestCrop = bestHarvest };
        currentDriver = CreateDriver(JobDef.Grow);
        currentDriver.Bind(pawn, currentJob);
        return true;
    }

    private bool TryFindReachableTreeLeaf(float now, out PawnZone bestZone,
        out HashSet<Vector3Int> bestGroup, out Vector3Int bestLeaf)
    {
        bestZone = null;
        bestGroup = null;
        bestLeaf = default;
        float bestDistance = float.PositiveInfinity;
        bool bestPreferred = false;
        foreach (PawnZone zone in pawn.Zones)
        {
            if (zone.IsDeleted || zone.kind != PawnZoneKind.ChopTrees) continue;
            foreach (var group in zone.treeGroups)
            {
                bool preferred = zone == preferredTreeZone && group == preferredTreeGroup;
                foreach (Vector3Int wood in group)
                {
                    if ((wood - pawn.LogicalGridPos).sqrMagnitude > 100f ||
                        !PawnZone.IsNaturalTreeWood(pawn.World, wood)) continue;
                    if (!VoxelPathHelper.TryFindMiningLeafObstruction(pawn.World, pawn.LogicalGridPos, wood,
                            out Vector3Int leaf)) continue;
                    float distance = (leaf - pawn.LogicalGridPos).sqrMagnitude;
                    if ((bestZone != null && ((!preferred && bestPreferred) ||
                                              (preferred == bestPreferred && distance >= bestDistance))) ||
                        (deferredTreeTargets.TryGetValue(leaf, out float retry) && now < retry) ||
                        IsTreeTargetClaimed(leaf)) continue;
                    bestZone = zone;
                    bestGroup = group;
                    bestLeaf = leaf;
                    bestDistance = distance;
                    bestPreferred = preferred;
                }
            }
        }

        return bestZone != null;
    }

    private bool IsTreeTargetClaimed(Vector3Int cell)
    {
        foreach (var tracker in activeTrackers)
            if (tracker != this && tracker.pawn != null && tracker.pawn.World == pawn.World &&
                tracker.pawn.isActiveAndEnabled && !tracker.pawn.IsPossessed &&
                (tracker.pawn.stats == null || !tracker.pawn.stats.dead) &&
                tracker.currentJob?.TreeZone != null && tracker.currentJob.TargetGrid == cell &&
                !tracker.currentJob.TreeZone.IsDeleted && tracker.pawn.IsAssignedTo(tracker.currentJob.TreeZone) &&
                tracker.currentDriver != null && !tracker.currentDriver.IsFinished)
                return true;
        return false;
    }

    internal void DeferHunt(Pawn prey)
    {
        if (deferredHunts.Count >= 64) deferredHunts.Clear();
        deferredHunts[prey] = WorkTime + 10f;
    }

    public void PauseSharedWork()
    {
        if (currentJob?.WorkOrder != null) ReleaseSharedJob(false);
        if (currentJob?.Bill != null)
        {
            currentDriver?.InvalidatePath();
            currentJob = null;
            currentDriver = null;
        }
    }

    public static bool IsBuildOrderReady(Job job)
    {
        if (job.Def != JobDef.Place || job.BuildPlanId == 0) return true;

        foreach (var tracker in activeTrackers)
        {
            if (tracker.pawn == null || !tracker.pawn.isActiveAndEnabled ||
                (tracker.pawn.stats != null && tracker.pawn.stats.dead)) continue;
            if (tracker.HasEarlierBuildJob(job)) return false;
        }

        return true;
    }

    private bool HasEarlierBuildJob(Job job)
    {
        if (currentJob != null && currentJob.Def == JobDef.Place &&
            currentJob.BuildPlanId == job.BuildPlanId &&
            currentJob.BuildPhase < job.BuildPhase &&
            (currentDriver == null || !currentDriver.IsFinished))
        {
            return true;
        }

        foreach (var pendingJob in pendingJobs)
        {
            if (pendingJob.Def == JobDef.Place &&
                pendingJob.BuildPlanId == job.BuildPlanId &&
                pendingJob.BuildPhase < job.BuildPhase)
            {
                return true;
            }
        }

        return false;
    }

    public void QueueJob(Job job)
    {
        if (!pawn.IsControllable) return;
        pendingJobs.Add(job);
    }

    public void ClearJobs()
    {
        if (currentJob?.WorkOrder != null) ReleaseSharedJob(false);
        pendingJobs.Clear();
        currentDriver?.InvalidatePath();
        currentJob = null;
        currentDriver = null;
        ResetIdlePath();
    }

    public void InvalidatePath()
    {
        if (currentDriver != null) currentDriver.InvalidatePath();
        allowedSearch?.Dispose();
        allowedSearch = null;
        allowedEntryPath = null;
        allowedEntryRetry = 0f;
        ResetIdlePath();
        ClearVisiblePickup();
    }

    private void ClearVisiblePickup()
    {
        visibleTarget = null;
        visiblePath = null;
        visibleSearch?.Dispose();
        visibleSearch = null;
        visiblePathIndex = 0;
    }

    private bool HasMiningClaim(VoxelItemDrop drop)
        => pawn.miningPickup != MiningPickupMode.Off && miningDrops.Exists(entry => entry.drop == drop);

    private bool HandleVisiblePickup()
    {
        using var marker = new Unity.Profiling.ProfilerMarker("PawnJobTracker.HandleVisiblePickup").Auto();
        float now = WorkTime;
        if (visibleTarget == null)
        {
            if (now < nextVisibleScan) return false;
            nextVisibleScan = now + 0.5f;
            float radius = pawn.data != null ? pawn.data.sightRadius : 15f;
            Vector3 position = pawn.transform.position;
            float best = radius * radius;
            foreach (var drop in VoxelItemDrop.ActiveDrops)
            {
                if (drop.World != pawn.World || drop.itemCount <= 0) continue;
                float distance = (drop.transform.position - position).sqrMagnitude;
                if (distance > best || !drop.IsReady || !pawn.CanStoreItem(drop.blockData) ||
                    (unreachableDrops.TryGetValue(drop, out float retry) && now < retry) ||
                    (drop.Miner != null && drop.Miner.JobTracker != null &&
                     drop.Miner.JobTracker.HasMiningClaim(drop)) ||
                    !drop.IsVisibleFrom(position)) continue;
                best = distance;
                visibleTarget = drop;
            }

            if (visibleTarget == null) return false;
            visiblePath = null;
        }

        if (!visibleTarget.IsReady || !pawn.CanStoreItem(visibleTarget.blockData) ||
            visibleTarget.TryCollectVisibleDrop(pawn))
        {
            ClearVisiblePickup();
            return false;
        }

        if (visiblePath == null)
        {
            Vector3 position = visibleTarget.transform.position;
            if (visibleSearch == null || visibleSearchWorld != pawn.World ||
                visibleSearchStart != pawn.LogicalGridPos ||
                (visibleSearchPosition - position).sqrMagnitude > 0.0625f)
            {
                visibleSearch?.Dispose();
                visibleSearchStart = pawn.LogicalGridPos;
                visibleSearchWorld = pawn.World;
                visibleSearchPosition = position;
                visibleSearch = VoxelPathHelper.BeginPickupPath(pawn, position, visibleTarget.IsVisibleFrom);
            }

            if (!visibleSearch.Step()) return true;
            visiblePath = visibleSearch.Result;
            visibleSearch = null;
            visiblePathIndex = 0;
        }

        if (visiblePath != null && visiblePathIndex < visiblePath.Count)
        {
            if (VoxelPathHelper.TryStartPathStep(pawn, visiblePath, visiblePathIndex))
            {
                visiblePathIndex++;
                return true;
            }
        }

        if (unreachableDrops.Count >= 64) unreachableDrops.Clear();
        unreachableDrops[visibleTarget] = now + 4f;
        ClearVisiblePickup();
        return false;
    }

    public void TrackMiningDrop(VoxelItemDrop drop, int order, ColonyWorkOrder shared = null)
    {
        if (pawn.IsControllable && pawn.miningPickup != MiningPickupMode.Off) miningDrops.Add((drop, order, shared));
    }

    internal bool CanMergeMiningDrops(VoxelItemDrop first, VoxelItemDrop second)
    {
        int a = -1, b = -1;
        for (int i = 0; i < miningDrops.Count; i++)
        {
            if (miningDrops[i].drop == first) a = i;
            if (miningDrops[i].drop == second) b = i;
        }

        if (a < 0 || b < 0) return a == b;
        return miningDrops[a].order == miningDrops[b].order && miningDrops[a].shared == miningDrops[b].shared;
    }

    internal void ForgetMergedMiningDrop(VoxelItemDrop drop)
    {
        miningDrops.RemoveAll(entry => entry.drop == drop);
        deferredMiningDrops.Remove(drop);
        if (pickupTarget != drop) return;
        pickupTarget = null;
        ResetIdlePath();
    }

    private static bool IsMiningOrderComplete(int order)
    {
        if (order == 0) return true;
        foreach (PawnJobTracker tracker in activeTrackers)
        {
            if (tracker.pawn == null || !tracker.pawn.isActiveAndEnabled ||
                (tracker.pawn.stats != null && tracker.pawn.stats.dead)) continue;
            if (IsJobInMiningOrder(tracker.currentJob, order) &&
                (tracker.currentDriver == null || !tracker.currentDriver.IsFinished)) return false;
            foreach (Job pending in tracker.pendingJobs)
                if (IsJobInMiningOrder(pending, order) && pending.FailCount <= 10)
                    return false;
        }

        return true;
    }

    private static bool IsJobInMiningOrder(Job job, int order)
        => job != null && job.Def == JobDef.Mine && job.MiningOrderId == order;

    private void ResetIdlePath()
    {
        idlePath = null;
        pickupSearch?.Dispose();
        pickupSearch = null;
        homeSearch?.Dispose();
        homeSearch = null;
        homeSearchZone = null;
        idlePathIndex = 0;
        idleRetry = 0f;
    }

    private bool TryFollowIdlePath()
    {
        if (idlePath == null || idlePathIndex >= idlePath.Count) return false;
        if (!VoxelPathHelper.TryStartPathStep(pawn, idlePath, idlePathIndex)) return false;
        idlePathIndex++;
        return true;
    }

    private bool HandleMiningPickup(float simDeltaTime)
    {
        using var marker = new Unity.Profiling.ProfilerMarker("PawnJobTracker.HandleMiningPickup").Auto();
        if (pawn.miningPickup == MiningPickupMode.Off)
        {
            miningDrops.Clear();
            deferredMiningDrops.Clear();
            warnedMiningPickupReasons.Clear();
            if (!ReferenceEquals(pickupTarget, null)) ResetIdlePath();
            pickupTarget = null;
            return false;
        }

        unfinishedPickupOrders.Clear();
        for (int i = 0; i < miningDrops.Count; i++)
        {
            var entry = miningDrops[i];
            if (entry.drop == null || entry.drop.itemCount <= 0)
            {
                if (!ReferenceEquals(entry.drop, null))
                {
                    deferredMiningDrops.Remove(entry.drop);
                }

                miningDrops.RemoveAt(i--);
                continue;
            }

            if (pawn.miningPickup == MiningPickupMode.AfterOrder)
            {
                if (entry.shared != null)
                {
                    if (!entry.shared.IsComplete && !entry.shared.IsCancelled) continue;
                }
                else if (unfinishedPickupOrders.Contains(entry.order)) continue;
                else if (!IsMiningOrderComplete(entry.order))
                {
                    unfinishedPickupOrders.Add(entry.order);
                    continue;
                }
            }

            if (deferredMiningDrops.TryGetValue(entry.drop, out float retryAt) && WorkTime < retryAt) continue;

            if (!pawn.CanStoreItem(entry.drop.blockData))
            {
                DeferMiningPickup(entry.drop, "inventory is full");
                continue;
            }

            if (pickupTarget != entry.drop)
            {
                pickupTarget = entry.drop;
                pickupWait = 0f;
                ResetIdlePath();
            }

            if (!pickupTarget.IsReady)
            {
                pickupWait += simDeltaTime;
                if (pickupWait < 5f) return true;
                DeferMiningPickup(entry.drop, "the drop is not ready");
                continue;
            }
            else
            {
                if (pickupTarget.TryCollectMiningDrop(pawn))
                {
                    if (entry.drop.itemCount <= 0)
                    {
                        deferredMiningDrops.Remove(entry.drop);
                        miningDrops.RemoveAt(i);
                    }
                    else DeferMiningPickup(entry.drop, "inventory is full");

                    pickupTarget = null;
                    ResetIdlePath();
                    return true;
                }
                else
                {
                    if (TryFollowIdlePath()) return true;
                    Vector3 position = pickupTarget.transform.position;
                    if (pickupSearch == null || pickupSearchWorld != pawn.World ||
                        pickupSearchStart != pawn.LogicalGridPos ||
                        (pickupSearchPosition - position).sqrMagnitude > 0.0625f)
                    {
                        pickupSearch?.Dispose();
                        pickupSearchStart = pawn.LogicalGridPos;
                        pickupSearchWorld = pawn.World;
                        pickupSearchPosition = position;
                        pickupSearch = VoxelPathHelper.BeginPickupPath(pawn, position);
                    }

                    if (!pickupSearch.Step()) return true;
                    idlePath = pickupSearch.Result;
                    pickupSearch = null;
                    idlePathIndex = 0;
                    if (TryFollowIdlePath()) return true;
                    DeferMiningPickup(entry.drop, "the drop cannot be reached");
                    continue;
                }
            }
        }

        if (!ReferenceEquals(pickupTarget, null)) ResetIdlePath();
        pickupTarget = null;
        return false;
    }

    private void DeferMiningPickup(VoxelItemDrop drop, string reason)
    {
        deferredMiningDrops[drop] = WorkTime + 5f;
        if (warnedMiningPickupReasons.Add(reason))
            Debug.LogWarning($"{pawn.DisplayName}: mining pickup delayed because {reason}; it will be retried.", pawn);
        if (pickupTarget != drop) return;
        pickupTarget = null;
        ResetIdlePath();
    }

    public int CountReservedBlocks(BlockData block)
    {
        int count = 0;
        if (currentJob != null && currentJob.Def == JobDef.Place && currentJob.BlockToPlace == block &&
            (currentDriver == null || !currentDriver.IsFinished))
            count++;
        if (currentJob != null && currentJob.Def == JobDef.Place && currentJob.BlockToPlace == null &&
            (currentDriver == null || !currentDriver.IsFinished))
        {
            foreach (InventorySlot slot in pawn.inventory)
            {
                if (slot == null || slot.IsEmpty || !slot.block.CanPlace) continue;
                if (slot.block == block) count++;
                break;
            }
        }

        foreach (var pendingJob in pendingJobs)
        {
            if (pendingJob.Def == JobDef.Place && pendingJob.BlockToPlace == block) count++;
        }

        return count;
    }

    internal BlockData PathBuildingMaterial()
    {
        var seen = new HashSet<BlockData>();
        foreach (InventorySlot slot in pawn.inventory)
        {
            if (slot == null || slot.IsEmpty || !slot.block.CanPlace || slot.block.isLiquid ||
                slot.block.boundsMin != Vector3.zero || slot.block.boundsMax != Vector3.one ||
                slot.block.voxelModel != null || !seen.Add(slot.block)) continue;
            int reserved = CountReservedBlocks(slot.block);
            if (currentJob?.Def == JobDef.Trade && currentJob.TradeStack != null &&
                currentJob.TradeStack.block == slot.block)
                reserved += currentJob.TradeStack.count;
            if (pawn.CountItem(slot.block) > reserved) return slot.block;
        }

        return null;
    }

    internal int PathBuildingBlockCount()
    {
        var seen = new HashSet<BlockData>();
        int count = 0;
        foreach (InventorySlot slot in pawn.inventory)
        {
            if (slot == null || slot.IsEmpty || !slot.block.CanPlace || slot.block.isLiquid ||
                slot.block.boundsMin != Vector3.zero || slot.block.boundsMax != Vector3.one ||
                slot.block.voxelModel != null || !seen.Add(slot.block)) continue;
            int reserved = CountReservedBlocks(slot.block);
            if (currentJob?.Def == JobDef.Trade && currentJob.TradeStack != null &&
                currentJob.TradeStack.block == slot.block)
                reserved += currentJob.TradeStack.count;
            count += Mathf.Max(0, pawn.CountItem(slot.block) - reserved);
        }

        return count;
    }

    internal bool IsCurrentJobTarget(Vector3Int cell) =>
        currentJob != null && currentJob.Def != JobDef.Move && currentJob.TargetGrid == cell;

    public bool TryReassignBuildJob(Job blockedJob)
    {
        PawnJobTracker best = null;
        Job replacement = null;
        float bestDistance = Vector3.SqrMagnitude((Vector3)blockedJob.TargetGrid - pawn.transform.position);
        foreach (PawnJobTracker tracker in activeTrackers)
        {
            if (tracker == this || tracker.pawn == null || !tracker.pawn.isActiveAndEnabled ||
                tracker.pawn.IsPossessed || (tracker.pawn.stats != null && tracker.pawn.stats.dead) ||
                !tracker.pawn.HasItem(blockedJob.BlockToPlace)) continue;
            float distance = Vector3.SqrMagnitude((Vector3)blockedJob.TargetGrid - tracker.pawn.transform.position);
            if (distance >= bestDistance) continue;

            Job candidate = tracker.pendingJobs.Find(j => j.Def == JobDef.Place &&
                                                          j.BuildPlanId == blockedJob.BuildPlanId &&
                                                          j.BuildPhase == blockedJob.BuildPhase &&
                                                          j.BlockToPlace == blockedJob.BlockToPlace);
            if (candidate == null) continue;
            best = tracker;
            replacement = candidate;
            bestDistance = distance;
        }

        if (best == null) return false;
        best.pendingJobs.Remove(replacement);
        pendingJobs.Add(replacement);
        best.pendingJobs.Add(blockedJob);
        return true;
    }

    public void ExecuteTracker(float simDeltaTime)
    {
        if (pawn.IsPossessed || simDeltaTime <= 0f) return;
        if (!pawn.IsControllable)
        {
            if (pawn.IsMoving) return;
            if (currentDriver == null || currentDriver.IsFinished) StartNextJob();
            currentDriver.Execute(simDeltaTime);
            return;
        }

        if (!IsCraftingAtStation && pawn.DistanceToAllowedArea(pawn.LogicalGridPos) > 0)
        {
            if (pawn.IsMoving) return;
            if (allowedEntryPath == null || allowedEntryStep >= allowedEntryPath.Count)
            {
                if (allowedSearch == null)
                {
                    allowedEntryRetry -= simDeltaTime;
                    if (allowedEntryRetry > 0f) return;
                }

                if (allowedSearch == null || allowedSearchStart != pawn.LogicalGridPos ||
                    allowedSearchWorld != pawn.World)
                {
                    allowedSearch?.Dispose();
                    allowedSearchStart = pawn.LogicalGridPos;
                    allowedSearchWorld = pawn.World;
                    using (AllowedPathMarker.Auto()) allowedSearch = VoxelPathHelper.BeginPathIntoAllowedArea(pawn);
                }

                if (!allowedSearch.Step()) return;
                allowedEntryPath = allowedSearch.Result;
                allowedSearch.Dispose();
                allowedSearch = null;
                allowedEntryStep = 0;
                allowedEntryRetry = 2f;
            }

            if (allowedEntryPath != null && allowedEntryStep < allowedEntryPath.Count)
            {
                if (VoxelPathHelper.TryStartPathStep(pawn, allowedEntryPath, allowedEntryStep, true))
                {
                    allowedEntryStep++;
                }
                else allowedEntryPath = null;
            }

            return;
        }

        if (allowedEntryPath != null || allowedSearch != null) InvalidatePath();
        if (currentDriver != null && currentDriver.IsFinished) RefreshWorkPriorities();
        if (currentJob?.Bill != null && currentDriver != null && currentDriver.IsFinished)
        {
            if (currentJob.FailCount > 0)
            {
                if (deferredCraftBills.Count >= 128) deferredCraftBills.Clear();
                deferredCraftBills[currentJob.Bill] = WorkTime + 10f;
            }

            currentJob = null;
            currentDriver.InvalidatePath();
            currentDriver = null;
        }

        if (currentJob?.WorkOrder != null && currentDriver.IsFinished) ReleaseSharedJob(true);
        if (currentJob?.TreeZone != null && currentDriver.IsFinished)
        {
            if (currentJob.FailCount > 0)
            {
                if (deferredTreeTargets.Count >= 1024) deferredTreeTargets.Clear();
                deferredTreeTargets[currentJob.TargetGrid] = WorkTime + 10f;
            }

            currentJob = null;
            currentDriver.InvalidatePath();
            currentDriver = null;
        }

        if (currentJob?.GrowZone != null && currentDriver.IsFinished)
        {
            if (currentJob.FailCount > 0)
            {
                if (deferredGrowingTiles.Count >= 1024) deferredGrowingTiles.Clear();
                deferredGrowingTiles[currentJob.TargetGrid] = WorkTime + 10f;
            }

            currentJob = null;
            currentDriver.InvalidatePath();
            currentDriver = null;
        }

        bool idleJob = currentJob == null || currentJob.Def == JobDef.Wander ||
                       currentDriver == null || currentDriver.IsFinished;
        if (idleJob)
        {
            if (pawn.IsMoving) return;
            if (HandleMiningPickup(simDeltaTime)) return;
            if (pendingJobs.Count == 0 && TryStartPrioritizedWork())
            {
                ClearVisiblePickup();
                currentDriver.Execute(simDeltaTime);
                return;
            }

            if (pendingJobs.Count == 0 && pawn.collectVisibleDropsWhenIdle)
            {
                if (HandleVisiblePickup())
                {
                    ResetIdlePath();
                    return;
                }
            }
            else ClearVisiblePickup();

            if (pendingJobs.Count == 0 && pawn.returnHomeWhenIdle && pawn.TryGetHome(out PawnZone home) &&
                (!home.Contains(pawn.LogicalGridPos) || !pawn.AllowsPathCell(pawn.LogicalGridPos)))
            {
                if (TryFollowIdlePath()) return;
                if (homeSearch == null) idleRetry -= simDeltaTime;
                if (idleRetry <= 0f || homeSearch != null)
                {
                    if (homeSearch == null || homeSearchStart != pawn.LogicalGridPos ||
                        homeSearchWorld != pawn.World || homeSearchZone != home)
                    {
                        homeSearch?.Dispose();
                        homeSearchStart = pawn.LogicalGridPos;
                        homeSearchWorld = pawn.World;
                        homeSearchZone = home;
                        using (HomePathMarker.Auto()) homeSearch = VoxelPathHelper.BeginPathToZone(pawn, home);
                    }

                    if (!homeSearch.Step()) return;
                    idlePath = homeSearch.Result;
                    homeSearch.Dispose();
                    homeSearch = null;
                    idlePathIndex = 0;
                    idleRetry = 2f;
                    if (TryFollowIdlePath()) return;
                }

                // If home is outside the reachable allowed area, wander where the pawn is permitted.
                if (!pawn.HasAllowedZones) return;
            }
            else if (homeSearch != null)
            {
                homeSearch.Dispose();
                homeSearch = null;
            }
        }

        if (currentJob == null || currentDriver == null || currentDriver.IsFinished ||
            (currentJob.Def == JobDef.Wander && pendingJobs.Count > 0 && !pawn.IsMoving))
        {
            if (pendingJobs.Count > 0) ResetIdlePath();
            StartNextJob();
        }

        if (currentDriver != null)
        {
            currentDriver.Execute(simDeltaTime);
        }
    }

    private void StartNextJob()
    {
        currentDriver?.InvalidatePath();
        currentJob = GetBestJob();

        if (currentJob == null)
        {
            currentJob = new Job(JobDef.Wander);
        }
        else
        {
            pendingJobs.Remove(currentJob);
        }

        currentDriver = CreateDriver(currentJob.Def);
        currentDriver.Bind(pawn, currentJob);
    }

    private Job GetBestJob()
    {
        if (pendingJobs.Count == 0) return null;

        // Clean up unreachable jobs so they don't permanently clog the system
        pendingJobs.RemoveAll(j => j.FailCount > 10);
        if (pendingJobs.Count == 0) return null;

        Vector3 pawnPos = pawn.transform.position;

        // 1. Prioritize MINING (Clear the area before building)
        Job bestMineJob = null;
        foreach (Job pendingJob in pendingJobs)
        {
            if (pendingJob.Def == JobDef.Mine &&
                (bestMineJob == null || IsBetterMineJob(pendingJob, bestMineJob, pawnPos)))
                bestMineJob = pendingJob;
        }

        if (bestMineJob != null) return bestMineJob;

        // 2. Proceed to PLACING
        Job bestPlaceJob = null;
        foreach (Job pendingJob in pendingJobs)
        {
            if (pendingJob.Def == JobDef.Place &&
                (bestPlaceJob == null || IsBetterPlaceJob(pendingJob, bestPlaceJob, pawnPos)))
                bestPlaceJob = pendingJob;
        }

        if (bestPlaceJob != null) return bestPlaceJob;

        // 3. Fallback for Move/Wander or custom jobs (First-In-First-Out)
        return pendingJobs[0];
    }

    private static bool IsBetterMineJob(Job candidate, Job current, Vector3 pawnPos)
    {
        if (candidate.TargetGrid.y != current.TargetGrid.y)
            return candidate.TargetGrid.y > current.TargetGrid.y;
        if (candidate.FailCount != current.FailCount)
            return candidate.FailCount < current.FailCount;

        float candidateDistance = Vector3.SqrMagnitude((Vector3)candidate.TargetGrid - pawnPos);
        float currentDistance = Vector3.SqrMagnitude((Vector3)current.TargetGrid - pawnPos);
        return candidateDistance < currentDistance;
    }

    private static bool IsBetterPlaceJob(Job candidate, Job current, Vector3 pawnPos)
    {
        if (candidate.BuildPlanId != current.BuildPlanId)
            return candidate.BuildPlanId < current.BuildPlanId;

        if (candidate.BuildPlanId != 0)
        {
            if (candidate.BuildPhase != current.BuildPhase)
                return candidate.BuildPhase < current.BuildPhase;
            if (candidate.FailCount != current.FailCount)
                return candidate.FailCount < current.FailCount;
            return Vector3.SqrMagnitude((Vector3)candidate.TargetGrid - pawnPos) <
                   Vector3.SqrMagnitude((Vector3)current.TargetGrid - pawnPos);
        }

        if (candidate.TargetGrid.y != current.TargetGrid.y)
            return candidate.TargetGrid.y < current.TargetGrid.y;
        if (candidate.FailCount != current.FailCount)
            return candidate.FailCount < current.FailCount;
        return candidate.BuildOrder < current.BuildOrder;
    }

    private JobDriver CreateDriver(JobDef def)
    {
        switch (def)
        {
            case JobDef.Wander: return new JobDriver_Wander();
            case JobDef.Move: return new JobDriver_Move();
            case JobDef.Trade: return new JobDriver_Trade();
            case JobDef.Hunt: return new JobDriver_Hunt();
            case JobDef.Craft: return new JobDriver_Craft();
            case JobDef.Grow: return new JobDriver_Grow();
            case JobDef.Mine: return new JobDriver_Mine();
            case JobDef.Place: return new JobDriver_Place();
            default: return new JobDriver_Wander();
        }
    }
}