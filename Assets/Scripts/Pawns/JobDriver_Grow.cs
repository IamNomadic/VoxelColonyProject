using UnityEngine;

public sealed class JobDriver_Grow : JobDriver
{
    private float progress;
    private float blockedTime;

    public override void InvalidatePath()
    {
        base.InvalidatePath();
    }

    public override void Execute(float seconds)
    {
        if (seconds <= 0f || pawn.IsMoving) return;
        if (job.GrowZone == null || job.GrowZone.IsDeleted || !pawn.IsAssignedTo(job.GrowZone) ||
            !job.GrowZone.Contains(job.TargetGrid) || !job.GrowZone.SelectsSeed(job.BlockToPlace))
        {
            IsFinished = true;
            return;
        }
        if (!pawn.World.IsBlockPositionLoaded(job.TargetGrid) ||
            !pawn.World.IsBlockPositionLoaded(job.TargetGrid + Vector3Int.up)) return;
        var soil = pawn.World.GetBlock(job.TargetGrid);
        var seedItem = job.BlockToPlace;
        bool harvesting = job.HarvestCrop;
        if (seedItem?.seedPlant == null || soil == null ||
            (soil.tilledBlock != seedItem.seedPlant.growsOn && soil != seedItem.seedPlant.growsOn) ||
            (harvesting ? !job.GrowZone.CanHarvest(pawn.World, job.TargetGrid) :
                !Farming.IsSoilExposed(pawn.World, job.TargetGrid)))
        {
            IsFinished = true;
            return;
        }
        bool tilling = !harvesting && soil.tilledBlock != null;
        InventorySlot item = tilling ? Farming.FindHoe(pawn.inventory) : null;
        if (!tilling && !harvesting)
            foreach (var slot in pawn.inventory)
                if (slot != null && !slot.IsEmpty && slot.block == seedItem) { item = slot; break; }
        if (!tilling && !harvesting && item == null)
        {
            Debug.LogWarning($"{pawn.DisplayName}: growing needs {seedItem.blockName}.", pawn);
            IsFinished = true;
            return;
        }
        var plantingCell = job.TargetGrid + Vector3Int.up;
        if (!tilling && !harvesting && pawn.LogicalGridPos == plantingCell)
        {
            pawn.RequestStepAway(plantingCell);
            WaitForAccess(seconds);
            return;
        }
        var workCell = harvesting ? plantingCell : job.TargetGrid;
        if (!VoxelPathHelper.CanReachForMining(pawn.World, pawn.LogicalGridPos, workCell))
        {
            if (currentPath == null)
            {
                if (!RequestPath(workCell, 0, () => VoxelPathHelper.BeginMiningPath(pawn, workCell), out currentPath)) return;
                pathIndex = 0;
                if (currentPath == null || currentPath.Count == 0)
                {
                    Fail("cannot reach the growing tile");
                    return;
                }
            }
            if (pathIndex < currentPath.Count && VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
            {
                pathIndex++;
                blockedTime = 0f;
            }
            else
            {
                InvalidatePath();
                WaitForAccess(seconds);
            }
            return;
        }
        CancelPendingPath();
        if (!tilling && !harvesting)
            foreach (var occupant in Pawn.ActivePawns)
                if (occupant != null && occupant.isActiveAndEnabled && occupant.World == pawn.World)
                {
                    var position = occupant.IsPossessed && pawn.World.player != null
                        ? Vector3Int.FloorToInt(pawn.World.player.position) : occupant.LogicalGridPos;
                    if (position != plantingCell && position + Vector3Int.up != plantingCell) continue;
                    occupant.RequestStepAway(plantingCell);
                    WaitForAccess(seconds);
                    return;
                }
        blockedTime = 0f;
        float speed = tilling && item != null ? Mathf.Max(1f, item.block.toolSpeedMultiplier) : 1f;
        progress += seconds * speed;
        if (progress < (tilling ? Farming.TillingWorkSeconds : harvesting ? 1f : 0.5f)) return;
        string error;
        bool success = harvesting
            ? Farming.TryHarvest(pawn.World, job.TargetGrid, seedItem, pawn.inventory, out error)
            : tilling ? Farming.TryTill(pawn.World, job.TargetGrid, item, pawn.inventory, out error)
                : Farming.TryPlant(pawn.World, job.TargetGrid, item, out error);
        if (!success) { Fail(error); return; }
        progress = 0f;
        if (!tilling || !pawn.HasItem(seedItem)) IsFinished = true;
    }

    private void WaitForAccess(float seconds)
    {
        blockedTime += seconds;
        if (blockedTime >= 3f) Fail("the growing tile remains occupied or inaccessible");
    }

    private void Fail(string reason)
    {
        Debug.LogWarning($"{pawn.DisplayName}: growing stopped: {reason}.", pawn);
        job.FailCount++;
        IsFinished = true;
    }
}
