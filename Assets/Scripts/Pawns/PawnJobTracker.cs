using System.Collections.Generic;
using UnityEngine;

public class PawnJobTracker
{
    private static readonly HashSet<PawnJobTracker> activeTrackers = new HashSet<PawnJobTracker>();

    private Pawn pawn;
    internal Pawn Pawn => pawn;
    private Job currentJob;
    private JobDriver currentDriver;

    private List<Job> pendingJobs = new List<Job>();
    private readonly List<(VoxelItemDrop drop, int order, ColonyWorkOrder shared)> miningDrops =
        new List<(VoxelItemDrop, int, ColonyWorkOrder)>();
    private readonly List<ColonyWorkOrder> workOrders = new List<ColonyWorkOrder>();
    private float nextWorkPoll;
    private VoxelItemDrop visibleTarget;
    private List<Vector3Int> visiblePath;
    private int visiblePathIndex;
    private float nextVisibleScan;
    private readonly Dictionary<VoxelItemDrop, float> unreachableDrops = new Dictionary<VoxelItemDrop, float>();
    private VoxelItemDrop pickupTarget;
    private List<Vector3Int> idlePath;
    private int idlePathIndex;
    private float idleRetry;
    private List<Vector3Int> allowedEntryPath;
    private int allowedEntryStep;
    private float allowedEntryRetry;
    private float pickupWait;
    private readonly HashSet<int> unfinishedPickupOrders = new HashSet<int>();
    private float nextHuntPoll;
    private readonly Dictionary<Pawn, float> deferredHunts = new Dictionary<Pawn, float>();

    public bool IsCraftingAtStation => currentJob?.Def == JobDef.Craft &&
        currentDriver is JobDriver_Craft craft && !craft.IsFinished && craft.AtStation;

    public string CraftStatus(Vector3Int station) =>
        currentJob?.Def == JobDef.Craft && currentJob.TargetGrid == station &&
        currentDriver is JobDriver_Craft craft && !craft.IsFinished ? craft.Status : null;

    internal static bool IsCraftStationOccupied(PawnJobTracker worker, Vector3Int station)
    {
        foreach (var tracker in activeTrackers)
            if (tracker != worker && tracker.pawn != null && tracker.pawn.World == worker.pawn.World &&
                tracker.pawn.isActiveAndEnabled && tracker.currentDriver is JobDriver_Craft craft &&
                !craft.IsFinished && craft.HasStation &&
                tracker.currentJob.TargetGrid == station) return true;
        return false;
    }

    public bool CancelCraft(Vector3Int station)
    {
        int removed = pendingJobs.RemoveAll(job => job.Def == JobDef.Craft && job.TargetGrid == station);
        if (currentJob?.Def == JobDef.Craft && currentJob.TargetGrid == station &&
            currentDriver != null && !currentDriver.IsFinished)
        {
            currentJob = null;
            currentDriver = null;
            removed++;
        }
        return removed > 0;
    }

    public PawnJobTracker(Pawn pawn)
    {
        this.pawn = pawn;
        activeTrackers.Add(this);
    }

    public ColonySave.TrackerState CaptureState(Dictionary<ColonyWorkOrder, int> orderIds)
    {
        var state = new ColonySave.TrackerState();
        foreach (var order in workOrders)
            if (orderIds.TryGetValue(order, out int id)) state.assignedOrders.Add(id);
        foreach (var job in pendingJobs) state.queued.Add(ColonySave.JobState.Capture(job));
        if (currentJob != null && currentDriver != null)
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
            state.pickups.Add(new ColonySave.PickupState { drop = entry.drop.GetInstanceID(), legacyOrder = entry.order, order = order });
        }
        return state;
    }

    public void RestoreState(ColonySave.TrackerState state, Dictionary<int, ColonyWorkOrder> orders,
        Dictionary<int, VoxelItemDrop> drops, Dictionary<int, Pawn> pawns = null)
    {
        foreach (int id in state.assignedOrders) orders[id].RestoreWorker(this);
        foreach (var job in state.queued) QueueJob(job.Restore(pawns));
        currentJob = state.activeOrder != 0 ? orders[state.activeOrder].RestoreClaim(state.activeTask, this) : state.active?.Restore(pawns);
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

    private static float WorkTime => SimulationClock.Instance != null ? SimulationClock.Instance.SimulationTime : Time.time;

    private void ReleaseSharedJob(bool attempted)
    {
        currentJob?.WorkOrder?.Release(this, currentJob, attempted, WorkTime);
        currentJob = null;
        currentDriver = null;
        ResetIdlePath();
    }

    private bool TryStartSharedJob()
    {
        float now = WorkTime;
        if (workOrders.Count == 0 || now < nextWorkPoll) return false;
        nextWorkPoll = now + 0.35f;
        // Clear terrain before building when a worker is on both types of order.
        for (int pass = 0; pass < 2; pass++)
        foreach (var order in workOrders)
        {
            if ((order.Kind == JobDef.Mine) != (pass == 0)) continue;
            Job claim = order.TryClaim(this, now);
            if (claim == null) continue;
            ResetIdlePath();
            currentJob = claim;
            currentDriver = CreateDriver(claim.Def);
            currentDriver.Bind(pawn, claim);
            return true;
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
            if (best != null && ((!manual && bestManual) || (manual == bestManual && candidateDistance >= distance))) continue;
            best = prey;
            bestManual = manual;
            distance = candidateDistance;
        }
        if (best == null) return false;
        currentJob = new Job(JobDef.Hunt) { HuntTarget = best, ManualHunt = bestManual };
        currentDriver = CreateDriver(JobDef.Hunt);
        currentDriver.Bind(pawn, currentJob);
        return true;
    }
    internal void DeferHunt(Pawn prey)
    {
        if (deferredHunts.Count >= 64) deferredHunts.Clear();
        deferredHunts[prey] = WorkTime + 10f;
    }

    public void PauseSharedWork()
    {
        if (currentJob?.WorkOrder != null) ReleaseSharedJob(false);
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
        currentJob = null;
        currentDriver = null;
        ResetIdlePath();
    }

    public void InvalidatePath()
    {
        if (currentDriver != null) currentDriver.InvalidatePath();
        allowedEntryPath = null;
        allowedEntryRetry = 0f;
        ResetIdlePath();
        ClearVisiblePickup();
    }

    private void ClearVisiblePickup()
    {
        visibleTarget = null;
        visiblePath = null;
        visiblePathIndex = 0;
    }

    private bool HasMiningClaim(VoxelItemDrop drop)
        => pawn.miningPickup != MiningPickupMode.Off && miningDrops.Exists(entry => entry.drop == drop);

    private bool HandleVisiblePickup()
    {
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
                if (!drop.IsReady || drop.World != pawn.World || !pawn.CanStoreItem(drop.blockData) ||
                    (unreachableDrops.TryGetValue(drop, out float retry) && now < retry) ||
                    (drop.Miner != null && drop.Miner.JobTracker != null && drop.Miner.JobTracker.HasMiningClaim(drop)))
                    continue;
                float distance = (drop.transform.position - position).sqrMagnitude;
                if (distance > best || !drop.IsVisibleFrom(position)) continue;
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
            visiblePath = VoxelPathHelper.FindPickupPath(pawn, visibleTarget.transform.position, visibleTarget.IsVisibleFrom);
            visiblePathIndex = 0;
        }
        if (visiblePath != null && visiblePathIndex < visiblePath.Count)
        {
            Vector3Int next = visiblePath[visiblePathIndex];
            if (pawn.AllowsPathCell(next) && VoxelPathHelper.IsWalkable(pawn.World, next))
            {
                pawn.StartMovingTo(next);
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
                if (IsJobInMiningOrder(pending, order) && pending.FailCount <= 10) return false;
        }
        return true;
    }

    private static bool IsJobInMiningOrder(Job job, int order)
        => job != null && job.Def == JobDef.Mine && job.MiningOrderId == order;

    private void ResetIdlePath()
    {
        idlePath = null;
        idlePathIndex = 0;
        idleRetry = 0f;
    }

    private bool TryFollowIdlePath()
    {
        if (idlePath == null || idlePathIndex >= idlePath.Count) return false;
        Vector3Int next = idlePath[idlePathIndex];
        if (!pawn.AllowsPathCell(next) || !VoxelPathHelper.IsWalkable(pawn.World, next)) return false;
        pawn.StartMovingTo(next);
        idlePathIndex++;
        return true;
    }

    private bool HandleMiningPickup(float simDeltaTime)
    {
        if (pawn.miningPickup == MiningPickupMode.Off)
        {
            miningDrops.Clear();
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
            }
            else
            {
                if (!pickupTarget.TryCollectMiningDrop(pawn))
                {
                    if (TryFollowIdlePath()) return true;
                    idlePath = VoxelPathHelper.FindPickupPath(pawn, pickupTarget.transform.position);
                    idlePathIndex = 0;
                    if (TryFollowIdlePath()) return true;
                }
            }

            miningDrops.RemoveAt(i);
            pickupTarget = null;
            ResetIdlePath();
            return true;
        }
        if (!ReferenceEquals(pickupTarget, null)) ResetIdlePath();
        pickupTarget = null;
        return false;
    }

    public int CountReservedBlocks(BlockData block)
    {
        int count = 0;
        if (currentJob != null && currentJob.Def == JobDef.Place && currentJob.BlockToPlace == block &&
            (currentDriver == null || !currentDriver.IsFinished))
            count++;

        foreach (var pendingJob in pendingJobs)
        {
            if (pendingJob.Def == JobDef.Place && pendingJob.BlockToPlace == block) count++;
        }
        return count;
    }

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
                j.BuildPlanId == blockedJob.BuildPlanId && j.BuildPhase == blockedJob.BuildPhase &&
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
                allowedEntryRetry -= simDeltaTime;
                if (allowedEntryRetry > 0f) return;
                allowedEntryPath = VoxelPathHelper.FindPathIntoAllowedArea(pawn);
                allowedEntryStep = 0;
                allowedEntryRetry = 2f;
            }
            if (allowedEntryPath != null && allowedEntryStep < allowedEntryPath.Count)
            {
                Vector3Int next = allowedEntryPath[allowedEntryStep];
                if (pawn.AllowsPathCell(next, true) && VoxelPathHelper.IsWalkable(pawn.World, next))
                {
                    pawn.StartMovingTo(next);
                    allowedEntryStep++;
                }
                else allowedEntryPath = null;
            }
            return;
        }
        if (allowedEntryPath != null) InvalidatePath();
        if (currentJob?.WorkOrder != null && currentDriver.IsFinished) ReleaseSharedJob(true);

        bool idleJob = currentJob == null || currentJob.Def == JobDef.Wander ||
            currentDriver == null || currentDriver.IsFinished;
        if (idleJob)
        {
            if (pawn.IsMoving) return;
            if (HandleMiningPickup(simDeltaTime)) return;
            if (pendingJobs.Count == 0 && TryStartHunt())
            {
                ClearVisiblePickup();
                currentDriver.Execute(simDeltaTime);
                return;
            }
            if (pendingJobs.Count == 0 && TryStartSharedJob())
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
                idleRetry -= simDeltaTime;
                if (idleRetry <= 0f)
                {
                    idlePath = VoxelPathHelper.FindPathToZone(pawn, home);
                    idlePathIndex = 0;
                    idleRetry = 2f;
                    if (TryFollowIdlePath()) return;
                }
                // If home is outside the reachable allowed area, wander where the pawn is permitted.
                if (!pawn.HasAllowedZones) return;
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
            case JobDef.Mine: return new JobDriver_Mine();
            case JobDef.Place: return new JobDriver_Place();
            default: return new JobDriver_Wander();
        }
    }
}