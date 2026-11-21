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

    public virtual void Bind(Pawn pawn, Job job)
    {
        this.pawn = pawn;
        this.job = job;
        this.IsFinished = false;

        this.currentPath = null;
        this.pathIndex = 0;
    }

    public void InvalidatePath()
    {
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
        VoxelPathHelper.CanReachForTrade(pawn.LogicalGridPos, job.TargetGrid);
    public bool HasStation => working && AtStation;
    public string Status { get; private set; } = "Travelling to station";

    public override void Execute(float simDeltaTime)
    {
        if (!pawn.World.IsBlockPositionLoaded(job.TargetGrid))
        {
            Status = "Waiting for station terrain";
            return;
        }
        if (job.Recipe == null || !job.Recipe.IsValid(out _) || job.CraftStation == null ||
            pawn.World.GetBlock(job.TargetGrid) != job.CraftStation ||
            job.CraftStation.craftingTier < job.Recipe.tier)
        {
            Debug.LogWarning($"{pawn.DisplayName}: crafting stopped because the station or recipe is invalid.", pawn);
            IsFinished = true;
            return;
        }
        if (pawn.IsMoving) return;
        if (!VoxelPathHelper.CanReachForTrade(pawn.LogicalGridPos, job.TargetGrid))
        {
            working = false;
            Status = "Travelling to station";
            if (currentPath == null || pathIndex >= currentPath.Count)
            {
                blockedTime += simDeltaTime;
                if (blockedTime >= 8f)
                {
                    Debug.LogWarning($"{pawn.DisplayName}: cannot reach the crafting station.", pawn);
                    IsFinished = true;
                    return;
                }
                retry -= simDeltaTime;
                if (retry > 0f) return;
                currentPath = VoxelPathHelper.FindTradePath(pawn, job.TargetGrid);
                pathIndex = 0;
                retry = 1f;
            }
            if (currentPath == null || pathIndex >= currentPath.Count) return;
            Vector3Int next = currentPath[pathIndex];
            if (pawn.AllowsPathCell(next) && VoxelPathHelper.IsWalkable(pawn.World, next))
            {
                pawn.StartMovingTo(next);
                pathIndex++;
                blockedTime = 0f;
            }
            else InvalidatePath();
            return;
        }

        if (!TryTakeIngredients(job.Recipe, pawn.World, job.TargetGrid, false))
        {
            FailMissingIngredients();
            return;
        }
        if (!working && PawnJobTracker.IsCraftStationOccupied(pawn.JobTracker, job.TargetGrid))
        {
            Status = "Waiting for another crafter";
            return;
        }
        working = true;
        blockedTime = 0f;
        progress += simDeltaTime;
        Status = $"Crafting {job.Recipe.name}: {Mathf.Min(100, Mathf.FloorToInt(progress / job.Recipe.craftSeconds * 100f))}%";
        if (progress < job.Recipe.craftSeconds) return;
        if (!TryTakeIngredients(job.Recipe, pawn.World, job.TargetGrid, true))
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
        IsFinished = true;
    }

    private void FailMissingIngredients()
    {
        Debug.LogWarning($"{pawn.DisplayName}: crafting {job.Recipe.name} stopped because nearby ingredients are missing.", pawn);
        IsFinished = true;
    }

    internal static bool TryTakeIngredients(CraftingRecipe recipe, VoxelWorld world, Vector3Int station, bool consume)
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
            if (!world.IsBlockPositionLoaded(pos) || (pos - station).sqrMagnitude > 25) continue;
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
    private float retry;
    private float attackTime;
    private float unreachableTime;
    private Vector3Int destination;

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

        if (pawn.IsMoving) return;
        if (!prey.IsMoving && VoxelPathHelper.CanReachForTrade(pawn.LogicalGridPos, prey.LogicalGridPos))
        {
            unreachableTime = 0f;
            attackTime += simDeltaTime;
            if (attackTime >= 1f)
            {
                prey.KillPrey();
                IsFinished = true;
            }

            return;
        }

        attackTime = 0f;
        if (currentPath == null || pathIndex >= currentPath.Count)
        {
            unreachableTime += simDeltaTime;
            if (unreachableTime >= 8f)
            {
                pawn.JobTracker.DeferHunt(prey);
                Debug.LogWarning(
                    $"{pawn.DisplayName} cannot currently reach {prey.DisplayName}; the hunt will be retried.", pawn);
                IsFinished = true;
                return;
            }
        }

        retry -= simDeltaTime;
        Vector3Int goal = prey.LogicalGridPos;
        if (currentPath == null || destination != goal || pathIndex >= currentPath.Count)
        {
            if (retry > 0f) return;
            destination = goal;
            currentPath = VoxelPathHelper.FindTradePath(pawn, goal);
            pathIndex = 0;
            retry = 1f;
        }

        if (currentPath == null || pathIndex >= currentPath.Count) return;
        Vector3Int next = currentPath[pathIndex];
        if (pawn.AllowsPathCell(next) && VoxelPathHelper.IsWalkable(pawn.World, next))
        {
            pawn.StartMovingTo(next);
            pathIndex++;
            unreachableTime = 0f;
        }
        else InvalidatePath();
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