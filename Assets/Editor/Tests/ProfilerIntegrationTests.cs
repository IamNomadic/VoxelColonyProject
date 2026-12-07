using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class ProfilerIntegrationTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static Type Metrics => typeof(VoxelWorld).Assembly.GetType("VoxelPerformance");
    private static Type Work => typeof(VoxelWorld).Assembly.GetType("VoxelWork");
    private static Type Cost => typeof(VoxelWorld).Assembly.GetType("VoxelCost");
    private bool ownsMetrics;

    [SetUp]
    public void StartMetrics()
    {
        Assume.That((bool)Metrics.GetProperty("Enabled", Static).GetValue(null), Is.False,
            "Do not interrupt an active gameplay performance capture.");
        Metrics.GetMethod("Start", Static).Invoke(null, null);
        ownsMetrics = true;
    }

    [TearDown]
    public void StopMetrics()
    {
        if (ownsMetrics) Metrics.GetMethod("Stop", Static).Invoke(null, null);
        ownsMetrics = false;
    }

    [TestCase(0, 1)]
    [TestCase(0.5, 3)]
    [TestCase(0.95, 4.8)]
    [TestCase(0.99, 4.96)]
    [TestCase(1, 5)]
    public void PercentilesUseInterpolatedRanks(double fraction, double expected)
    {
        object value = typeof(VoxelPerformanceCapture).GetMethod("Percentile", Static)
            .Invoke(null, new object[] { new double[] { 1, 2, 3, 4, 5 }, 5, fraction });
        Assert.That((double)value, Is.EqualTo(expected).Within(0.000001));
    }

    [TestCase(16, 100, 1, 2, 0)]
    [TestCase(17, 101, 1.1, 2.1, 15)]
    [TestCase(17, -1, 0, 0, 1)]
    public void ChecksUseExactThresholdsAndMissingAllocationDoesNotCreateViolation(
        double frame, long allocation, double lighting, double path, int expected)
    {
        object value = typeof(VoxelPerformanceCapture).GetMethod("CheckBudgets", Static)
            .Invoke(null, new object[] { frame, allocation, lighting, path, 16d, 100L, 1d, 2d });
        Assert.That((int)value, Is.EqualTo(expected));
    }

    [Test]
    public void WorkCountsAccumulateAndFrameDrainResetsThem()
    {
        object kind = Enum.Parse(Work, "LocalNodes");
        Metrics.GetMethod("Count", Static).Invoke(null, new[] { kind, (object)12L });
        Metrics.GetMethod("Count", Static).Invoke(null, new[] { kind, (object)7L });
        var work = new long[(int)Enum.Parse(Work, "Count")];
        var costs = new double[(int)Enum.Parse(Cost, "Count")];
        var maxima = new double[costs.Length];
        var take = (Action<long[], double[], double[]>)Metrics.GetMethod("Take", Static)
            .CreateDelegate(typeof(Action<long[], double[], double[]>));
        take(work, costs, maxima);
        Assert.That(work[(int)kind], Is.EqualTo(19));
        take(work, costs, maxima);
        Assert.That(work, Is.All.Zero);
        Assert.That(costs, Is.All.Zero);
        Assert.That(maxima, Is.All.Zero);
    }

    [Test]
    public void DisabledScopesDoNotRecordAndDuplicateCapturesAreRejected()
    {
        var error =
            Assert.Throws<TargetInvocationException>(() => Metrics.GetMethod("Start", Static).Invoke(null, null));
        Assert.That(error.InnerException, Is.TypeOf<InvalidOperationException>());
        Metrics.GetMethod("Stop", Static).Invoke(null, null);
        object scope = Metrics.GetMethod("Measure", Static).Invoke(null, new[] { Enum.Parse(Cost, "Walking") });
        ((IDisposable)scope).Dispose();
        var costs = (double[])Metrics.GetField("costs", Static).GetValue(null);
        Assert.That(costs, Is.All.Zero);
    }

    [Test]
    public void WarmedFrameDrainDoesNotAllocateManagedMemory()
    {
        var work = new long[(int)Enum.Parse(Work, "Count")];
        var costs = new double[(int)Enum.Parse(Cost, "Count")];
        var maxima = new double[costs.Length];
        var take = (Action<long[], double[], double[]>)Metrics.GetMethod("Take", Static)
            .CreateDelegate(typeof(Action<long[], double[], double[]>));
        for (int i = 0; i < 10; i++) take(work, costs, maxima);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) take(work, costs, maxima);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
    }

    [Test]
    public void CsvPreservesWrappedChronologyColumnShapeAndInvariantNumbers()
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var root = new GameObject("Capture CSV test");
        root.SetActive(false);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            var capture = root.AddComponent<VoxelPerformanceCapture>();
            Type sampleType = typeof(VoxelPerformanceCapture).GetNestedType("Sample", BindingFlags.NonPublic);
            Array samples = Array.CreateInstance(sampleType, 3);
            for (int i = 0; i < 3; i++)
            {
                object sample = Activator.CreateInstance(sampleType, true);
                sampleType.GetField("frame", instance).SetValue(sample, i);
                sampleType.GetField("frameMs", instance).SetValue(sample, 12.5);
                sampleType.GetField("allocations", instance).SetValue(sample, -1L);
                samples.SetValue(sample, i);
            }

            typeof(VoxelPerformanceCapture).GetField("samples", instance).SetValue(capture, samples);
            typeof(VoxelPerformanceCapture).GetField("count", instance).SetValue(capture, 3);
            typeof(VoxelPerformanceCapture).GetField("next", instance).SetValue(capture, 2);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            using var writer = new StringWriter();
            typeof(VoxelPerformanceCapture).GetMethod("WriteCsv", instance).Invoke(capture, new object[] { writer });
            string[] lines = writer.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            Assert.That(lines.Length, Is.EqualTo(5));
            int columns = 8 + (int)Enum.Parse(Work, "Count") + 2 * (int)Enum.Parse(Cost, "Count");
            Assert.That(lines[1].Split(',').Length, Is.EqualTo(columns));
            Assert.That(lines[2], Does.StartWith("2,12.5000,"));
            Assert.That(lines[3], Does.StartWith("0,12.5000,"));
            Assert.That(lines[4], Does.StartWith("1,12.5000,"));
            for (int i = 2; i < lines.Length; i++)
            {
                string[] values = lines[i].Split(',');
                Assert.That(values.Length, Is.EqualTo(columns));
                Assert.That(values[3], Is.EqualTo("-1"));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            UnityEngine.Object.DestroyImmediate(root);
        }
    }
}