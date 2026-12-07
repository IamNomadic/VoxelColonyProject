using System;
using System.Globalization;
using System.IO;
using Unity.Profiling;
using UnityEngine;

[DefaultExecutionOrder(-32000), DisallowMultipleComponent]
public sealed class VoxelPerformanceCapture : MonoBehaviour
{
    [Min(30)] public int capacity = 600;
    [Min(0)] public int warmupFrames = 60;
    [Min(0.1f)] public float frameBudgetMs = 16.667f;
    [Min(0.1f)] public float lightingBudgetMs = 1.25f;
    [Min(0.1f)] public float synchronousPathBudgetMs = 2f;
    [Min(0)] public int allocationBudgetBytes = 262144;
    public VoxelWorld world;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private sealed class Sample
    {
        internal int frame, generationQueue, meshQueue, lightingQueue, lightingPendingFrames;
        internal double frameMs, mainThreadMs;
        internal long allocations;
        internal readonly long[] work = new long[(int)VoxelWork.Count];
        internal readonly double[] costs = new double[(int)VoxelCost.Count];
        internal readonly double[] maxima = new double[(int)VoxelCost.Count];
    }

    private Sample[] samples;
    private double[] scratch;
    private int next, count, skipped, lightingPendingFrames;
    private double previousTime;
    private bool ownsCapture;
    private ProfilerRecorder mainThread, allocations;
    public int SampleCount => count;

    private void OnEnable()
    {
        if (!Application.isPlaying) return;
        if (VoxelPerformance.Enabled)
        {
            Debug.LogError("Only one voxel performance capture can run at a time.", this);
            enabled = false;
            return;
        }

        int length = Mathf.Max(30, capacity);
        samples = new Sample[length];
        for (int i = 0; i < length; i++) samples[i] = new Sample();
        scratch = new double[length];
        next = count = skipped = lightingPendingFrames = 0;
        previousTime = Time.realtimeSinceStartupAsDouble;
        mainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 1);
        allocations = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 1);
        if (!mainThread.Valid || !allocations.Valid)
            Debug.LogWarning("Some performance recorders are unavailable; CSV uses -1 for missing values.", this);
        VoxelPerformance.Start();
        ownsCapture = true;
    }

    private void Update()
    {
        if (!ownsCapture) return;
        double now = Time.realtimeSinceStartupAsDouble;
        Sample sample = samples[next];
        VoxelPerformance.Take(sample.work, sample.costs, sample.maxima);
        sample.frame = Time.frameCount - 1;
        sample.frameMs = (now - previousTime) * 1000;
        previousTime = now;
        sample.mainThreadMs = mainThread.Valid && mainThread.Count > 0 ? mainThread.LastValue / 1000000.0 : -1;
        sample.allocations = allocations.Valid && allocations.Count > 0 ? allocations.LastValue : -1;
        sample.generationQueue = world != null ? world.PendingGenerationCount : -1;
        sample.meshQueue = world != null ? world.PendingMeshCount : -1;
        sample.lightingQueue = world != null ? world.PendingLightingMeshCount : -1;
        lightingPendingFrames = world != null && world.IsLightingPending ? lightingPendingFrames + 1 : 0;
        sample.lightingPendingFrames = world != null ? lightingPendingFrames : -1;
        if (skipped++ <= Mathf.Max(0, warmupFrames)) return;
        next = (next + 1) % samples.Length;
        count = Math.Min(count + 1, samples.Length);
    }

    private void OnDisable()
    {
        if (!ownsCapture) return;
        mainThread.Dispose();
        allocations.Dispose();
        VoxelPerformance.Stop();
        ownsCapture = false;
    }

    [ContextMenu("Report Performance Checks")]
    public void Report()
    {
        if (count == 0)
        {
            Debug.LogWarning("No performance samples captured yet.", this);
            return;
        }

        int framesOver = 0, allocationOver = 0, lightingOver = 0, pathOver = 0, missingAllocations = 0;
        for (int i = 0; i < count; i++)
        {
            Sample sample = samples[i];
            scratch[i] = sample.frameMs;
            int violations = CheckBudgets(sample.frameMs, sample.allocations,
                sample.costs[(int)VoxelCost.LightingSolver] + sample.costs[(int)VoxelCost.LightingVertices],
                Math.Max(sample.maxima[(int)VoxelCost.Walking], sample.maxima[(int)VoxelCost.Construction]),
                frameBudgetMs, allocationBudgetBytes, lightingBudgetMs, synchronousPathBudgetMs);
            if ((violations & 1) != 0) framesOver++;
            if ((violations & 2) != 0) allocationOver++;
            if ((violations & 4) != 0) lightingOver++;
            if ((violations & 8) != 0) pathOver++;
            if (sample.allocations < 0) missingAllocations++;
        }

        Array.Sort(scratch, 0, count);
        string report = string.Format(CultureInfo.InvariantCulture,
            "Voxel performance ({0} frames, {1}): frame p50/p95/p99 {2:F2}/{3:F2}/{4:F2} ms. " +
            "Budget violations: frame={5}, GC allocation={6}, lighting={7}, synchronous path={8}. " +
            "Missing allocation samples={9}. Elapsed frames include render waits/editor work; nested costs must not be summed.",
            count, Application.isEditor ? "Editor" : "Player",
            Percentile(scratch, count, 0.5), Percentile(scratch, count, 0.95),
            Percentile(scratch, count, 0.99), framesOver, allocationOver, lightingOver, pathOver, missingAllocations);
        if (framesOver + allocationOver + lightingOver + pathOver > 0) Debug.LogWarning(report, this);
        else Debug.Log(report, this);
    }

    [ContextMenu("Export Performance CSV")]
    public void Export()
    {
        if (count == 0)
        {
            Debug.LogWarning("No performance samples captured yet.", this);
            return;
        }

        string path = Path.Combine(Application.persistentDataPath,
            "voxel-performance-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + ".csv");
        using (var writer = new StreamWriter(path)) WriteCsv(writer);
        Debug.Log("Performance CSV exported to " + path, this);
    }

    private void WriteCsv(TextWriter writer)
    {
        writer.WriteLine("# Unity=" + Application.unityVersion + "; editor=" + Application.isEditor +
                         "; chunkSize=" + (world != null ? world.ChunkSize : -1) +
                         "; missing=-1; queue sizes sampled at next frame start; timings are inclusive");
        writer.Write(
            "frame,elapsedFrameMs,mainThreadMs,gcBytes,generationQueue,meshQueue,lightingQueue,lightingPendingFrames");
        for (int i = 0; i < (int)VoxelWork.Count; i++) writer.Write("," + (VoxelWork)i);
        for (int i = 0; i < (int)VoxelCost.Count; i++)
            writer.Write("," + (VoxelCost)i + "Ms," + (VoxelCost)i + "MaxMs");
        writer.WriteLine();
        int first = count == samples.Length ? next : 0;
        for (int i = 0; i < count; i++)
        {
            Sample sample = samples[(first + i) % samples.Length];
            writer.Write(string.Format(CultureInfo.InvariantCulture, "{0},{1:F4},{2:F4},{3},{4},{5},{6},{7}",
                sample.frame, sample.frameMs, sample.mainThreadMs, sample.allocations,
                sample.generationQueue, sample.meshQueue, sample.lightingQueue, sample.lightingPendingFrames));
            foreach (long value in sample.work) writer.Write("," + value.ToString(CultureInfo.InvariantCulture));
            for (int c = 0; c < sample.costs.Length; c++)
                writer.Write(string.Format(CultureInfo.InvariantCulture, ",{0:F4},{1:F4}",
                    sample.costs[c], sample.maxima[c]));
            writer.WriteLine();
        }
    }

#else
    private void OnEnable()
    {
        Debug.LogWarning("Voxel performance capture requires an Editor or Development Build.", this);
        enabled = false;
    }
#endif

    internal static double Percentile(double[] sorted, int count, double fraction)
    {
        if (count <= 0 || count > sorted.Length) throw new ArgumentOutOfRangeException(nameof(count));
        if (double.IsNaN(fraction) || fraction < 0 || fraction > 1)
            throw new ArgumentOutOfRangeException(nameof(fraction));
        double index = (count - 1) * fraction;
        int lower = (int)index;
        int upper = Math.Min(lower + 1, count - 1);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }

    internal static int CheckBudgets(double frameMs, long allocations, double lightingMs, double pathMs,
        double frameBudget, long allocationBudget, double lightingBudget, double pathBudget)
    {
        return (frameMs > frameBudget ? 1 : 0) | (allocations > allocationBudget ? 2 : 0) |
               (lightingMs > lightingBudget ? 4 : 0) | (pathMs > pathBudget ? 8 : 0);
    }
}