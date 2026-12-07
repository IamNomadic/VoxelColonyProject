using System;
using System.Diagnostics;

internal enum VoxelWork
{
    WalkingSearches,
    ConstructionSearches,
    WalkingNodes,
    ConstructionNodes,
    SupportCopies,
    IncrementalSteps,
    SkyNodes,
    LocalNodes,
    LightChunks,
    ChangedLightChunks,
    LightVertices,
    LightUploadBytes,
    StaleLightUploads,
    FogUploadBytes,
    SkyColumnBuilds,
    LightBufferAllocations,
    Count
}

internal enum VoxelCost
{
    Walking,
    Construction,
    IncrementalPath,
    LightingSolver,
    LightingVertices,
    LightingUpload,
    MeshGeometry,
    MeshUpload,
    Collider,
    FogUpload,
    Count
}

internal static class VoxelPerformance
{
    internal static bool Enabled { get; private set; }
    private static readonly long[] work = new long[(int)VoxelWork.Count];
    private static readonly double[] costs = new double[(int)VoxelCost.Count];
    private static readonly double[] maxima = new double[(int)VoxelCost.Count];
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private static Unity.Profiling.ProfilerCounterValue<long>[] workCounters;
    private static Unity.Profiling.ProfilerCounterValue<long>[] costCounters;
#endif

    internal static void Start()
    {
        if (Enabled) throw new InvalidOperationException("A voxel performance capture is already running.");
        Clear();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (workCounters == null)
        {
            workCounters = new Unity.Profiling.ProfilerCounterValue<long>[work.Length];
            costCounters = new Unity.Profiling.ProfilerCounterValue<long>[costs.Length];
            for (int i = 0; i < work.Length; i++)
                workCounters[i] = new Unity.Profiling.ProfilerCounterValue<long>(
                    Unity.Profiling.ProfilerCategory.Scripts, "Voxel Work/" + (VoxelWork)i,
                    Unity.Profiling.ProfilerMarkerDataUnit.Count,
                    Unity.Profiling.ProfilerCounterOptions.FlushOnEndOfFrame);
            for (int i = 0; i < costs.Length; i++)
                costCounters[i] = new Unity.Profiling.ProfilerCounterValue<long>(
                    Unity.Profiling.ProfilerCategory.Scripts, "Voxel Cost/" + (VoxelCost)i,
                    Unity.Profiling.ProfilerMarkerDataUnit.TimeNanoseconds,
                    Unity.Profiling.ProfilerCounterOptions.FlushOnEndOfFrame);
        }
#endif
        Enabled = true;
    }

    internal static void Stop()
    {
        Enabled = false;
        Clear();
    }

    [Conditional("UNITY_EDITOR"), Conditional("DEVELOPMENT_BUILD")]
    internal static void Count(VoxelWork kind, long amount = 1)
    {
        if (!Enabled) return;
        work[(int)kind] += amount;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        workCounters[(int)kind].Value = work[(int)kind];
#endif
    }

    internal static Scope Measure(VoxelCost kind) => new Scope(kind);

    internal readonly struct Scope : IDisposable
    {
        private readonly VoxelCost kind;
        private readonly long start;

        internal Scope(VoxelCost kind)
        {
            this.kind = kind;
            start = Enabled ? Stopwatch.GetTimestamp() : 0;
        }

        public void Dispose()
        {
            if (start == 0 || !Enabled) return;
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            costs[(int)kind] += ms;
            maxima[(int)kind] = Math.Max(maxima[(int)kind], ms);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            costCounters[(int)kind].Value = (long)(costs[(int)kind] * 1000000.0);
#endif
        }
    }

    internal static void Take(long[] targetWork, double[] targetCosts, double[] targetMaxima)
    {
        Array.Copy(work, targetWork, work.Length);
        Array.Copy(costs, targetCosts, costs.Length);
        Array.Copy(maxima, targetMaxima, maxima.Length);
        Clear();
    }

    private static void Clear()
    {
        Array.Clear(work, 0, work.Length);
        Array.Clear(costs, 0, costs.Length);
        Array.Clear(maxima, 0, maxima.Length);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (workCounters == null) return;
        for (int i = 0; i < workCounters.Length; i++) workCounters[i].Value = 0;
        for (int i = 0; i < costCounters.Length; i++) costCounters[i].Value = 0;
#endif
    }
}