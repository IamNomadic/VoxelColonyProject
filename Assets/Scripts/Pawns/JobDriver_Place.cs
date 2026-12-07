using System.Collections.Generic;
using UnityEngine;

public class JobDriver_Place : JobDriver
{
    private static readonly Unity.Profiling.ProfilerMarker PlacePathMarker =
        new Unity.Profiling.ProfilerMarker("PawnPath.PlaceRequest");
    private float placeTimer = 0f;
    private float blockedTimer = 0f;
    private bool checkingTerrain;
    private const float AccessTimeout = 3f;

    public override void InvalidatePath()
    {
        base.InvalidatePath();
        checkingTerrain = false;
    }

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
        if (IsFinished || simDeltaTime <= 0f) return;
        if (!PawnJobTracker.IsBuildOrderReady(job)) return;
        if (pawn.IsMoving) return;

        BlockData blockToPlace = job.BlockToPlace;
        if (blockToPlace != null && (!blockToPlace.CanPlace || !pawn.HasItem(blockToPlace)))
        {
            Debug.LogWarning($"Pawn {pawn.name} cannot place {blockToPlace.blockName}: the item is no longer available.", pawn);
            IsFinished = true;
            return;
        }

        foreach (var slot in pawn.inventory)
        {
            if (blockToPlace == null && !slot.IsEmpty && slot.block.CanPlace)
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
            Fail("the target is outside the loaded world");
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
            WaitForAccess(simDeltaTime, "cannot move away from the target");
            return;
        }

        if (!VoxelPathHelper.IsAdjacent(pawn.LogicalGridPos, job.TargetGrid, avoidSelf: true))
        {
            if (!WaitForAccess(simDeltaTime, "cannot reach the target")) return;
            if (currentPath == null)
            {
                using var marker = PlacePathMarker.Auto();
                if (!checkingTerrain && !RequestPath(job.TargetGrid, 0,
                        () => VoxelPathHelper.BeginPath(pawn, job.TargetGrid, stopAdjacent: true, avoidSelf: true), out currentPath)) return;
                pathIndex = 0;

                // A partial path cannot reach this block; try other work instead of walking back and forth.
                if (!CanReachTarget(currentPath))
                {
                    currentPath = null;
                    checkingTerrain = true;
                    if (!RequestPath(job.TargetGrid, 1, () => VoxelPathHelper.BeginPath(pawn, job.TargetGrid,
                            stopAdjacent: true, avoidSelf: true, checkPawns: false), out List<Vector3Int> terrainPath)) return;
                    checkingTerrain = false;
                    if (CanReachTarget(terrainPath))
                    {
                        foreach (Pawn other in Pawn.ActivePawns)
                        {
                            if (other != null && other != pawn && other.isActiveAndEnabled &&
                                other.World == pawn.World && terrainPath.Contains(other.LogicalGridPos))
                                other.RequestStepAway(pawn.LogicalGridPos);
                        }
                    }
                    else Fail("no accessible placement position");
                    return;
                }
            }

            if (pathIndex < currentPath.Count)
            {
                Vector3Int nextStep = currentPath[pathIndex];
                if (VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
                {
                    pathIndex++;
                    blockedTimer = 0f;
                }
                else
                {
                    foreach (Pawn other in Pawn.ActivePawns)
                    {
                        if (other != null && other != pawn && other.isActiveAndEnabled &&
                            other.World == pawn.World && other.LogicalGridPos == nextStep)
                            other.RequestStepAway(pawn.LogicalGridPos);
                    }
                    InvalidatePath();
                }
            }
            else
            {
                InvalidatePath();
            }
            return;
        }

        CancelPendingPath();
        checkingTerrain = false;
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
                if (occupant == null || !occupant.isActiveAndEnabled || occupant.World != pawn.World) continue;
                var position = occupant.IsPossessed && pawn.World.player != null
                    ? Vector3Int.FloorToInt(pawn.World.player.position) : occupant.LogicalGridPos;
                if (position != job.TargetGrid && position + Vector3Int.up != job.TargetGrid) continue;
                if (occupant != pawn) occupant.RequestStepAway(job.TargetGrid);
                blocked = true;
            }
            if (blocked)
            {
                WaitForAccess(simDeltaTime, "the area remains occupied");
                return;
            }

            blockedTimer = 0f;
            if (pawn.World.TryModifyBlock(job.TargetGrid, blockToPlace, out string error))
                pawn.ConsumeItem(blockToPlace);
            else
            {
                Fail(error);
                return;
            }
            IsFinished = true;
        }
    }

    private bool CanReachTarget(List<Vector3Int> path) =>
        path != null && path.Count > 0 &&
        VoxelPathHelper.IsAdjacent(path[path.Count - 1], job.TargetGrid, avoidSelf: true);

    private bool WaitForAccess(float seconds, string reason)
    {
        blockedTimer += seconds;
        if (blockedTimer < AccessTimeout) return true;
        Fail(reason);
        return false;
    }

    private void Fail(string reason)
    {
        InvalidatePath();
        job.FailCount++;
        Debug.LogWarning($"Pawn {pawn.name} cannot place at {job.TargetGrid}: {reason}.", pawn);
        if (job.WorkOrder == null && job.FailCount < 10)
        {
            if (!pawn.JobTracker.TryReassignBuildJob(job)) pawn.JobTracker.QueueJob(job);
        }
        IsFinished = true;
    }
}