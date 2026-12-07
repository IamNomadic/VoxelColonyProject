using UnityEngine;

public class JobDriver_Wander : JobDriver
{
    private const int MaxPreyWanderSteps = 5;
    private enum WanderState { Waiting, Moving }

    private WanderState state;
    private float waitTimer;
    private Vector3Int direction;
    private int stepsRemaining;

    public override void Bind(Pawn pawn, Job job)
    {
        base.Bind(pawn, job);
        state = WanderState.Waiting;
        waitTimer = Random.Range(1.0f, 3.0f);
        direction = Vector3Int.zero;
        stepsRemaining = 0;
    }

    public override void Execute(float simDeltaTime)
    {
        if (pawn.IsMoving) return;

        if (state == WanderState.Waiting)
        {
            waitTimer -= simDeltaTime;
            if (waitTimer <= 0f)
            {
                Vector3Int nextPos = GetRandomWalkableAdjacent(out direction);
                if (nextPos != pawn.LogicalGridPos)
                {
                    stepsRemaining = pawn.IsControllable ? 0 : Random.Range(0, MaxPreyWanderSteps);
                    pawn.StartMovingTo(nextPos);
                    state = WanderState.Moving;
                }
                else
                {
                    IsFinished = true;
                }
            }
        }
        else
        {
            Vector3Int here = pawn.LogicalGridPos;
            if (stepsRemaining > 0 && TryWalkAdjacent(here + direction, CanStepUp(here), out Vector3Int next))
            {
                stepsRemaining--;
                pawn.StartMovingTo(next);
                return;
            }
            IsFinished = true;
        }
    }

    public override void CaptureState(ColonySave.TrackerState snapshot)
    {
        base.CaptureState(snapshot);
        snapshot.progress = waitTimer;
        snapshot.wanderMoving = state == WanderState.Moving;
        snapshot.wanderDirection = direction;
        snapshot.wanderStepsRemaining = stepsRemaining;
    }

    public override void RestoreState(ColonySave.TrackerState snapshot)
    {
        base.RestoreState(snapshot);
        waitTimer = snapshot.progress;
        state = snapshot.wanderMoving ? WanderState.Moving : WanderState.Waiting;
        direction = snapshot.wanderDirection;
        bool cardinal = direction == Vector3Int.forward || direction == Vector3Int.back ||
            direction == Vector3Int.left || direction == Vector3Int.right;
        stepsRemaining = !pawn.IsControllable && snapshot.wanderMoving && cardinal
            ? Mathf.Clamp(snapshot.wanderStepsRemaining, 0, MaxPreyWanderSteps - 1) : 0;
    }

    private Vector3Int GetRandomWalkableAdjacent(out Vector3Int chosenDirection)
    {
        chosenDirection = Vector3Int.zero;
        Vector3Int[] dirs = { Vector3Int.forward, Vector3Int.back, Vector3Int.left, Vector3Int.right };
        Vector3Int bestPos = pawn.LogicalGridPos;
        PawnZone home = null;
        if (pawn.returnHomeWhenIdle && pawn.TryGetHome(out PawnZone assignedHome) && assignedHome.Contains(bestPos))
            home = assignedHome;

        bool canStepUp = CanStepUp(bestPos);

        for (int i = 0; i < dirs.Length; i++)
        {
            Vector3Int temp = dirs[i];
            int r = Random.Range(i, dirs.Length);
            dirs[i] = dirs[r];
            dirs[r] = temp;
        }

        // Prefer normal cells, but permit an avoid cell if it's the only way out.
        for (int pass = 0; pass < 2; pass++)
        foreach (var dir in dirs)
        {
            Vector3Int basePos = pawn.LogicalGridPos + dir;
            if ((home != null && !home.Contains(basePos)) || !pawn.AllowsPathCell(basePos) ||
                (pawn.ZonePathCost(basePos) > 0) != (pass == 1)) continue;

            if (TryWalkAdjacent(basePos, canStepUp, out Vector3Int adjacent))
            {
                chosenDirection = dir;
                return adjacent;
            }

            if (!pawn.IsControllable) continue;
            for (int fallDistance = 2; fallDistance <= 32; fallDistance++)
            {
                Vector3Int fallPos = basePos + (Vector3Int.down * fallDistance);
                if (pawn.World.GetBlock(fallPos) != null || pawn.World.GetBlock(fallPos + Vector3Int.up) != null)
                    break;

                if (VoxelPathHelper.IsWalkable(pawn.World, fallPos))
                    return fallPos;
            }
        }

        return bestPos;
    }

    private bool CanStepUp(Vector3Int here)
    {
        Vector3Int clearance = here + Vector3Int.up * 2;
        return (pawn.IsControllable || pawn.World.IsBlockPositionLoaded(clearance)) &&
            pawn.World.GetBlock(clearance) == null;
    }

    private bool TryWalkAdjacent(Vector3Int level, bool canStepUp, out Vector3Int next)
    {
        next = level + Vector3Int.up;
        if (canStepUp && CanWalkTo(next)) return true;
        next = level;
        if (CanWalkTo(next)) return true;
        next = level + Vector3Int.down;
        return CanWalkTo(next);
    }

    private bool CanWalkTo(Vector3Int cell)
        => (pawn.IsControllable || (pawn.World.IsBlockPositionLoaded(cell + Vector3Int.down) &&
            pawn.World.IsBlockPositionLoaded(cell) && pawn.World.IsBlockPositionLoaded(cell + Vector3Int.up))) &&
           VoxelPathHelper.IsWalkable(pawn.World, cell);
}