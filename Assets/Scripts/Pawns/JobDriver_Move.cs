using UnityEngine;

public class JobDriver_Move : JobDriver
{
    private static readonly Unity.Profiling.ProfilerMarker MovePathMarker =
        new Unity.Profiling.ProfilerMarker("PawnPath.MoveRequest");
    public override void Execute(float simDeltaTime)
    {
        if (pawn.LogicalGridPos == job.TargetGrid || !pawn.AllowsPathCell(job.TargetGrid))
        {
            IsFinished = true;
            return;
        }

        if (pawn.IsMoving) return;

        if (currentPath == null)
        {
            using var marker = MovePathMarker.Auto();
            if (!RequestPath(job.TargetGrid, 0, () => VoxelPathHelper.BeginPath(pawn, job.TargetGrid), out currentPath)) return;
            pathIndex = 0;

            // If the path is empty, we are physically as close as we can get but still blocked
            if (currentPath == null || currentPath.Count == 0)
            {
                Debug.Log($"{pawn.name}: Path to target is blocked or too far. Ending move job early.");
                IsFinished = true;
                return;
            }

        }

        if (pathIndex < currentPath.Count)
        {
            if (VoxelPathHelper.TryStartPathStep(pawn, currentPath, pathIndex))
            {
                pathIndex++;
            }
            else
            {
                currentPath = null;
            }
        }
        else
        {
            // We finished the partial path, but we still aren't at the target!
            // Clear the path so we run a fresh A* check from our new location on the next frame.
            currentPath = null;
        }
    }
}