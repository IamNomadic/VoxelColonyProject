using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

public static class VoxelPathHelper
{
    private const int MaxFallDistance = 32;
    private const float PawnHalfWidth = 0.3f;
    private const float PawnFeetClearance = 0.2f;
    private const float PawnBodyHeight = 1.6f;
    private const float PawnHeadClearance = PawnFeetClearance + PawnBodyHeight - 1f;
    private const float CollisionEpsilon = 0.0001f;
    private static readonly Collider[] pawnColliderBuffer = new Collider[32];

    private static readonly Vector3Int[] pathDirections =
    {
        Vector3Int.forward, Vector3Int.back, Vector3Int.left, Vector3Int.right
    };

    private static readonly HashSet<Vector3Int> noOccupiedPawns = new HashSet<Vector3Int>();
    private const int IncrementalNodesPerFrame = 128;
    private static int incrementalFrame = -1;
    private static int incrementalNodes;

    private static readonly LinkedList<WeakReference<PathSearch>> incrementalQueue =
        new LinkedList<WeakReference<PathSearch>>();

    private static double incrementalMilliseconds;

    private static readonly Unity.Profiling.ProfilerMarker WalkingMarker =
        new Unity.Profiling.ProfilerMarker("VoxelPathHelper.SearchWalking");

    private static readonly Unity.Profiling.ProfilerMarker ConstructionMarker =
        new Unity.Profiling.ProfilerMarker("VoxelPathHelper.SearchConstruction");

    private static readonly Unity.Profiling.ProfilerMarker IncrementalMarker =
        new Unity.Profiling.ProfilerMarker("VoxelPathHelper.IncrementalSearch");

    internal sealed class PathSearch : IDisposable
    {
        private IEnumerator routine;
        private LinkedListNode<WeakReference<PathSearch>> queueNode;
        private LinkedListNode<WeakReference<PathSearch>> schedulingNode;
        private int lastRequestedFrame;
        internal List<Vector3Int> Result;
        internal bool IsComplete { get; private set; }

        internal PathSearch(VoxelWorld world, Vector3Int start, Predicate<Vector3Int> goal,
            Func<Vector3Int, int> distance, int maxSearch, Pawn pawn)
            : this(world, start, goal, distance, maxSearch, pawn, true, false, false)
        {
        }

        internal PathSearch(VoxelWorld world, Vector3Int start, Predicate<Vector3Int> goal,
            Func<Vector3Int, int> distance, int maxSearch, Pawn pawn, bool checkPawns = true,
            bool allowPartial = false, bool enteringAllowedArea = false)
        {
            routine = SearchIncremental(this, world, start, goal, distance, maxSearch, pawn,
                checkPawns, allowPartial, enteringAllowedArea);
        }

        public void Dispose()
        {
            if (queueNode != null)
            {
                incrementalQueue.Remove(queueNode);
                queueNode = null;
            }

            (routine as IDisposable)?.Dispose();
            routine = null;
            IsComplete = true;
        }

        private void Enqueue()
        {
            if (schedulingNode == null)
                schedulingNode = new LinkedListNode<WeakReference<PathSearch>>(new WeakReference<PathSearch>(this));
            incrementalQueue.AddLast(schedulingNode);
            queueNode = schedulingNode;
        }

        internal bool Step()
        {
            if (IsComplete) return true;
            if (Application.isPlaying && incrementalFrame != Time.frameCount)
            {
                if (Time.frameCount < incrementalFrame)
                    while (incrementalQueue.Count > 0)
                    {
                        if (incrementalQueue.First.Value.TryGetTarget(out var old)) old.queueNode = null;
                        incrementalQueue.RemoveFirst();
                    }

                incrementalFrame = Time.frameCount;
                incrementalNodes = 0;
                incrementalMilliseconds = 0;
            }

            if (Application.isPlaying)
            {
                lastRequestedFrame = Time.frameCount;
                if (queueNode == null) Enqueue();
                while (incrementalQueue.Count > 0)
                {
                    if (incrementalQueue.First.Value.TryGetTarget(out var first) &&
                        Time.frameCount - first.lastRequestedFrame <= 2) break;
                    if (first != null) first.queueNode = null;
                    incrementalQueue.RemoveFirst();
                }

                if (incrementalQueue.First == null || !incrementalQueue.First.Value.TryGetTarget(out var head) ||
                    head != this) return false;
                if (incrementalNodes >= IncrementalNodesPerFrame) return false;
                if (incrementalMilliseconds >= 1.0) return false;
            }

            double timeBudget = Application.isPlaying
                ? WorldBackgroundBudget.TakeRemaining(1.0 - incrementalMilliseconds)
                : double.PositiveInfinity;
            if (timeBudget <= 0) return false;
            if (queueNode != null)
            {
                incrementalQueue.Remove(queueNode);
                queueNode = null;
            }

            int budget = Application.isPlaying ? Mathf.Min(32, IncrementalNodesPerFrame - incrementalNodes) : 32;
            using var marker = IncrementalMarker.Auto();
            using var cost = VoxelPerformance.Measure(VoxelCost.IncrementalPath);
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                for (int i = 0; i < budget; i++)
                {
                    if (i > 0 && (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 /
                        System.Diagnostics.Stopwatch.Frequency >= timeBudget) break;
                    VoxelPerformance.Count(VoxelWork.IncrementalSteps);
                    if (Application.isPlaying) incrementalNodes++;
                    if (routine.MoveNext()) continue;
                    Dispose();
                    return true;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                if (Application.isPlaying)
                {
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 /
                                     System.Diagnostics.Stopwatch.Frequency;
                    incrementalMilliseconds += elapsed;
                    WorldBackgroundBudget.Record(elapsed);
                }
            }

            if (Application.isPlaying)
                Enqueue();
            return false;
        }
    }

    private sealed class SearchResult
    {
        internal List<Vector3Int> path;
    }

    private class PathNode
    {
        public Vector3Int pos;
        public PathNode parent;
        public int gCost;
        public int hCost;

        public int fCost
        {
            get { return gCost + hCost; }
        }

        public long sequence;
    }

    private sealed class PathNodeComparer : IComparer<PathNode>
    {
        public int Compare(PathNode a, PathNode b)
        {
            int cost = a.fCost.CompareTo(b.fCost);
            if (cost != 0) return cost;
            int distance = a.hCost.CompareTo(b.hCost);
            return distance != 0 ? distance : a.sequence.CompareTo(b.sequence);
        }
    }

    private sealed class ConstructionPath : List<Vector3Int>
    {
        public readonly HashSet<Vector3Int> supports = new HashSet<Vector3Int>();
    }

    // Branches share immutable ancestry instead of cloning a hash table for every candidate.
    private sealed class ConstructionSupports
    {
        internal static readonly ConstructionSupports Empty = new ConstructionSupports();
        private readonly ConstructionSupports parent;
        private readonly Vector3Int position;
        internal int Count { get; }

        private ConstructionSupports()
        {
        }

        private ConstructionSupports(ConstructionSupports parent, Vector3Int position)
        {
            this.parent = parent;
            this.position = position;
            Count = parent.Count + 1;
        }

        internal bool Contains(Vector3Int cell)
        {
            for (var node = this; node.Count > 0; node = node.parent)
                if (node.position == cell)
                    return true;
            return false;
        }

        internal ConstructionSupports Add(Vector3Int cell)
            => Contains(cell) ? this : new ConstructionSupports(this, cell);

        internal bool SetEquals(ConstructionSupports other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (Count != other.Count) return false;
            for (var node = this; node.Count > 0; node = node.parent)
                if (!other.Contains(node.position))
                    return false;
            return true;
        }
    }

    private sealed class ConstructionNode
    {
        public Vector3Int position;
        public ConstructionNode parent;
        public ConstructionSupports supports;
        public int supportsHash;
        public int travelCost;
        public Vector3Int? newSupport;
        public long sequence;
    }

    private sealed class ConstructionStateComparer : IEqualityComparer<ConstructionNode>
    {
        public bool Equals(ConstructionNode a, ConstructionNode b)
            => ReferenceEquals(a, b) || (a != null && b != null && a.position == b.position &&
                                         a.supportsHash == b.supportsHash && a.supports.SetEquals(b.supports));

        public int GetHashCode(ConstructionNode node)
            => unchecked(node.position.GetHashCode() * 397 ^ node.supportsHash ^ node.supports.Count);
    }

    private sealed class ConstructionNodeComparer : IComparer<ConstructionNode>
    {
        public int Compare(ConstructionNode a, ConstructionNode b)
        {
            int blocks = a.supports.Count.CompareTo(b.supports.Count);
            if (blocks != 0) return blocks;
            int distance = a.travelCost.CompareTo(b.travelCost);
            return distance != 0 ? distance : a.sequence.CompareTo(b.sequence);
        }
    }

    public static bool IsWalkable(VoxelWorld world, Vector3 targetPos, bool checkPawns = true)
    {
        Vector3Int feetPos = new Vector3Int(Mathf.RoundToInt(targetPos.x), Mathf.RoundToInt(targetPos.y),
            Mathf.RoundToInt(targetPos.z));

        if (!IsTerrainWalkable(world, feetPos)) return false;

        return !checkPawns || !IsPawnOccupied(feetPos);
    }

    private static bool IsPawnOccupied(Vector3Int feetPos)
    {
        Vector3 checkCenter = feetPos + new Vector3(0.5f, PawnFeetClearance + PawnBodyHeight * 0.5f, 0.5f);
        Vector3 halfExtents = new Vector3(PawnHalfWidth, PawnBodyHeight * 0.5f, PawnHalfWidth);
        int hitCount = Physics.OverlapBoxNonAlloc(checkCenter, halfExtents, pawnColliderBuffer);
        Collider[] hits = pawnColliderBuffer;
        if (hitCount == pawnColliderBuffer.Length)
        {
            hits = Physics.OverlapBox(checkCenter, halfExtents);
            hitCount = hits.Length;
        }

        for (int i = 0; i < hitCount; i++)
            if (hits[i].GetComponentInParent<Pawn>() != null)
                return true;
        foreach (var pawn in Pawn.ActivePawns)
            if (pawn.LogicalGridPos == feetPos)
                return true;
        return false;
    }

    // --- A* PATHFINDING WITH PARTIAL PATH SUPPORT ---
    public static List<Vector3Int> FindPath(VoxelWorld world, Vector3Int start, Vector3Int target, int maxSearch = 5000,
        bool stopAdjacent = false, bool avoidSelf = false, bool checkPawns = true, Pawn pawn = null)
    {
        return Search(world, start,
            cell => stopAdjacent ? IsAdjacent(cell, target, avoidSelf) : cell == target,
            cell => GetDist(cell, target), maxSearch, checkPawns, pawn, allowPartial: true);
    }

    internal static PathSearch BeginPath(Pawn pawn, Vector3Int target, int maxSearch = 5000,
        bool stopAdjacent = false, bool avoidSelf = false, bool checkPawns = true)
        => new PathSearch(pawn.World, pawn.LogicalGridPos,
            cell => stopAdjacent ? IsAdjacent(cell, target, avoidSelf) : cell == target,
            cell => GetDist(cell, target), maxSearch, pawn, checkPawns, true);

    internal static PathSearch BeginPathToZone(Pawn pawn, PawnZone zone)
        => new PathSearch(pawn.World, pawn.LogicalGridPos, zone.Contains, zone.DistanceTo, 5000, pawn,
            allowPartial: true);

    internal static PathSearch BeginPathIntoAllowedArea(Pawn pawn)
        => new PathSearch(pawn.World, pawn.LogicalGridPos, pawn.AllowsPathCell, pawn.DistanceToAllowedArea,
            5000, pawn, allowPartial: true, enteringAllowedArea: true);

    internal static PathSearch BeginTradePath(Pawn pawn, Vector3Int target)
        => new PathSearch(pawn.World, pawn.LogicalGridPos, cell => CanReachForTrade(cell, target),
            cell => Mathf.Max(0, GetDist(cell, target) - 2), 5000, pawn);

    public static List<Vector3Int> FindPathToZone(Pawn pawn, PawnZone zone)
    {
        return Search(pawn.World, pawn.LogicalGridPos, zone.Contains, zone.DistanceTo,
            5000, true, pawn, allowPartial: true);
    }

    internal static bool CanReachForTrade(Vector3Int from, Vector3Int to)
        => Mathf.Abs(from.x - to.x) + Mathf.Abs(from.z - to.z) == 1 && Mathf.Abs(from.y - to.y) <= 1;

    internal static List<Vector3Int> FindTradePath(Pawn pawn, Vector3Int target)
        => Search(pawn.World, pawn.LogicalGridPos, cell => CanReachForTrade(cell, target),
            cell => Mathf.Max(0, GetDist(cell, target) - 2), 5000, true, pawn, allowPartial: false);

    internal static List<Vector3Int> FindMiningPath(Pawn pawn, Vector3Int target)
        => Search(pawn.World, pawn.LogicalGridPos, cell => CanReachForMining(pawn.World, cell, target),
            cell => GetDist(cell, target), 5000, true, pawn, allowPartial: false);

    internal static PathSearch BeginMiningPath(Pawn pawn, Vector3Int target)
        => new PathSearch(pawn.World, pawn.LogicalGridPos, cell => CanReachForMining(pawn.World, cell, target),
            cell => GetDist(cell, target), 5000, pawn);

    internal static bool CanReachForMining(VoxelWorld world, Vector3Int feet, Vector3Int target)
    {
        if (!world.IsBlockPositionLoaded(target) || world.GetBlock(target) == null ||
            target == feet || target == feet + Vector3Int.up) return false;

        Vector3 eye = (Vector3)feet + new Vector3(0.5f, 1.6f, 0.5f);
        BlockData targetBlock = world.GetBlock(target);
        Vector3 min = (Vector3)target + targetBlock.boundsMin;
        Vector3 max = (Vector3)target + targetBlock.boundsMax;
        Vector3 closest = new Vector3(Mathf.Clamp(eye.x, min.x, max.x),
            Mathf.Clamp(eye.y, min.y, max.y), Mathf.Clamp(eye.z, min.z, max.z));
        if ((closest - eye).sqrMagnitude > Mode_Survival.InteractReach * Mode_Survival.InteractReach) return false;

        // Sample each face facing the pawn, including the closest point and near its corners.
        for (int axis = 0; axis < 3; axis++)
        {
            if (eye[axis] >= min[axis] && eye[axis] <= max[axis]) continue;
            int u = (axis + 1) % 3, v = (axis + 2) % 3;
            Vector3 point = closest;
            point[axis] = eye[axis] < min[axis] ? min[axis] : max[axis];
            if (MiningRayClear(world, eye, point, target)) return true;
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                point[u] = Mathf.Lerp(min[u], max[u], i == 0 ? 0.01f : i == 1 ? 0.5f : 0.99f);
                point[v] = Mathf.Lerp(min[v], max[v], j == 0 ? 0.01f : j == 1 ? 0.5f : 0.99f);
                if (MiningRayClear(world, eye, point, target)) return true;
            }
        }

        return false;
    }

    private static bool MiningRayClear(VoxelWorld world, Vector3 eye, Vector3 surface, Vector3Int target)
    {
        Vector3 delta = surface - eye;
        if (delta.sqrMagnitude > Mode_Survival.InteractReach * Mode_Survival.InteractReach) return false;
        BlockData targetBlock = world.GetBlock(target);
        Vector3 center = (Vector3)target + (targetBlock.boundsMin + targetBlock.boundsMax) * 0.5f;
        Vector3 end = Vector3.Lerp(surface, center, 0.001f);
        return TraceMiningRay(world, eye, end, target, out _);
    }

    internal static bool TryFindMiningLeafObstruction(VoxelWorld world, Vector3Int feet,
        Vector3Int target, out Vector3Int leaf)
    {
        leaf = default;
        BlockData targetBlock = world.GetBlock(target);
        if (targetBlock == null) return false;
        Vector3 eye = (Vector3)feet + new Vector3(0.5f, 1.6f, 0.5f);
        Vector3 center = (Vector3)target + (targetBlock.boundsMin + targetBlock.boundsMax) * 0.5f;
        if (TraceMiningRay(world, eye, center, target, out Vector3Int? obstruction) || !obstruction.HasValue)
            return false;
        Vector3Int cell = obstruction.Value;
        if (!PawnZone.IsNaturalTreePart(world, cell) || !world.GetBlock(cell).isTreeLeaf ||
            !CanReachForMining(world, feet, cell)) return false;
        leaf = cell;
        return true;
    }

    private static bool TraceMiningRay(VoxelWorld world, Vector3 eye, Vector3 end,
        Vector3Int target, out Vector3Int? obstruction)
    {
        obstruction = null;
        Vector3 delta = end - eye;
        Vector3Int cell = Vector3Int.FloorToInt(eye);
        Vector3Int step = new Vector3Int(delta.x > 0 ? 1 : -1, delta.y > 0 ? 1 : -1, delta.z > 0 ? 1 : -1);
        while (cell != target)
        {
            if (!world.IsBlockPositionLoaded(cell)) return false;
            BlockData block = world.GetBlock(cell);
            if (block != null && !block.isLiquid)
            {
                var bounds = new Bounds((Vector3)cell + (block.boundsMin + block.boundsMax) * 0.5f,
                    block.boundsMax - block.boundsMin);
                if (bounds.Contains(eye) ||
                    (bounds.IntersectRay(new Ray(eye, delta.normalized), out float distance) &&
                     distance < delta.magnitude))
                {
                    obstruction = cell;
                    return false;
                }
            }

            float x = Crossing(0), y = Crossing(1), z = Crossing(2);
            float next = Mathf.Min(x, Mathf.Min(y, z));
            if (next > 1f) return false;
            if (x == next) cell.x += step.x;
            if (y == next) cell.y += step.y;
            if (z == next) cell.z += step.z;
        }

        return true;

        float Crossing(int axis) => Mathf.Abs(delta[axis]) < 0.000001f
            ? float.PositiveInfinity
            : ((cell[axis] + (step[axis] > 0 ? 1 : 0)) - eye[axis]) / delta[axis];
    }

    internal static List<Vector3Int> FindPathIntoAllowedArea(Pawn pawn)
        => Search(pawn.World, pawn.LogicalGridPos, pawn.AllowsPathCell, pawn.DistanceToAllowedArea,
            5000, true, pawn, allowPartial: true, enteringAllowedArea: true);

    public static List<Vector3Int> FindPickupPath(Pawn pawn, Vector3 position, Predicate<Vector3> canCollectFrom = null)
    {
        return Search(pawn.World, pawn.LogicalGridPos,
            cell => VoxelItemDrop.IsInPickupRange(pawn.GetVisualPosition(cell), position) &&
                    (canCollectFrom == null || canCollectFrom(pawn.GetVisualPosition(cell))),
            cell => Mathf.Max(0,
                Mathf.FloorToInt(Vector3.Distance(pawn.GetVisualPosition(cell), position) -
                                 VoxelItemDrop.PickupRadius)),
            5000, true, pawn, allowPartial: false);
    }

    internal static PathSearch BeginPickupPath(Pawn pawn, Vector3 position, Predicate<Vector3> canCollectFrom = null)
        => new PathSearch(pawn.World, pawn.LogicalGridPos,
            cell => VoxelItemDrop.IsInPickupRange(pawn.GetVisualPosition(cell), position) &&
                    (canCollectFrom == null || canCollectFrom(pawn.GetVisualPosition(cell))),
            cell => Mathf.Max(0,
                Mathf.FloorToInt(Vector3.Distance(pawn.GetVisualPosition(cell), position) -
                                 VoxelItemDrop.PickupRadius)),
            5000, pawn);

    private static IEnumerator SearchIncremental(PathSearch request, VoxelWorld world, Vector3Int start,
        Predicate<Vector3Int> isGoal, Func<Vector3Int, int> distance, int maxSearch, Pawn pawn,
        bool checkPawns, bool allowPartial, bool enteringAllowedArea)
    {
        var result = new SearchResult();
        var walking = WalkSearch(result, world, start, isGoal, distance, maxSearch, checkPawns, pawn, allowPartial,
            enteringAllowedArea);
        try
        {
            while (walking.MoveNext()) yield return null;
        }
        finally
        {
            (walking as IDisposable)?.Dispose();
        }

        if (result.path != null &&
            (result.path.Count == 0 ? isGoal(start) : isGoal(result.path[result.path.Count - 1])))
        {
            request.Result = result.path;
            yield break;
        }

        if (pawn != null && pawn.IsControllable && pawn.buildPaths && pawn.JobTracker != null &&
            checkPawns && pawn.JobTracker.PathBuildingBlockCount() > 0)
        {
            var partial = result.path;
            result.path = null;
            var construction = ConstructionSearch(result, world, start, isGoal, maxSearch, pawn, enteringAllowedArea);
            try
            {
                while (construction.MoveNext()) yield return null;
            }
            finally
            {
                (construction as IDisposable)?.Dispose();
            }

            if (result.path == null) result.path = partial;
        }

        request.Result = result.path;
    }

    private static List<Vector3Int> Search(VoxelWorld world, Vector3Int start, Predicate<Vector3Int> isGoal,
        Func<Vector3Int, int> distance, int maxSearch, bool checkPawns, Pawn pawn, bool allowPartial,
        bool enteringAllowedArea = false)
    {
        List<Vector3Int> walking = SearchWalking(world, start, isGoal, distance, maxSearch, checkPawns,
            pawn, allowPartial, enteringAllowedArea);
        if (walking != null && (walking.Count == 0 ? isGoal(start) : isGoal(walking[walking.Count - 1])))
            return walking;
        if (pawn != null && pawn.IsControllable && pawn.buildPaths && pawn.JobTracker != null &&
            checkPawns && pawn.JobTracker.PathBuildingBlockCount() > 0)
        {
            List<Vector3Int> constructed =
                SearchConstruction(world, start, isGoal, maxSearch, pawn, enteringAllowedArea);
            if (constructed != null) return constructed;
        }

        return walking;
    }

    private static List<Vector3Int> SearchWalking(VoxelWorld world, Vector3Int start, Predicate<Vector3Int> isGoal,
        Func<Vector3Int, int> distance, int maxSearch, bool checkPawns, Pawn pawn, bool allowPartial,
        bool enteringAllowedArea)
    {
        using var marker = WalkingMarker.Auto();
        using var cost = VoxelPerformance.Measure(VoxelCost.Walking);
        VoxelPerformance.Count(VoxelWork.WalkingSearches);
        var result = new SearchResult();
        var search = WalkSearch(result, world, start, isGoal, distance, maxSearch, checkPawns, pawn, allowPartial,
            enteringAllowedArea);
        while (search.MoveNext())
        {
        }

        return result.path;
    }

    private static IEnumerator WalkSearch(SearchResult result, VoxelWorld world, Vector3Int start,
        Predicate<Vector3Int> isGoal,
        Func<Vector3Int, int> distance, int maxSearch, bool checkPawns, Pawn pawn, bool allowPartial,
        bool enteringAllowedArea)
    {
        if (isGoal(start) && (pawn == null || pawn.AllowsPathCell(start)))
        {
            result.path = new List<Vector3Int>();
            yield break;
        }

        HashSet<Vector3Int> occupiedPawns = checkPawns ? GetPawnPositions() : noOccupiedPawns;

        HashSet<Vector3Int> closed = new HashSet<Vector3Int>();
        Dictionary<Vector3Int, PathNode> open = new Dictionary<Vector3Int, PathNode>();
        var frontier = new SortedSet<PathNode>(new PathNodeComparer());
        long sequence = 0;

        PathNode startNode = new PathNode { pos = start, gCost = 0, hCost = distance(start) * 10, parent = null };
        open.Add(start, startNode);
        frontier.Add(startNode);

        // Keep track of the node closest to the target in case we run out of search iterations
        PathNode closestNode = startNode;
        int iterations = 0;

        while (open.Count > 0 && iterations < maxSearch)
        {
            iterations++;
            VoxelPerformance.Count(VoxelWork.WalkingNodes);

            PathNode current = frontier.Min;
            frontier.Remove(current);

            // Update the closest node we've seen so far
            if (current.hCost < closestNode.hCost)
            {
                closestNode = current;
            }

            // Check Win Condition (We made it all the way!)
            if (current != startNode && isGoal(current.pos))
            {
                result.path = RetracePath(startNode, current);
                yield break;
            }

            open.Remove(current.pos);
            closed.Add(current.pos);

            // Get Neighbors
            bool canStepUp = !BlocksPawnCell(world.GetBlock(current.pos + (Vector3Int.up * 2)), 0f,
                PawnHeadClearance);

            foreach (var d in pathDirections)
            {
                Vector3Int basePos = current.pos + d;
                if (pawn != null && !pawn.AllowsPathCell(basePos, enteringAllowedArea)) continue;
                Vector3Int actualPos = basePos;
                bool valid = false;

                if (canStepUp && IsWalkableForPath(world, basePos + Vector3Int.up, occupiedPawns))
                {
                    actualPos = basePos + Vector3Int.up;
                    valid = true;
                }
                else if (IsWalkableForPath(world, basePos, occupiedPawns))
                {
                    actualPos = basePos;
                    valid = true;
                }
                else if (IsWalkableForPath(world, basePos + Vector3Int.down, occupiedPawns))
                {
                    actualPos = basePos + Vector3Int.down;
                    valid = true;
                }

                if (!valid && TryFindFallLanding(world, basePos, occupiedPawns, out Vector3Int fallLanding))
                {
                    actualPos = fallLanding;
                    valid = true;
                }

                yield return null;

                if (!valid || closed.Contains(actualPos)) continue;

                int moveCost = current.gCost + 10 + (pawn != null ? pawn.ZonePathCost(actualPos) : 0);
                if (actualPos.y > current.pos.y)
                {
                    moveCost += 5;
                }
                else if (actualPos.y < current.pos.y)
                {
                    int fallDistance = current.pos.y - actualPos.y;
                    moveCost += 5 + (fallDistance * fallDistance * 10);
                }

                if (!open.TryGetValue(actualPos, out PathNode neighborNode))
                {
                    neighborNode = new PathNode
                    {
                        pos = actualPos, parent = current, gCost = moveCost,
                        hCost = distance(actualPos) * 10, sequence = ++sequence
                    };
                    open.Add(actualPos, neighborNode);
                    frontier.Add(neighborNode);
                }
                else if (moveCost < neighborNode.gCost)
                {
                    frontier.Remove(neighborNode);
                    neighborNode.gCost = moveCost;
                    neighborNode.parent = current;
                    frontier.Add(neighborNode);
                }
            }
        }

        // OUT OF RESOURCES OR NO PATH. 
        // If we found a node closer than where we started, return a partial path to that node.
        if (allowPartial && closestNode != startNode)
        {
            result.path = RetracePath(startNode, closestNode);
        }
    }

    private static List<Vector3Int> SearchConstruction(VoxelWorld world, Vector3Int start,
        Predicate<Vector3Int> isGoal, int maxSearch, Pawn pawn, bool enteringAllowedArea)
    {
        using var marker = ConstructionMarker.Auto();
        using var cost = VoxelPerformance.Measure(VoxelCost.Construction);
        VoxelPerformance.Count(VoxelWork.ConstructionSearches);
        var result = new SearchResult();
        var search = ConstructionSearch(result, world, start, isGoal, maxSearch, pawn, enteringAllowedArea);
        while (search.MoveNext())
        {
        }

        return result.path;
    }

    private static IEnumerator ConstructionSearch(SearchResult result, VoxelWorld world, Vector3Int start,
        Predicate<Vector3Int> isGoal, int maxSearch, Pawn pawn, bool enteringAllowedArea)
    {
        int available = pawn.JobTracker.PathBuildingBlockCount();
        var occupied = GetPawnPositions();
        occupied.Remove(start);
        var initial = new ConstructionNode { position = start, supports = ConstructionSupports.Empty };
        var open = new SortedSet<ConstructionNode>(new ConstructionNodeComparer()) { initial };
        var best = new Dictionary<ConstructionNode, int>(new ConstructionStateComparer());
        best.Add(initial, 0);
        int iterations = 0;
        long sequence = 0;
        while (open.Count > 0 && iterations++ < maxSearch)
        {
            VoxelPerformance.Count(VoxelWork.ConstructionNodes);
            ConstructionNode current = open.Min;
            open.Remove(current);
            if (best[current] != current.travelCost)
            {
                yield return null;
                continue;
            }

            if (isGoal(current.position))
            {
                var path = new ConstructionPath();
                for (ConstructionNode node = current; node.parent != null; node = node.parent)
                {
                    path.Add(node.position);
                    if (node.newSupport.HasValue) path.supports.Add(node.newSupport.Value);
                }

                path.Reverse();
                result.path = path;
                yield break;
            }

            foreach (Vector3Int direction in pathDirections)
            {
                Vector3Int basePos = current.position + direction;
                for (int height = -1; height <= 1; height++)
                {
                    Vector3Int next = basePos + Vector3Int.up * height;
                    Vector3Int support = next + Vector3Int.down;
                    if (!world.IsBlockPositionLoaded(support) || !world.IsBlockPositionLoaded(next) ||
                        !world.IsBlockPositionLoaded(next + Vector3Int.up) ||
                        !pawn.AllowsPathCell(next, enteringAllowedArea) || occupied.Contains(next) ||
                        ConstructionSolid(world, current, next, PawnFeetClearance, 1f) ||
                        ConstructionSolid(world, current, next + Vector3Int.up, 0f, PawnHeadClearance) ||
                        (height > 0 && ConstructionSolid(world, current,
                            current.position + Vector3Int.up * 2, 0f, PawnHeadClearance)))
                        continue;

                    bool place = !ConstructionSupportSolid(world, current, support);
                    if (place && (current.supports.Count >= available ||
                                  !pawn.AllowsPathCell(support, enteringAllowedArea) ||
                                  pawn.JobTracker.IsCurrentJobTarget(support) || world.GetBlock(support) != null ||
                                  occupied.Contains(support) ||
                                  occupied.Contains(support + Vector3Int.down) ||
                                  !HasSupportNeighbor(world, current, support))) continue;
                    var supports = current.supports;
                    if (place) supports = supports.Add(support);
                    var candidate = new ConstructionNode
                    {
                        position = next, parent = current, supports = supports,
                        supportsHash = place ? current.supportsHash ^ support.GetHashCode() : current.supportsHash,
                        newSupport = place ? support : (Vector3Int?)null,
                        travelCost = current.travelCost + 10 + (height == 0 ? 0 : 5) + pawn.ZonePathCost(next),
                        sequence = ++sequence
                    };
                    if (best.TryGetValue(candidate, out int cost) && cost <= candidate.travelCost) continue;
                    best[candidate] = candidate.travelCost;
                    open.Add(candidate);
                }
            }

            yield return null;
        }
    }

    private static bool ConstructionSolid(VoxelWorld world, ConstructionNode node, Vector3Int position,
        float minY, float maxY)
        => node.supports.Contains(position) || BlocksPawnCell(world.GetBlock(position), minY, maxY);

    private static bool ConstructionSupportSolid(VoxelWorld world, ConstructionNode node, Vector3Int position)
        => node.supports.Contains(position) || IsSupportingBlock(world.GetBlock(position));

    private static bool HasSupportNeighbor(VoxelWorld world, ConstructionNode node, Vector3Int position)
    {
        foreach (Vector3Int direction in pathDirections)
            if (IsSolidSupport(world, node, position + direction))
                return true;
        return IsSolidSupport(world, node, position + Vector3Int.up) ||
               IsSolidSupport(world, node, position + Vector3Int.down);
    }

    private static bool IsSolidSupport(VoxelWorld world, ConstructionNode node, Vector3Int position)
    {
        if (!world.IsBlockPositionLoaded(position)) return false;
        if (node.supports.Contains(position)) return true;
        BlockData block = world.GetBlock(position);
        return IsSupportingBlock(block);
    }

    internal static bool TryStartPathStep(Pawn pawn, List<Vector3Int> path, int index, bool enteringAllowedArea = false)
    {
        Vector3Int next = path[index];
        if (!pawn.AllowsPathCell(next, enteringAllowedArea)) return false;
        if (IsWalkable(pawn.World, next))
        {
            pawn.StartMovingTo(next);
            return true;
        }

        Vector3Int support = next + Vector3Int.down;
        if (!(path is ConstructionPath construction) || !construction.supports.Contains(support) ||
            !pawn.buildPaths || !pawn.World.IsBlockPositionLoaded(support) ||
            !pawn.World.IsBlockPositionLoaded(next) || !pawn.World.IsBlockPositionLoaded(next + Vector3Int.up) ||
            !pawn.AllowsPathCell(support, enteringAllowedArea) || pawn.JobTracker.IsCurrentJobTarget(support) ||
            pawn.World.GetBlock(support) != null || pawn.World.GetBlock(next) != null ||
            pawn.World.GetBlock(next + Vector3Int.up) != null || IsPawnOccupied(next)) return false;
        var current = new ConstructionNode { supports = ConstructionSupports.Empty };
        if (!HasSupportNeighbor(pawn.World, current, support)) return false;
        foreach (Pawn other in Pawn.ActivePawns)
            if (other != pawn && other.World == pawn.World &&
                (other.LogicalGridPos == support || other.LogicalGridPos + Vector3Int.up == support ||
                 other.LogicalGridPos == next || other.LogicalGridPos + Vector3Int.up == next))
                return false;
        Collider[] hits = Physics.OverlapBox((Vector3)support + Vector3.one * 0.5f, Vector3.one * 0.3f);
        foreach (Collider hit in hits)
            if (hit.GetComponentInParent<Pawn>() != null)
                return false;
        BlockData material = pawn.JobTracker.PathBuildingMaterial();
        if (material == null || BlockManager.Instance == null ||
            BlockManager.Instance.GetBlockId(material) == 0) return false;
        if (!pawn.World.TryModifyBlock(support, material, out string error))
        {
            Debug.LogWarning(error, pawn);
            return false;
        }

        pawn.ConsumeItem(material);
        if (!IsWalkable(pawn.World, next)) return false;
        pawn.StartMovingTo(next);
        return true;
    }

    private static List<Vector3Int> RetracePath(PathNode startNode, PathNode endNode)
    {
        List<Vector3Int> path = new List<Vector3Int>();
        PathNode current = endNode;

        while (current != startNode)
        {
            path.Add(current.pos);
            current = current.parent;
        }

        path.Reverse();
        return path;
    }

    private static bool IsTerrainWalkable(VoxelWorld world, Vector3Int feetPos)
    {
        return IsSupportingBlock(world.GetBlock(feetPos + Vector3Int.down)) &&
               !IsPawnBodyBlocked(world, feetPos);
    }

    private static bool IsPawnBodyBlocked(VoxelWorld world, Vector3Int feetPos)
    {
        return BlocksPawnCell(world.GetBlock(feetPos), PawnFeetClearance, 1f) ||
               BlocksPawnCell(world.GetBlock(feetPos + Vector3Int.up), 0f, PawnHeadClearance);
    }

    private static bool BlocksPawnCell(BlockData block, float minY, float maxY)
    {
        return HasBlockCollision(block) &&
               block.boundsMin.x < 0.5f + PawnHalfWidth &&
               block.boundsMax.x > 0.5f - PawnHalfWidth &&
               block.boundsMin.z < 0.5f + PawnHalfWidth &&
               block.boundsMax.z > 0.5f - PawnHalfWidth &&
               block.boundsMin.y < maxY - CollisionEpsilon &&
               block.boundsMax.y > minY + CollisionEpsilon;
    }

    private static bool IsSupportingBlock(BlockData block)
    {
        return HasBlockCollision(block) &&
               block.boundsMin.y < 1f - CollisionEpsilon &&
               block.boundsMax.y >= 1f - CollisionEpsilon &&
               block.boundsMin.x < 0.5f + PawnHalfWidth &&
               block.boundsMax.x > 0.5f - PawnHalfWidth &&
               block.boundsMin.z < 0.5f + PawnHalfWidth &&
               block.boundsMax.z > 0.5f - PawnHalfWidth;
    }

    private static bool HasBlockCollision(BlockData block) => block != null && !block.isLiquid;

private static bool IsWalkableForPath(VoxelWorld world, Vector3Int feetPos, HashSet<Vector3Int> occupiedPawns)
{
    return IsTerrainWalkable(world, feetPos) && !occupiedPawns.Contains(feetPos);
}

private static bool TryFindFallLanding(VoxelWorld world, Vector3Int basePos, HashSet<Vector3Int> occupiedPawns,
    out Vector3Int landing)
{
    landing = basePos;

    if (IsPawnBodyBlocked(world, basePos)) return false;

    for (int distance = 2; distance <= MaxFallDistance; distance++)
    {
        Vector3Int candidate = basePos + (Vector3Int.down * distance);

        if (IsPawnBodyBlocked(world, candidate))
            break;

        if (IsWalkableForPath(world, candidate, occupiedPawns))
        {
            landing = candidate;
            return true;
        }
    }

    return false;
}

private static HashSet<Vector3Int> GetPawnPositions()
{
    HashSet<Vector3Int> positions = new HashSet<Vector3Int>();
    foreach (var pawn in Pawn.ActivePawns)
    {
        positions.Add(pawn.LogicalGridPos);
    }

    return positions;
}

private static int GetDist(Vector3Int a, Vector3Int b)
{
    return Mathf.Abs(a.x - b.x) + Mathf.Abs(a.y - b.y) + Mathf.Abs(a.z - b.z);
}

public static bool IsAdjacent(Vector3Int pawnPos, Vector3Int targetPos, bool avoidSelf = false)
{
    if (avoidSelf)
    {
        if (pawnPos == targetPos || pawnPos + Vector3Int.up == targetPos) return false;
    }
    else
    {
        if (pawnPos == targetPos) return false;
    }

    return Mathf.Abs(pawnPos.x - targetPos.x) <= 1 &&
           Mathf.Abs(pawnPos.y - targetPos.y) <= 2 &&
           Mathf.Abs(pawnPos.z - targetPos.z) <= 1;
}
}