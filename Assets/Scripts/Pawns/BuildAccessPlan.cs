using UnityEngine;

public sealed class BuildAccessPlan
{
    private readonly Vector3Int min;
    private readonly Vector3Int max;
    private readonly Vector3Int rampStart;
    private readonly Vector3Int rampDirection;
    private readonly bool hasRamp;

    public bool HasRamp => hasRamp;

    public BuildAccessPlan(VoxelWorld world, Vector3Int min, Vector3Int max)
    {
        this.min = min;
        this.max = max;
        int height = max.y - min.y + 1;
        if (height < 3) return;

        Vector3Int[] starts =
        {
            new Vector3Int(min.x, min.y, min.z), new Vector3Int(max.x, min.y, min.z),
            new Vector3Int(min.x, min.y, max.z), new Vector3Int(max.x, min.y, max.z),
            new Vector3Int(min.x, min.y, min.z), new Vector3Int(min.x, min.y, max.z),
            new Vector3Int(max.x, min.y, min.z), new Vector3Int(max.x, min.y, max.z)
        };
        Vector3Int[] directions =
        {
            Vector3Int.forward, Vector3Int.forward, Vector3Int.back, Vector3Int.back,
            Vector3Int.right, Vector3Int.right, Vector3Int.left, Vector3Int.left
        };

        for (int i = 0; i < starts.Length; i++)
        {
            Vector3Int start = starts[i];
            Vector3Int direction = directions[i];
            int length = direction.x == 0 ? max.z - min.z + 1 : max.x - min.x + 1;
            if (length < height || !HasClearRamp(world, start, direction, height)) continue;
            rampStart = start;
            rampDirection = direction;
            hasRamp = true;
            break;
        }
    }

    private static bool HasClearRamp(VoxelWorld world, Vector3Int start, Vector3Int direction, int height)
    {
        Vector3Int entrance = start - direction;
        if (!VoxelPathHelper.IsWalkable(world, entrance, false) &&
            !VoxelPathHelper.IsWalkable(world, entrance + Vector3Int.up, false)) return false;

        for (int i = 0; i < height; i++)
        {
            Vector3Int step = start + direction * i + Vector3Int.up * i;
            if (!world.IsBlockPositionLoaded(step) || !world.IsBlockPositionLoaded(step + Vector3Int.up * 2) ||
                world.GetBlock(step + Vector3Int.up) != null ||
                world.GetBlock(step + Vector3Int.up * 2) != null) return false;
        }
        return true;
    }

    public int GetPhase(Vector3Int position)
    {
        int height = max.y - min.y + 1;
        if (!hasRamp) return position.y - min.y;

        Vector3Int offset = position - rampStart;
        int step = rampDirection.x != 0 ? offset.x * rampDirection.x : offset.z * rampDirection.z;
        bool onRamp = rampDirection.x != 0 ? offset.z == 0 : offset.x == 0;
        if (onRamp && step >= 0 && step < height && position.y > min.y + step)
        {
            // Close the staircase from its top back towards the entrance, one cell at a time.
            return height + (height - 1 - step) * height + (max.y - position.y);
        }
        return position.y - min.y;
    }

    public int Compare(Vector3Int a, Vector3Int b)
    {
        int phase = GetPhase(a).CompareTo(GetPhase(b));
        if (phase != 0) return phase;
        int aDistance = Mathf.Min(Mathf.Min(a.x - min.x, max.x - a.x), Mathf.Min(a.z - min.z, max.z - a.z));
        int bDistance = Mathf.Min(Mathf.Min(b.x - min.x, max.x - b.x), Mathf.Min(b.z - min.z, max.z - b.z));
        int distance = bDistance.CompareTo(aDistance);
        if (distance != 0) return distance;
        int x = a.x.CompareTo(b.x);
        return x != 0 ? x : a.z.CompareTo(b.z);
    }
}
