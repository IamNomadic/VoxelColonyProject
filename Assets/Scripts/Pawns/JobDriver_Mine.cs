using UnityEngine;

public class JobDriver_Mine : JobDriver
{
    private int blockedTreeSteps;
    private InventorySlot selectedTool;

    internal BlockData SelectedTool => !IsFinished && selectedTool != null && !selectedTool.IsEmpty
        ? selectedTool.block
        : null;

    public override void Bind(Pawn worker, Job newJob)
    {
        base.Bind(worker, newJob);
        blockedTreeSteps = 0;
        selectedTool = null;
    }

    public override void InvalidatePath()
    {
        base.InvalidatePath();
        selectedTool = null;
    }

    public override void Execute(float simDeltaTime)
    {
        selectedTool = null;
        if (pawn.IsMoving) return;
        if (job.TreeZone != null)
        {
            if (job.TreeZone.IsDeleted || !pawn.IsAssignedTo(job.TreeZone))
            {
                IsFinished = true;
                return;
            }

            if (!pawn.World.IsBlockPositionLoaded(job.TargetGrid)) return;
            if (!PawnZone.IsNaturalTreePart(pawn.World, job.TargetGrid))
            {
                job.TreeZone.treeTargets.Remove(job.TargetGrid);
                IsFinished = true;
                return;
            }
        }

        BlockData targetBlock = pawn.World.GetBlock(job.TargetGrid);
        if (targetBlock == null)
        {
            IsFinished = true;
            return;
        }

        if (!VoxelPathHelper.CanReachForMining(pawn.World, pawn.LogicalGridPos, job.TargetGrid))
        {
            if (currentPath == null)
            {
                if (!RequestPath(job.TargetGrid, 0, () => VoxelPathHelper.BeginMiningPath(pawn, job.TargetGrid),
                        out currentPath)) return;
                pathIndex = 0;

                if (currentPath == null || currentPath.Count == 0)
                {
                    job.FailCount++;
                    if (job.WorkOrder == null && job.TreeZone == null && job.FailCount < 10)
                        pawn.JobTracker.QueueJob(job);
                    IsFinished = true;
                    return;
                }
            }

            if (pathIndex < currentPath.Count)
            {
                if (VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
                {
                    pathIndex++;
                    blockedTreeSteps = 0;
                }
                else
                {
                    currentPath = null;
                    DeferBlockedTreePath();
                }
            }
            else
            {
                // Terrain may have changed after the path was planned.
                currentPath = null;
                DeferBlockedTreePath();
            }

            return;
        }

        CancelPendingPath();
        InventorySlot bestTool = FindBestTool(targetBlock);
        selectedTool = bestTool;
        float totalMiningSpeed = bestTool != null
            ? Mathf.Max(1f, bestTool.block.toolSpeedMultiplier)
            : 1f;

        if (job.MiningProgressBlock != targetBlock)
        {
            job.MiningProgressBlock = targetBlock;
            job.MiningProgress = 0f;
        }

        job.MiningProgress += simDeltaTime * totalMiningSpeed;

        if (job.MiningProgress >= targetBlock.durability)
        {
            if (!pawn.World.TryModifyBlock(job.TargetGrid, null, out string error))
            {
                Debug.LogWarning($"{pawn.DisplayName}: mining failed: {error}", pawn);
                job.FailCount++;
                IsFinished = true;
                return;
            }

            Vector3 spawnPos = new Vector3(job.TargetGrid.x + 0.5f, job.TargetGrid.y + 0.5f, job.TargetGrid.z + 0.5f);
            GameObject dropObj = new GameObject("Drop_" + targetBlock.blockName);
            VoxelItemDrop dropScript = dropObj.AddComponent<VoxelItemDrop>();
            job.TreeZone?.treeTargets.Remove(job.TargetGrid);
            dropScript.Initialize(targetBlock.cropHarvest != null ? targetBlock.cropHarvest : targetBlock,
                spawnPos, pawn.World, miner: pawn);
            pawn.JobTracker.TrackMiningDrop(dropScript, job.MiningOrderId, job.WorkOrder);
            if (targetBlock.cropSeed != null)
                Farming.GiveOrDrop(pawn.World, job.TargetGrid, pawn.inventory, targetBlock.cropSeed, 1);

            if (bestTool != null && bestTool.block.maxToolUses > 0)
            {
                bestTool.durability--;
                if (bestTool.durability <= 0) bestTool.Clear();
            }

            IsFinished = true;
        }
    }

    private void DeferBlockedTreePath()
    {
        if (job.TreeZone == null || ++blockedTreeSteps < 3) return;
        job.FailCount++;
        IsFinished = true;
    }

    private InventorySlot FindBestTool(BlockData targetBlock)
    {
        ToolType preferredTool = job.TreeZone != null ? ToolType.Axe : targetBlock.preferredTool;
        if (preferredTool == ToolType.None) return null;

        InventorySlot bestTool = null;
        foreach (var slot in pawn.inventory)
        {
            if (slot == null || slot.IsEmpty || slot.block.toolType != preferredTool) continue;
            if (bestTool == null || slot.block.toolSpeedMultiplier > bestTool.block.toolSpeedMultiplier)
                bestTool = slot;
        }

        return bestTool;
    }
}