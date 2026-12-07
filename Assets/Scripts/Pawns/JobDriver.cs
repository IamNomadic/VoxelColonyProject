using System.Collections.Generic;
using UnityEngine;

public abstract class JobDriver
{
    protected Pawn pawn;
    protected Job job;
    public bool IsFinished { get; protected set; }

    // Pathfinding Storage
    protected List<Vector3Int> currentPath;
    protected int pathIndex;
    private VoxelPathHelper.PathSearch pendingPath;
    private VoxelWorld pendingWorld;
    private Vector3Int pendingStart, pendingTarget;
    private int pendingKind;

    private protected bool RequestPath(Vector3Int target, int kind, System.Func<VoxelPathHelper.PathSearch> begin,
        out List<Vector3Int> result)
    {
        result = null;
        if (pendingPath == null || pendingWorld != pawn.World || pendingStart != pawn.LogicalGridPos ||
            pendingTarget != target || pendingKind != kind)
        {
            CancelPendingPath();
            pendingWorld = pawn.World;
            pendingStart = pawn.LogicalGridPos;
            pendingTarget = target;
            pendingKind = kind;
            pendingPath = begin();
        }
        if (!pendingPath.Step()) return false;
        result = pendingPath.Result;
        CancelPendingPath();
        return true;
    }

    protected void CancelPendingPath()
    {
        pendingPath?.Dispose();
        pendingPath = null;
        pendingWorld = null;
    }

    public virtual void Bind(Pawn pawn, Job job)
    {
        CancelPendingPath();
        this.pawn = pawn;
        this.job = job;
        this.IsFinished = false;

        this.currentPath = null;
        this.pathIndex = 0;
    }

    public virtual void InvalidatePath()
    {
        CancelPendingPath();
        currentPath = null;
        pathIndex = 0;
    }

    public virtual void CaptureState(ColonySave.TrackerState state) => state.finished = IsFinished;
    public virtual void RestoreState(ColonySave.TrackerState state) => IsFinished = state.finished;

    public abstract void Execute(float simDeltaTime);
}

internal sealed class JobDriver_Craft : JobDriver
{
    private float progress;
    private float blockedTime;
    private float retry;
    private bool working;
    public bool AtStation => !pawn.IsMoving &&
        (job.Recipe != null && job.Recipe.tier == 0 ||
         VoxelPathHelper.CanReachForTrade(pawn.LogicalGridPos, job.TargetGrid));
    public bool HasStation => job.Recipe != null && job.Recipe.tier > 0 && working && AtStation;
    public string Status { get; private set; } = "Travelling to station";

    public override void Execute(float simDeltaTime)
    {
        if (IsFinished || simDeltaTime <= 0f) return;
        if (job.Bill != null && pawn.World.IsBlockPositionLoaded(job.TargetGrid) &&
            !pawn.World.Crafting.CanWork(job.Bill, pawn))
        {
            IsFinished = true;
            return;
        }
        if (job.Recipe == null || !job.Recipe.IsValid(out _))
        {
            Debug.LogWarning($"{pawn.DisplayName}: crafting stopped because the recipe is invalid.", pawn);
            IsFinished = true;
            return;
        }
        bool handCrafting = job.Recipe.tier == 0;
        Vector3Int craftingPosition = handCrafting ? pawn.LogicalGridPos : job.TargetGrid;
        if (!pawn.World.IsBlockPositionLoaded(craftingPosition))
        {
            Status = "Waiting for crafting terrain";
            return;
        }
        if (!handCrafting && (job.CraftStation == null ||
            pawn.World.GetBlock(job.TargetGrid) != job.CraftStation ||
            !job.Recipe.CanCraftAt(job.CraftStation)))
        {
            Debug.LogWarning($"{pawn.DisplayName}: crafting stopped because the station or recipe is invalid.", pawn);
            IsFinished = true;
            return;
        }
        if (pawn.IsMoving) return;
        if (!handCrafting && !VoxelPathHelper.CanReachForTrade(pawn.LogicalGridPos, job.TargetGrid))
        {
            working = false;
            Status = "Travelling to station";
            if (currentPath == null || pathIndex >= currentPath.Count)
            {
                if (retry > 0f) blockedTime += simDeltaTime;
                if (blockedTime >= 8f)
                {
                    Debug.LogWarning($"{pawn.DisplayName}: cannot reach the crafting station.", pawn);
                    job.FailCount++;
                    IsFinished = true;
                    return;
                }
                retry -= simDeltaTime;
                if (retry > 0f) return;
                if (!RequestPath(job.TargetGrid, 0, () => VoxelPathHelper.BeginTradePath(pawn, job.TargetGrid), out currentPath)) return;
                pathIndex = 0;
                retry = 1f;
            }
            if (currentPath == null || pathIndex >= currentPath.Count) return;
            if (VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
            {
                pathIndex++;
                blockedTime = 0f;
            }
            else InvalidatePath();
            return;
        }

        CancelPendingPath();
        if (!TryTakeIngredients(job.Recipe, pawn.World, craftingPosition, false))
        {
            FailMissingIngredients();
            return;
        }
        if (!handCrafting && !working && PawnJobTracker.IsCraftStationOccupied(pawn.JobTracker, job.TargetGrid))
        {
            Status = "Waiting for another crafter";
            return;
        }
        working = true;
        blockedTime = 0f;
        progress += simDeltaTime;
        Status = $"Crafting {job.Recipe.name}: {Mathf.Min(100, Mathf.FloorToInt(progress / job.Recipe.craftSeconds * 100f))}%";
        if (progress < job.Recipe.craftSeconds) return;
        if (!TryTakeIngredients(job.Recipe, pawn.World, craftingPosition, true))
        {
            FailMissingIngredients();
            return;
        }
        int remaining = pawn.StoreItem(job.Recipe.output, job.Recipe.outputCount);
        while (remaining > 0)
        {
            int count = Mathf.Min(remaining, job.Recipe.output.maxToolUses > 0 ? 1 : 64);
            var drop = new GameObject("Crafted Item").AddComponent<VoxelItemDrop>();
            drop.Initialize(job.Recipe.output, pawn.transform.position + Vector3.up * 0.5f, pawn.World, count);
            remaining -= count;
        }
        if (job.Bill != null) pawn.World.Crafting.Complete(job.Bill);
        IsFinished = true;
    }

    private void FailMissingIngredients()
    {
        Debug.LogWarning($"{pawn.DisplayName}: crafting {job.Recipe.name} stopped because nearby ingredients are missing.", pawn);
        job.FailCount++;
        IsFinished = true;
    }

    internal static bool TryTakeIngredients(CraftingRecipe recipe, VoxelWorld world, Vector3Int station, bool consume,
        Pawn arrivingWorker = null)
    {
        if (recipe == null || world == null || !recipe.IsValid(out _)) return false;
        var needed = recipe.RequiredItems();
        var donors = new List<Pawn>();
        foreach (var candidate in Pawn.ActivePawns)
        {
            if (candidate == null || !candidate.isActiveAndEnabled || !candidate.IsControllable ||
                candidate.World != world || (candidate.stats != null && candidate.stats.dead)) continue;
            Vector3Int pos = candidate.LogicalGridPos;
            if (candidate.IsPossessed)
            {
                if (world.player == null) continue;
                pos = Vector3Int.FloorToInt(world.player.position);
            }
            if (!world.IsBlockPositionLoaded(pos) ||
                ((pos - station).sqrMagnitude > 25 && (consume || candidate != arrivingWorker))) continue;
            donors.Add(candidate);
            foreach (var slot in candidate.inventory)
                if (slot != null && !slot.IsEmpty && needed.TryGetValue(slot.block, out int count))
                    needed[slot.block] = Mathf.Max(0, count - slot.count);
        }
        foreach (int count in needed.Values)
            if (count > 0) return false;
        if (!consume) return true;
        needed = recipe.RequiredItems();
        foreach (var donor in donors)
            foreach (var slot in donor.inventory)
            {
                if (slot == null || slot.IsEmpty || !needed.TryGetValue(slot.block, out int count) || count == 0) continue;
                int amount = Mathf.Min(count, slot.count);
                needed[slot.block] = count - amount;
                slot.count -= amount;
                if (slot.count == 0) slot.Clear();
            }
        return true;
    }

    public override void CaptureState(ColonySave.TrackerState state)
    {
        base.CaptureState(state);
        state.progress = progress;
        state.blockedTime = blockedTime;
        state.craftWorking = working;
    }

    public override void RestoreState(ColonySave.TrackerState state)
    {
        base.RestoreState(state);
        progress = state.progress;
        blockedTime = state.blockedTime;
        working = state.craftWorking;
    }
}

internal sealed class JobDriver_Hunt : JobDriver
{
    private const float RepathInterval = 0.25f;
    private float retry;
    private float attackTime;
    private float unreachableTime;
    private Vector3Int destination;
    private Vector3Int fallbackGoal, fallbackTarget;
    private bool huntingFallback;

    public override void InvalidatePath()
    {
        base.InvalidatePath();
        huntingFallback = false;
    }

    public override void Execute(float simDeltaTime)
    {
        Pawn prey = job.HuntTarget;
        if (prey == null || !prey.CanBeHuntedBy(pawn, job.ManualHunt))
        {
            IsFinished = true;
            return;
        }

        if (!pawn.World.IsBlockPositionLoaded(prey.LogicalGridPos))
        {
            IsFinished = true;
            return;
        }

        retry -= simDeltaTime;
        Vector3Int preyCell = Vector3Int.FloorToInt(prey.transform.position);
        Vector3Int hunterCell = Vector3Int.FloorToInt(pawn.transform.position);
        if (VoxelPathHelper.CanReachForTrade(hunterCell, preyCell))
        {
            CancelPendingPath();
            huntingFallback = false;
            unreachableTime = 0f;
            attackTime += simDeltaTime;
            if (attackTime >= 1f)
            {
                attackTime = 0f;
                prey.PunchPreyForHunt(pawn);
                IsFinished = prey.stats == null || prey.stats.dead;
            }

            return;
        }

        if (pawn.IsMoving) return;

        Vector3Int goal = prey.LogicalGridPos;
        if (huntingFallback && (fallbackTarget != goal || fallbackGoal != preyCell))
        {
            huntingFallback = false;
            CancelPendingPath();
            retry = 0f;
        }
        bool hasRoute = currentPath != null && pathIndex < currentPath.Count;
        if (!huntingFallback && retry <= 0f && (!hasRoute || destination != goal))
        {
            if (!RequestPath(goal, 0, () => VoxelPathHelper.BeginTradePath(pawn, goal), out var route)) return;
            if ((route == null || route.Count == 0) && preyCell != goal)
            {
                fallbackGoal = preyCell;
                fallbackTarget = goal;
                huntingFallback = true;
            }
            if (route != null && route.Count > 0)
            {
                destination = goal;
                currentPath = route;
                pathIndex = 0;
            }
            retry = RepathInterval;
        }

        if (huntingFallback)
        {
            if (!RequestPath(fallbackGoal, 1, () => VoxelPathHelper.BeginTradePath(pawn, fallbackGoal), out var fallback)) return;
            huntingFallback = false;
            if (fallback != null && fallback.Count > 0)
            {
                destination = goal;
                currentPath = fallback;
                pathIndex = 0;
            }
        }

        // Keep advancing on the last usable route while waiting to refresh a moving target.
        if (currentPath != null && pathIndex < currentPath.Count)
        {
            if (VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
            {
                pathIndex++;
                unreachableTime = 0f;
                return;
            }
            InvalidatePath();
        }

        unreachableTime += simDeltaTime;
        if (unreachableTime >= 8f)
        {
            pawn.JobTracker.DeferHunt(prey);
            Debug.LogWarning(
                $"{pawn.DisplayName} cannot currently reach {prey.DisplayName}; the hunt will be retried.", pawn);
            IsFinished = true;
        }
    }

    public override void CaptureState(ColonySave.TrackerState state)
    {
        base.CaptureState(state);
        state.progress = attackTime;
        state.blockedTime = unreachableTime;
    }

    public override void RestoreState(ColonySave.TrackerState state)
    {
        base.RestoreState(state);
        attackTime = state.progress;
        unreachableTime = state.blockedTime;
    }
}