using MiniCLR.Runtime;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

/// <summary>阶段 7：运行时对象模型与 Mark-Sweep 垃圾回收测试。</summary>
[TestFixture]
public class GarbageCollectorTests
{
    /// <summary>测试用根集合：把句柄视为根。</summary>
    private sealed class TestRoots : IGcRoots
    {
        public HashSet<int> Handles { get; } = new();

        public IEnumerable<int> EnumerateRoots() => Handles;
    }

    [Test]
    public void HeapCollectsUnreachableObjects()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        memory.NewObject(typeIndex: 0, dataSlots: 2);
        memory.NewObject(typeIndex: 0, dataSlots: 2);
        var before = memory.Heap.LiveObjectCount;

        var collected = collector.Collect(new TestRoots());

        Assert.That(before, Is.GreaterThanOrEqualTo(2));
        Assert.That(collected, Is.GreaterThanOrEqualTo(2));
        Assert.That(memory.Heap.LiveObjectCount, Is.LessThan(before));
    }

    [Test]
    public void LiveObjectsSurviveCollection()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var live = memory.NewObject(typeIndex: 0, dataSlots: 1);
        var dead = memory.NewObject(typeIndex: 0, dataSlots: 1);
        memory.Heap.SetSlot(live, HeapLayout.HeaderSlots, 1234);

        var roots = new TestRoots();
        roots.Handles.Add(live.Index);
        var collected = collector.Collect(roots);

        Assert.That(collected, Is.EqualTo(1));
        Assert.That(memory.Heap.GetSlot(live, HeapLayout.HeaderSlots), Is.EqualTo(1234), "存活对象内容不得被破坏");
        Assert.That(IsLive(memory, dead), Is.False, "不可达对象应被回收");
    }

    [Test]
    public void ReachesObjectsThroughReferenceFields()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var child = memory.NewObject(typeIndex: 0, dataSlots: 1);
        var root = memory.NewObject(typeIndex: 0, dataSlots: 1);
        memory.Heap.SetSlot(root, HeapLayout.HeaderSlots, child.Index);

        var roots = new TestRoots();
        roots.Handles.Add(root.Index);
        var collected = collector.Collect(roots);

        Assert.That(collected, Is.EqualTo(0), "根对象引用的子对象也必须存活");
        Assert.That(IsLive(memory, child), Is.True);
    }

    [Test]
    public void StringsAreTracedAndSurviveWhileReferenced()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var text = memory.NewString("hello");

        var roots = new TestRoots();
        roots.Handles.Add(text.Index);
        collector.Collect(roots);

        Assert.That(memory.Heap.GetString(text), Is.EqualTo("hello"));
    }

    [Test]
    public void SurvivesSeveralConsecutiveCollections()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var live = memory.NewObject(typeIndex: 0, dataSlots: 1);

        var roots = new TestRoots();
        roots.Handles.Add(live.Index);
        for (var i = 0; i < 5; i++)
        {
            memory.NewObject(typeIndex: 0, dataSlots: 1);
            collector.Collect(roots);
            Assert.That(IsLive(memory, live), Is.True, "第 " + i + " 轮回收后存活对象不应被释放");
        }
    }

    [Test]
    public void VmCollectsGarbageDuringExecution()
    {
        var output = new StringWriter();
        var result = RunWithGcThreshold("""
            int i = 0;
            while (i < 200)
            {
                int[] a = new int[4];
                a[0] = i;
                i++;
            }
            print(i);
            """, gcThreshold: 256, output);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("200"));
        Assert.That(result.CollectionCount, Is.GreaterThan(0), "低高水位时应触发自动回收");
    }

    [Test]
    public void LiveArraysSurviveAutomaticCollection()
    {
        var output = new StringWriter();
        var result = RunWithGcThreshold("""
            int[] keep = new int[3];
            keep[0] = 11;
            keep[1] = 22;
            int i = 0;
            while (i < 300)
            {
                int[] garbage = new int[4];
                i++;
            }
            print(keep[0] + keep[1]);
            """, gcThreshold: 128, output);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("33"));
        Assert.That(result.CollectionCount, Is.GreaterThan(0));
    }

    [Test]
    public void LiveObjectsReferencedByLocalsSurviveCollection()
    {
        var output = new StringWriter();
        var result = RunWithGcThreshold("""
            class Box { public int v; Box(int x) { v = x; } }
            Box keep = new Box(42);
            int i = 0;
            while (i < 300) { Box temp = new Box(i); i++; }
            print(keep.v);
            """, gcThreshold: 96, output);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("42"));
    }

    private static bool IsLive(ManagedMemory memory, ObjectRef reference) =>
        memory.Heap.EnumerateObjects().Any(o => o.Reference.Index == reference.Index);

    private static ExecutionResult RunWithGcThreshold(string source, int gcThreshold, StringWriter output)
    {
        var program = TestHost.Compile(source);
        var image = ImageBuilder.Build(program);
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = output,
            GcThresholdSlots = gcThreshold,
            MaxInstructions = 10_000_000,
        });

        return vm.Run();
    }
}
