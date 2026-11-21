using UnityEngine;

public class JobDriver_Mine : JobDriver
{
    public override void Execute(float simDeltaTime)
    {
        if (pawn.IsMoving) return;
        BlockData targetBlock = pawn.World.GetBlock(job.TargetGrid);
        if (targetBlock == null)
        {
            IsFinished = true;
            return;
        }

        if (!VoxelPathHelper.IsAdjacent(pawn.LogicalGridPos, job.TargetGrid))
        {
            if (currentPath == null)
            {
                currentPath = VoxelPathHelper.FindPath(pawn.World, pawn.LogicalGridPos, job.TargetGrid, 5000, true, pawn: pawn);
                pathIndex = 0;

                // If it returns empty/null, we walked as close as we could but are blocked by terrain
                if (currentPath == null || currentPath.Count == 0)
                {
                    job.FailCount++;
                    if (job.WorkOrder == null && job.FailCount < 10) pawn.JobTracker.QueueJob(job);
                    IsFinished = true;
                    return;
                }
            }

            if (pathIndex < currentPath.Count)
            {
                Vector3Int nextStep = currentPath[pathIndex];
                if (pawn.AllowsPathCell(nextStep) && VoxelPathHelper.IsWalkable(pawn.World, nextStep))
                {
                    pawn.StartMovingTo(nextStep);
                    pathIndex++;
                }
                else
                {
                    currentPath = null;
                }
            }
            else
            {
                // Reached the end of the partial path but still not adjacent. Recalculate!
                currentPath = null;
            }
            return;
        }

        float totalMiningSpeed = 1f;
        InventorySlot bestTool = null;

        foreach (var slot in pawn.inventory)
        {
            if (!slot.IsEmpty && slot.block.toolType != ToolType.None)
            {
                if (slot.block.toolType == targetBlock.preferredTool)
                {
                    if (slot.block.toolSpeedMultiplier > totalMiningSpeed)
                    {
                        totalMiningSpeed = slot.block.toolSpeedMultiplier;
                        bestTool = slot;
                    }
                }
            }
        }

        if (job.MiningProgressBlock != targetBlock)
        {
            job.MiningProgressBlock = targetBlock;
            job.MiningProgress = 0f;
        }
        job.MiningProgress += simDeltaTime * totalMiningSpeed;

        if (job.MiningProgress >= targetBlock.durability)
        {
            Vector3 spawnPos = new Vector3(job.TargetGrid.x + 0.5f, job.TargetGrid.y + 0.5f, job.TargetGrid.z + 0.5f);
            GameObject dropObj = new GameObject("Drop_" + targetBlock.blockName);
            VoxelItemDrop dropScript = dropObj.AddComponent<VoxelItemDrop>();
            pawn.World.ModifyBlock(job.TargetGrid, null);
            dropScript.Initialize(targetBlock, spawnPos, pawn.World, miner: pawn);
            pawn.JobTracker.TrackMiningDrop(dropScript, job.MiningOrderId, job.WorkOrder);

            if (bestTool != null && bestTool.block.maxToolUses > 0)
            {
                bestTool.durability--;
                if (bestTool.durability <= 0) bestTool.Clear();
            }

            IsFinished = true;
        }
    }
}