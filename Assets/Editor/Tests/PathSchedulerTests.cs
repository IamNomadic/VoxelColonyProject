using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

public class PathSchedulerTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type Search = typeof(VoxelPathHelper).GetNestedType("PathSearch", BindingFlags.NonPublic);

    [Test]
    public void ConstructionSupportsShareParentsAndRemainExactSets()
    {
        Type type = typeof(VoxelPathHelper).GetNestedType("ConstructionSupports", BindingFlags.NonPublic);
        object empty = type.GetField("Empty", Static).GetValue(null);
        MethodInfo add = type.GetMethod("Add", Instance);
        object left = add.Invoke(empty, new object[] { Vector3Int.left });
        object right = add.Invoke(empty, new object[] { Vector3Int.right });
        object both = add.Invoke(left, new object[] { Vector3Int.right });
        object reversed = add.Invoke(right, new object[] { Vector3Int.left });
        Assert.That(type.GetProperty("Count", Instance).GetValue(empty), Is.EqualTo(0));
        Assert.That(type.GetProperty("Count", Instance).GetValue(left), Is.EqualTo(1));
        Assert.That(type.GetProperty("Count", Instance).GetValue(both), Is.EqualTo(2));
        Assert.That(add.Invoke(both, new object[] { Vector3Int.left }), Is.SameAs(both));
        Assert.That(type.GetMethod("SetEquals", Instance).Invoke(both, new[] { reversed }), Is.True);
        Assert.That(type.GetMethod("SetEquals", Instance).Invoke(left, new[] { right }), Is.False);
        Assert.That(type.GetField("parent", Instance).GetValue(both), Is.SameAs(left));
    }

    private sealed class Probe : IEnumerator, IDisposable
    {
        public int advances;
        public bool disposed;
        public bool slow;
        public object Current => null;
        public bool MoveNext()
        {
            advances++;
            if (slow) System.Threading.Thread.Sleep(5);
            return true;
        }
        public void Reset() => throw new NotSupportedException();
        public void Dispose() => disposed = true;
    }

    private static object Request(Probe probe)
    {
        var request = Activator.CreateInstance(Search, Instance, null, new object[] { null, Vector3Int.zero,
            (Predicate<Vector3Int>)(_ => false), (Func<Vector3Int, int>)(_ => 0), 5000, null }, null);
        (Search.GetField("routine", Instance).GetValue(request) as IDisposable)?.Dispose();
        Search.GetField("routine", Instance).SetValue(request, probe);
        return request;
    }

    private static bool Step(object request) => (bool)Search.GetMethod("Step", Instance).Invoke(request, null);
    private static void ResetTime()
    {
        typeof(VoxelPathHelper).GetField("incrementalMilliseconds", Static).SetValue(null, 0d);
        var budget = typeof(VoxelPathHelper).Assembly.GetType("WorldBackgroundBudget");
        budget.GetField("frame", Static).SetValue(null, Time.frameCount);
        budget.GetField("spent", Static).SetValue(null, 0d);
    }

    private static void ResetScheduler()
    {
        var queue = (IEnumerable)typeof(VoxelPathHelper).GetField("incrementalQueue", Static).GetValue(null);
        var requests = new System.Collections.Generic.List<IDisposable>();
        foreach (object weak in queue)
        {
            object[] target = { null };
            if ((bool)weak.GetType().GetMethod("TryGetTarget").Invoke(weak, target))
                requests.Add((IDisposable)target[0]);
        }
        foreach (var request in requests) request.Dispose();
        typeof(VoxelPathHelper).GetField("incrementalFrame", Static).SetValue(null, Time.frameCount);
        typeof(VoxelPathHelper).GetField("incrementalNodes", Static).SetValue(null, 0);
        ResetTime();
    }

    [UnityTest]
    public IEnumerator RequestsRotateRespectBudgetsAndDisposeQueuedWork()
    {
        yield return new EnterPlayMode();
        ResetScheduler();
        var first = new Probe();
        var second = new Probe();
        object a = Request(first), b = Request(second);
        try
        {
            ResetTime();
            Step(a);
            Assert.That(first.advances, Is.GreaterThan(0).And.LessThanOrEqualTo(32));
            object node = Search.GetField("queueNode", Instance).GetValue(a);
            ResetTime();
            Step(b);
            Assert.That(second.advances, Is.Zero);
            ResetTime();
            Step(a);
            Assert.That(Search.GetField("queueNode", Instance).GetValue(a), Is.SameAs(node));
            ResetTime();
            Step(b);
            Assert.That(second.advances, Is.GreaterThan(0));

            int before = first.advances;
            typeof(VoxelPathHelper).GetField("incrementalNodes", Static).SetValue(null, 128);
            ResetTime();
            Step(a);
            Assert.That(first.advances, Is.EqualTo(before));
            typeof(VoxelPathHelper).GetField("incrementalNodes", Static).SetValue(null, 0);
            typeof(VoxelPathHelper).GetField("incrementalMilliseconds", Static).SetValue(null, 1d);
            Step(a);
            Assert.That(first.advances, Is.EqualTo(before));
            ((IDisposable)a).Dispose();
            ((IDisposable)b).Dispose();
            Assert.That(first.disposed && second.disposed, Is.True);
            Assert.That(Search.GetField("queueNode", Instance).GetValue(a), Is.Null);
            Assert.That(Search.GetField("queueNode", Instance).GetValue(b), Is.Null);
        }
        finally
        {
            ((IDisposable)a).Dispose();
            ((IDisposable)b).Dispose();
        }
        yield return null;
        ResetScheduler();
        var slow = new Probe { slow = true };
        object c = Request(slow);
        try
        {
            ResetTime();
            Step(c);
            Assert.That(slow.advances, Is.EqualTo(1));
            Step(c);
            Assert.That(slow.advances, Is.EqualTo(1));
            var budget = typeof(VoxelPathHelper).Assembly.GetType("WorldBackgroundBudget");
            Assert.That((double)budget.GetField("spent", Static).GetValue(null), Is.GreaterThan(0d));
        }
        finally { ((IDisposable)c).Dispose(); }
        yield return new ExitPlayMode();
    }
}
