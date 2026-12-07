using System;
using System.Collections.Generic;
using UnityEngine;

public sealed class ColonyWorkOrder
{
    private sealed class Task
    {
        public Job job;
        public PawnJobTracker owner;
        public bool done;
        public readonly Dictionary<PawnJobTracker, float> retryAt = new Dictionary<PawnJobTracker, float>();
    }

    private readonly List<Task> tasks = new List<Task>();
    private readonly Dictionary<Job, Task> tasksByJob = new Dictionary<Job, Task>();
    private readonly HashSet<PawnJobTracker> workers = new HashSet<PawnJobTracker>();
    private readonly VoxelWorld world;
    private float nextRefresh;
    private int priority = 3;

    public string Name { get; set; }
    public int Priority
    {
        get => priority;
        set
        {
            if (value < 1 || value > 4) throw new ArgumentOutOfRangeException(nameof(value));
            if (priority == value) return;
            priority = value;
            foreach (var worker in workers) worker.RefreshWorkPriorities();
        }
    }
    public bool ShowTint { get; set; } = true;
    public bool ShowOutline { get; set; }
    public JobDef Kind { get; }
    public BlockData Material { get; private set; }
    public bool NeedsMaterial => Kind == JobDef.Place && Material == null;
    public Vector3Int Min { get; private set; }
    public Vector3Int Max { get; private set; }
    public int Total => tasks.Count;
    public int Remaining { get; private set; }
    public bool IsComplete => Remaining == 0;
    public bool IsCancelled { get; private set; }
    public int WorkerCount => workers.Count;

    public ColonyWorkOrder(VoxelWorld world, JobDef kind, BlockData material, Vector3Int a, Vector3Int b)
        : this(world, kind, material, a, b, true) { }

    private ColonyWorkOrder(VoxelWorld world, JobDef kind, BlockData material, Vector3Int a, Vector3Int b, bool populate)
    {
        if (kind != JobDef.Mine && kind != JobDef.Place) throw new ArgumentOutOfRangeException(nameof(kind));
        this.world = world;
        Kind = kind;
        Material = material;
        Min = Vector3Int.Min(a, b);
        Max = Vector3Int.Max(a, b);
        Name = kind == JobDef.Mine ? "Mine" : material != null ? $"Place {material.blockName}" : "Place area";
        if (populate) PopulateArea(null);
    }

    internal void ResizeArea(Vector3Int min, Vector3Int max)
    {
        if (IsCancelled || (Min == min && Max == max)) return;
        var retained = new Dictionary<Vector3Int, Task>();
        foreach (var task in tasks)
        {
            Vector3Int cell = task.job.TargetGrid;
            if (cell.x >= min.x && cell.x <= max.x && cell.y >= min.y && cell.y <= max.y &&
                cell.z >= min.z && cell.z <= max.z)
                retained.Add(cell, task);
            else
                task.owner?.ReleaseWorkOrderJob(task.job);
        }

        Min = min;
        Max = max;
        tasks.Clear();
        tasksByJob.Clear();
        PopulateArea(retained);
    }

    private void PopulateArea(Dictionary<Vector3Int, Task> retained)
    {
        var targets = new List<Vector3Int>();
        for (long x = Min.x; x <= Max.x; x++)
        for (long y = Min.y; y <= Max.y; y++)
        for (long z = Min.z; z <= Max.z; z++)
        {
            var cell = new Vector3Int((int)x, (int)y, (int)z);
            if (retained != null && retained.ContainsKey(cell))
            {
                targets.Add(cell);
                continue;
            }
            if (!world.IsBlockPositionLoaded(cell)) continue;
            if ((world.GetBlock(cell) == null) == (Kind == JobDef.Place)) targets.Add(cell);
        }

        var plan = Kind == JobDef.Place ? new BuildAccessPlan(world, Min, Max) : null;
        if (plan != null) targets.Sort(plan.Compare);
        Remaining = 0;
        foreach (var target in targets)
        {
            if (retained == null || !retained.TryGetValue(target, out Task task))
                task = new Task { job = new Job(Kind, target, Material) { WorkOrder = this } };
            task.job.BuildPhase = plan?.GetPhase(target) ?? 0;
            tasks.Add(task);
            tasksByJob.Add(task.job, task);
            if (!task.done) Remaining++;
        }
    }

    public bool IsAssigned(PawnJobTracker worker) => workers.Contains(worker);

    public bool TryAssignMaterial(BlockData material)
    {
        if (!NeedsMaterial || IsCancelled || IsComplete || material == null || !material.CanPlace) return false;
        Material = material;
        if (Name == "Place area") Name = $"Place {material.blockName}";
        foreach (var task in tasks) task.job.BlockToPlace = material;
        return true;
    }

    internal int TaskIndex(Job job) => tasks.FindIndex(task => task.job == job);

    internal Job RestoreClaim(int index, PawnJobTracker worker)
    {
        var task = tasks[index];
        task.owner = worker;
        return task.job;
    }

    internal void RestoreWorker(PawnJobTracker worker)
    {
        if (worker.Pawn.IsControllable && workers.Add(worker)) worker.AddWorkOrder(this);
    }

    public ColonySave.OrderState CaptureState(int id)
    {
        var state = new ColonySave.OrderState
        {
            id = id, name = Name, kind = Kind, material = ColonySave.Key(Material),
            min = Min, max = Max, cancelled = IsCancelled, hideTint = !ShowTint, showOutline = ShowOutline,
            hasPriority = true, priority = Priority
        };
        foreach (var task in tasks)
        {
            var saved = new ColonySave.TaskState { job = ColonySave.JobState.Capture(task.job), done = task.done };
            foreach (var retry in task.retryAt)
            {
                if (retry.Key.Pawn == null || !retry.Key.Pawn.isActiveAndEnabled) continue;
                saved.retryWorkers.Add(retry.Key.Pawn.GetInstanceID());
                saved.retryTimes.Add(retry.Value);
            }
            state.tasks.Add(saved);
        }
        return state;
    }

    public static ColonyWorkOrder Restore(VoxelWorld world, ColonySave.OrderState state, Dictionary<int, Pawn> pawns)
    {
        var order = new ColonyWorkOrder(world, state.kind, ColonySave.Block(state.material), state.min, state.max, false)
        {
            Name = state.name, IsCancelled = state.cancelled, ShowTint = !state.hideTint, ShowOutline = state.showOutline,
            Priority = state.hasPriority ? state.priority : 3
        };
        foreach (var saved in state.tasks)
        {
            var job = saved.job.Restore();
            job.WorkOrder = order;
            var task = new Task { job = job, done = saved.done };
            for (int i = 0; i < saved.retryWorkers.Count; i++)
                if (pawns.TryGetValue(saved.retryWorkers[i], out Pawn worker)) task.retryAt[worker.JobTracker] = saved.retryTimes[i];
            order.tasks.Add(task);
            order.tasksByJob.Add(job, task);
            if (!task.done) order.Remaining++;
        }
        return order;
    }

    public void SetWorker(PawnJobTracker worker, bool assigned)
    {
        if (assigned)
        {
            if (worker.Pawn.IsControllable && !IsComplete && !IsCancelled && workers.Add(worker)) worker.AddWorkOrder(this);
            return;
        }
        if (!workers.Remove(worker)) return;
        worker.RemoveWorkOrder(this);
        foreach (var task in tasks)
        {
            if (task.owner == worker)
            {
                task.owner = null;
                if (IsSatisfied(task.job)) Complete(task);
            }
            task.retryAt.Remove(worker);
        }
    }

    public void Cancel()
    {
        IsCancelled = true;
        foreach (var worker in new List<PawnJobTracker>(workers)) SetWorker(worker, false);
    }

    public Job TryClaim(PawnJobTracker worker, float now)
    {
        if (IsComplete || IsCancelled || NeedsMaterial || !IsAssigned(worker)) return null;
        Pawn pawn = worker.Pawn;
        RefreshCompletion(now);
        if (Kind == JobDef.Place && !pawn.HasItem(Material)) return null;

        Task best = null;
        float distance = float.PositiveInfinity;
        int firstPhase = int.MaxValue;
        foreach (var task in tasks)
        {
            if (task.done) continue;
            if (!world.IsBlockPositionLoaded(task.job.TargetGrid) ||
                (task.retryAt.TryGetValue(worker, out float retry) && now < retry) ||
                (Kind == JobDef.Place && world.GetBlock(task.job.TargetGrid) != null)) continue;
            if (Kind == JobDef.Place)
            {
                if (task.job.BuildPhase > firstPhase) break;
                firstPhase = task.job.BuildPhase;
            }
            if (task.owner != null) continue;

            var target = task.job.TargetGrid;
            float candidateDistance = (target - pawn.LogicalGridPos).sqrMagnitude;
            if (best != null)
            {
                int height = Kind == JobDef.Mine ? target.y.CompareTo(best.job.TargetGrid.y) : 0;
                if (height < 0 || (height == 0 && candidateDistance >= distance)) continue;
            }
            best = task;
            distance = candidateDistance;
        }
        if (best == null) return null;
        best.owner = worker;
        best.job.FailCount = 0;
        return best.job;
    }

    public void Release(PawnJobTracker worker, Job job, bool attempted, float now)
    {
        if (!tasksByJob.TryGetValue(job, out var task) || task.owner != worker) return;
        task.owner = null;
        if (IsSatisfied(job)) Complete(task);
        else if (attempted) task.retryAt[worker] = now + 3f;
    }

    internal void RefreshCompletion(float now)
    {
        if (IsCancelled || IsComplete || now < nextRefresh) return;
        nextRefresh = now + 1f;
        foreach (var task in tasks)
            if (!task.done && task.owner == null && IsSatisfied(task.job)) Complete(task);
    }

    private bool IsSatisfied(Job job)
        => !NeedsMaterial && world != null && world.IsBlockPositionLoaded(job.TargetGrid) &&
           world.GetBlock(job.TargetGrid) == (Kind == JobDef.Mine ? null : Material);

    private void Complete(Task task)
    {
        task.done = true;
        task.retryAt.Clear();
        Remaining--;
    }
}
