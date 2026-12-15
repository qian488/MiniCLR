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

    /// <summary>
    /// 回归：回收会从对象列表中间删除元素，若用「列表下标」记录对象位置，
    /// 后续元素的登记下标就会失效，清除阶段会按旧下标抹掉另一个存活对象。
    /// </summary>
    [Test]
    public void ClearingDeadObjectsDoesNotCorruptUnrelatedLiveObjects()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var a = memory.NewObject(0, 1);
        var b = memory.NewObject(0, 1);
        var c = memory.NewObject(0, 1);
        var d = memory.NewObject(0, 1);
        var e = memory.NewObject(0, 1);
        memory.Heap.SetSlot(d, HeapLayout.HeaderSlots, 42);

        var first = new TestRoots();
        first.Handles.Add(a.Index);
        first.Handles.Add(d.Index);
        first.Handles.Add(e.Index);
        collector.Collect(first); // b、c 被回收，d、e 的旧登记下标开始失效

        var f = memory.NewObject(0, 1);
        memory.Heap.SetSlot(f, HeapLayout.HeaderSlots, 1234);

        var second = new TestRoots();
        second.Handles.Add(a.Index);
        second.Handles.Add(e.Index);
        second.Handles.Add(f.Index);
        collector.Collect(second); // d 被回收：旧实现会按失效下标清零 f 的内存

        Assert.That(memory.Heap.GetSlot(f, HeapLayout.HeaderSlots), Is.EqualTo(1234), "存活对象的内容不得被其他对象的清除操作破坏");
        Assert.That(IsLive(memory, f), Is.True);
        Assert.That(IsLive(memory, d), Is.False);
    }

    /// <summary>回归：低 GC 阈值 + 两段分配循环 + 长期存活数组（known-issues.md 的复现程序）。</summary>
    [Test]
    public void LiveArraySurvivesRepeatedAutomaticCollections()
    {
        var output = new StringWriter();
        var result = RunWithGcThreshold("""
            int i = 0;
            while (i < 500) { int[] t = new int[16]; i++; }
            int[] keep = new int[4];
            keep[2] = 77;
            i = 0;
            while (i < 500) { int[] t = new int[16]; i++; }
            print(keep[2]);
            """, gcThreshold: 256, output);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("77"));
        Assert.That(result.CollectionCount, Is.GreaterThanOrEqualTo(5), "用例应覆盖多轮回收");
    }

    /// <summary>数组类型记录元素类型索引与引用标记，供 GC 精确扫描引用元素。</summary>
    [Test]
    public void ArrayTypesRecordElementTypeAndReferenceFlag()
    {
        var program = TestHost.Compile("""
            class Box { public int v; Box(int x) { v = x; } }
            Box[] boxes = new Box[1];
            string[] names = new string[1];
            int[] numbers = new int[1];
            print(boxes.Length + names.Length + numbers.Length);
            """);
        var image = ImageBuilder.Build(program);
        var boxIndex = image.Types.ToList().FindIndex(t => t.Name == "Box");
        var boxesType = image.Types.First(t => t.Name == "Box[]");
        var namesType = image.Types.First(t => t.Name == "string[]");
        var numbersType = image.Types.First(t => t.Name == "int[]");

        Assert.That(boxesType.IsArray, Is.True);
        Assert.That(boxesType.ElementTypeIndex, Is.EqualTo(boxIndex), "数组类型应记录元素类型索引");
        Assert.That(boxesType.ElementsAreReferences, Is.True);
        Assert.That(namesType.ElementsAreReferences, Is.True);
        Assert.That(numbersType.ElementsAreReferences, Is.False);
    }

    /// <summary>回归：只被数组元素引用的对象必须被 GC 视为存活（精确扫描引用元素）。</summary>
    [Test]
    public void ObjectsReferencedOnlyByArraysSurviveCollection()
    {
        var output = new StringWriter();
        var result = RunWithGcThreshold("""
            class Box { public int v; Box(int x) { v = x; } }
            Box[] boxes = new Box[2];
            boxes[0] = new Box(11);
            boxes[1] = new Box(22);
            string[] names = new string[1];
            string prefix = "n";
            names[0] = prefix + 7;
            int i = 0;
            while (i < 300) { Box[] garbage = new Box[2]; i++; }
            print(boxes[0].v + boxes[1].v);
            print(names[0]);
            """, gcThreshold: 96, output);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("33n7"));
        Assert.That(result.CollectionCount, Is.GreaterThan(0), "用例应触发自动回收");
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
