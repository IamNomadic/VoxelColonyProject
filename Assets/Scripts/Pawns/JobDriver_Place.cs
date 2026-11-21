using System.Collections.Generic;
using UnityEngine;

public class JobDriver_Place : JobDriver
{
    private float placeTimer = 0f;
    private float blockedTimer = 0f;

    public override void CaptureState(ColonySave.TrackerState state)
    {
        base.CaptureState(state);
        state.progress = placeTimer;
        state.blockedTime = blockedTimer;
    }

    public override void RestoreState(ColonySave.TrackerState state)
    {
        base.RestoreState(state);
        placeTimer = state.progress;
        blockedTimer = state.blockedTime;
    }

    public override void Execute(float simDeltaTime)
    {
        if (!PawnJobTracker.IsBuildOrderReady(job)) return;
        if (pawn.IsMoving) return;

        BlockData blockToPlace = job.BlockToPlace;
        if (blockToPlace != null && (blockToPlace.maxToolUses > 0 || !pawn.HasItem(blockToPlace)))
        {
            Debug.LogWarning($"Pawn {pawn.name} cannot place {blockToPlace.blockName}: the item is no longer available.", pawn);
            IsFinished = true;
            return;
        }

        foreach (var slot in pawn.inventory)
        {
            if (blockToPlace == null && !slot.IsEmpty && slot.block.maxToolUses <= 0)
            {
                blockToPlace = slot.block;
                break;
            }
        }

        if (blockToPlace == null)
        {
            IsFinished = true;
            return;
        }

        if (!pawn.World.IsBlockPositionLoaded(job.TargetGrid))
        {
            Debug.LogWarning($"Pawn {pawn.name} cannot place at {job.TargetGrid}: the target is outside the loaded world.", pawn);
            IsFinished = true;
            return;
        }

        BlockData existingBlock = pawn.World.GetBlock(job.TargetGrid);
        if (existingBlock != null)
        {
            IsFinished = true;
            return;
        }

        if (pawn.LogicalGridPos == job.TargetGrid || pawn.LogicalGridPos + Vector3Int.up == job.TargetGrid)
        {
            pawn.RequestStepAway(job.TargetGrid);
            blockedTimer += simDeltaTime;
            if (blockedTimer >= 2f)
            {
                job.FailCount++;
                if (job.WorkOrder == null && job.FailCount < 10)
                {
                    if (!pawn.JobTracker.TryReassignBuildJob(job)) pawn.JobTracker.QueueJob(job);
                }
                else if (job.WorkOrder == null) Debug.LogWarning($"Pawn {pawn.name} cannot move away from build target {job.TargetGrid}.", pawn);
                IsFinished = true;
            }
            return;
        }

        if (!VoxelPathHelper.IsAdjacent(pawn.LogicalGridPos, job.TargetGrid, avoidSelf: true))
        {
            if (currentPath == null)
            {
                currentPath = VoxelPathHelper.FindPath(pawn.World, pawn.LogicalGridPos, job.TargetGrid, 5000, stopAdjacent: true, avoidSelf: true, pawn: pawn);
                pathIndex = 0;

                // If it returns empty/null, we walked as close as we could but are blocked by terrain
                if (currentPath == null || currentPath.Count == 0)
                {
                    List<Vector3Int> terrainPath = VoxelPathHelper.FindPath(pawn.World, pawn.LogicalGridPos,
                        job.TargetGrid, 5000, stopAdjacent: true, avoidSelf: true, checkPawns: false, pawn: pawn);
                    if (terrainPath != null && terrainPath.Count > 0)
                    {
                        foreach (Pawn other in Pawn.ActivePawns)
                        {
                            if (other != pawn && terrainPath.Contains(other.LogicalGridPos))
                                other.RequestStepAway(pawn.LogicalGridPos);
                        }
                    }
                    blockedTimer += simDeltaTime;
                    if (blockedTimer < 2f) return;
                    blockedTimer = 0f;
                    job.FailCount++;
                    if (job.WorkOrder == null && job.FailCount < 10)
                    {
                        if (!pawn.JobTracker.TryReassignBuildJob(job)) pawn.JobTracker.QueueJob(job);
                    }
                    else if (job.WorkOrder == null) Debug.LogWarning($"Pawn {pawn.name} cannot reach build target {job.TargetGrid}.", pawn);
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
                    blockedTimer = 0f;
                }
                else
                {
                    foreach (Pawn other in Pawn.ActivePawns)
                    {
                        if (other != pawn && other.LogicalGridPos == nextStep)
                            other.RequestStepAway(pawn.LogicalGridPos);
                    }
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

        placeTimer += simDeltaTime;

        if (placeTimer >= 0.2f)
        {
            bool blocked = false;
            Collider[] hits = Physics.OverlapBox((Vector3)job.TargetGrid + new Vector3(0.5f, 0.5f, 0.5f), new Vector3(0.3f, 0.3f, 0.3f));
            foreach (var hit in hits)
            {
                Pawn occupant = hit.GetComponentInParent<Pawn>();
                if (occupant != null)
                {
                    if (occupant != pawn) occupant.RequestStepAway(job.TargetGrid);
                    blocked = true;
                }
            }
            foreach (Pawn occupant in Pawn.ActivePawns)
            {
                if (occupant.LogicalGridPos != job.TargetGrid && occupant.LogicalGridPos + Vector3Int.up != job.TargetGrid) continue;
                if (occupant != pawn) occupant.RequestStepAway(job.TargetGrid);
                blocked = true;
            }
            if (blocked)
            {
                blockedTimer += simDeltaTime;
                if (blockedTimer >= 2f)
                {
                    job.FailCount++;
                    if (job.WorkOrder == null && job.FailCount < 10)
                    {
                        if (!pawn.JobTracker.TryReassignBuildJob(job)) pawn.JobTracker.QueueJob(job);
                    }
                    else if (job.WorkOrder == null) Debug.LogWarning($"Pawn {pawn.name} cannot place at {job.TargetGrid}: the area remains occupied.", pawn);
                    IsFinished = true;
                }
                return;
            }

            pawn.ConsumeItem(blockToPlace);
            pawn.World.ModifyBlock(job.TargetGrid, blockToPlace);
            IsFinished = true;
        }
    }
}