using MiniCLR.Runtime;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

/// <summary>运行时对象模型与标记压缩垃圾回收测试。</summary>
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
    public void ConcurrentMarkRevisitsMutationsAndNewRootsBeforeCompacting()
    {
        var memory = new ManagedMemory(64);
        var collector = new MarkSweepCollector(memory);
        var type = memory.Layouts.Add(new TypeLayout { Name = "Node", DataSlots = 1, ReferenceSlots = [0] });
        var dead = memory.NewString("hole");
        var owner = memory.NewObject(type, 1);
        var previous = memory.NewString("previous edge");
        memory.Heap.SetSlot(owner, HeapLayout.HeaderSlots, previous.Index);
        var roots = new TestRoots();
        roots.Handles.Add(owner.Index);

        collector.StartConcurrentMark(roots);
        var other = memory.NewObject(type, 1);
        var attached = memory.NewString("new edge");
        memory.Heap.SetSlot(owner, HeapLayout.HeaderSlots, other.Index);
        memory.Heap.SetSlot(other, HeapLayout.HeaderSlots, attached.Index);
        var newRoot = memory.NewString("new root");
        roots.Handles.Add(newRoot.Index);

        Assert.That(collector.TryCompleteConcurrentMark(roots, wait: true), Is.True);
        Assert.That(collector.ConcurrentCollections, Is.EqualTo(1));
        Assert.That(memory.Heap.IsAlive(dead), Is.False);
        Assert.That(memory.Heap.GetSlot(owner, HeapLayout.HeaderSlots), Is.EqualTo(other.Index));
        Assert.That(memory.Heap.GetSlot(other, HeapLayout.HeaderSlots), Is.EqualTo(attached.Index));
        Assert.That(memory.GetString(attached), Is.EqualTo("new edge"));
        Assert.That(memory.GetString(newRoot), Is.EqualTo("new root"));
        Assert.That(memory.Heap.IsAlive(previous), Is.True);
        Assert.That(collector.Collect(roots), Is.EqualTo(1));
        Assert.That(memory.Heap.IsAlive(previous), Is.False);
    }

    [Test]
    public void AutomaticConcurrentCollectionsPreserveRapidlyUpdatedReferenceArrays()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            string[] current = new string[8];
            for (int i = 0; i < 1000; i++) {
                current[i % current.Length] = $"entry-{i}";
                int[] discarded = new int[32];
            }
            print(current[0], ",", current[7]);
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            GcThresholdSlots = 256, ConcurrentGcMinSlots = 1, Output = output,
        });
        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.ConcurrentCollections, Is.GreaterThan(1));
        Assert.That(output.ToString(), Is.EqualTo("entry-992,entry-999"));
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
        var type = memory.Layouts.Add(new TypeLayout { Name = "Node", DataSlots = 1, ReferenceSlots = [0] });
        var child = memory.NewObject(type, dataSlots: 1);
        var root = memory.NewObject(type, dataSlots: 1);
        memory.Heap.SetSlot(root, HeapLayout.HeaderSlots, child.Index);
        memory.Heap.SetSlot(child, HeapLayout.HeaderSlots, root.Index);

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
    public void ReclaimsStringTableEntriesAndPreservesLiveExceptionMessages()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var error = memory.NewException("keep me");
        var roots = new TestRoots();
        roots.Handles.Add(error.Index);

        var first = memory.NewString("discard this");
        var reusableIndex = memory.Heap.GetAux(first);
        for (var i = 0; i < 4; i++)
        {
            Assert.That(collector.Collect(roots), Is.EqualTo(1));
            Assert.That(memory.Heap.StringCount, Is.EqualTo(1));
            Assert.That(memory.GetExceptionMessage(error), Is.EqualTo("keep me"));

            var value = $"new string {i}";
            var next = memory.NewString(value);
            Assert.That(memory.Heap.GetAux(next), Is.EqualTo(reusableIndex));
            Assert.That(memory.GetString(next), Is.EqualTo(value));
        }
    }

    [Test]
    public void PrimitiveArrayValuesDoNotKeepObjectsAlive()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var type = memory.Layouts.Add(new TypeLayout
        {
            Name = "int[]",
            DataSlots = 0,
            ReferenceSlots = [],
            ArrayElementSlotCount = 1,
        });
        var array = memory.NewArray(type, length: 1, elementSlots: 1);
        var unrelated = memory.NewObject(typeIndex: -1, dataSlots: 0);
        var roots = new TestRoots();
        roots.Handles.Add(array.Index);
        memory.Heap.SetSlot(array, HeapLayout.HeaderSlots, unrelated.Index);

        Assert.That(collector.Collect(roots), Is.EqualTo(1));
        Assert.That(memory.Heap.IsAlive(unrelated), Is.False);
        Assert.That(memory.Heap.GetSlot(array, HeapLayout.HeaderSlots), Is.EqualTo(unrelated.Index));
    }

    [Test]
    public void UnknownArrayLayoutsStillTracePotentialReferences()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var child = memory.NewString("legacy element");
        var array = memory.NewArray(arrayTypeIndex: -1, length: 1, elementSlots: 1);
        var roots = new TestRoots();
        roots.Handles.Add(array.Index);
        memory.Heap.SetSlot(array, HeapLayout.HeaderSlots, child.Index);

        Assert.That(collector.Collect(roots), Is.Zero);
        Assert.That(memory.GetString(child), Is.EqualTo("legacy element"));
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
    /// 回归：高频分配 + 多轮回收 + 两段循环时，长期存活数组曾被误回收
    /// （RemoveAt 后 _startToIndex 序号失效，ClearObject 误清存活对象）。
    /// </summary>
    [Test]
    public void LongLivedArraySurvivesManyCollectionsWithLowThreshold()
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
        Assert.That(result.CollectionCount, Is.GreaterThanOrEqualTo(5), "此用例应触发多轮回收");
    }

    /// <summary>
    /// 数组对象头记录数组类型索引，GC 据此精确扫描引用元素；
    /// 多轮回收后引用数组里的对象仍可达。
    /// </summary>
    [Test]
    public void ReferenceArrayElementsSurviveManyCollections()
    {
        var output = new StringWriter();
        var result = RunWithGcThreshold("""
            class Box { int v; Box(int x) { v = x; } }
            Box[] keep = new Box[4];
            keep[0] = new Box(11);
            keep[1] = new Box(22);
            int i = 0;
            while (i < 500) { int[] junk = new int[16]; i++; }
            print(keep[0].v + keep[1].v);
            """, gcThreshold: 128, output);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("33"));
        Assert.That(result.CollectionCount, Is.GreaterThan(3));
    }

    /// <summary>
    /// 回归：删除中间对象后，存活对象的内容不得在后续回收中被误清。
    /// </summary>
    [Test]
    public void SurvivingObjectContentIntactAfterIndexCompaction()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var first = memory.NewObject(typeIndex: 0, dataSlots: 9);
        var keep = memory.NewObject(typeIndex: 0, dataSlots: 1);
        var sentinel = memory.NewObject(typeIndex: 0, dataSlots: 2);
        memory.Heap.SetSlot(keep, HeapLayout.HeaderSlots, 9999);
        memory.Heap.SetSlot(sentinel, HeapLayout.HeaderSlots + 1, 8888);

        var roots = new TestRoots();
        roots.Handles.Add(keep.Index);
        roots.Handles.Add(sentinel.Index);

        Assert.That(collector.Collect(roots), Is.EqualTo(1));
        Assert.That(memory.Heap.IsAlive(first), Is.False);
        Assert.That(memory.Heap.GetObjectSize(keep), Is.EqualTo(HeapLayout.HeaderSlots + 1));
        Assert.That(memory.Heap.GetObjectSize(sentinel), Is.EqualTo(HeapLayout.HeaderSlots + 2));

        roots.Handles.Remove(keep.Index);
        for (var i = 0; i < 4; i++)
        {
            var tail = memory.NewObject(typeIndex: 0, dataSlots: 1);
            collector.Collect(roots);
            Assert.That(memory.Heap.IsAlive(tail), Is.False);
            Assert.That(memory.Heap.GetSlot(sentinel, HeapLayout.HeaderSlots + 1), Is.EqualTo(8888));
            Assert.That(memory.Heap.HeapSize, Is.EqualTo(1 + HeapLayout.HeaderSlots + 2));
        }
    }

    [Test]
    public void CompactsInteriorHolesAndRetainsHandlesAndObjectData()
    {
        var memory = new ManagedMemory(initialSlots: 64);
        var heap = memory.Heap;
        var type = memory.Layouts.Add(new TypeLayout { Name = "Node", DataSlots = 2, ReferenceSlots = [0] });
        var collector = new MarkSweepCollector(memory);
        var head = memory.NewObject(type, dataSlots: 2);
        var unrelated = memory.NewArray(arrayTypeIndex: -1, length: 4096, elementSlots: 2);
        var tail = memory.NewObject(type, dataSlots: 2);
        var text = memory.NewString("still alive");
        heap.SetSlot(head, HeapLayout.HeaderSlots, tail.Index);
        heap.SetSlot(tail, HeapLayout.HeaderSlots, text.Index);
        heap.SetSlot(tail, HeapLayout.HeaderSlots + 1, 321);
        var roots = new TestRoots();
        roots.Handles.Add(head.Index);

        Assert.That(heap.CapacitySlots, Is.GreaterThanOrEqualTo(8192));
        Assert.That(collector.Collect(roots), Is.EqualTo(1));
        Assert.That(heap.IsAlive(unrelated), Is.False);
        Assert.That(heap.HeapSize, Is.EqualTo(1 + 3 * HeapLayout.HeaderSlots + 4));
        Assert.That(heap.CapacitySlots, Is.EqualTo(65));
        Assert.That(heap.ReadSlot(1 + HeapLayout.HeaderSlots + 2), Is.EqualTo(type));
        Assert.That(heap.GetSlot(head, HeapLayout.HeaderSlots), Is.EqualTo(tail.Index));
        Assert.That(heap.GetSlot(tail, HeapLayout.HeaderSlots + 1), Is.EqualTo(321));
        Assert.That(memory.GetString(text), Is.EqualTo("still alive"));

        var fresh = memory.NewObject(type, dataSlots: 2);
        Assert.That(heap.GetSlot(fresh, HeapLayout.HeaderSlots), Is.Zero);
        Assert.That(heap.GetSlot(fresh, HeapLayout.HeaderSlots + 1), Is.Zero);
        Assert.That(collector.Collect(roots), Is.EqualTo(1));
        Assert.That(heap.EnumerateObjects().Select(o => o.Reference), Is.EqualTo(new[] { head, tail, text }));
    }

    [Test]
    public void CompactionHandlesOverlappingMovesAndZeroesTheFreedTail()
    {
        var memory = new ManagedMemory(initialSlots: 64);
        var heap = memory.Heap;
        heap.Allocate(17, 0, 0);
        var values = memory.NewArray(arrayTypeIndex: -1, length: 10, elementSlots: 1);
        var expected = Enumerable.Range(100, 10).ToArray();
        for (var i = 0; i < expected.Length; i++)
        {
            heap.SetSlot(values, HeapLayout.HeaderSlots + i, expected[i]);
        }

        var roots = new TestRoots();
        roots.Handles.Add(values.Index);
        Assert.That(new MarkSweepCollector(memory).Collect(roots), Is.EqualTo(1));
        Assert.That(heap.HeapSize, Is.EqualTo(1 + HeapLayout.HeaderSlots + 10));
        Assert.That(heap.GetArrayLength(values), Is.EqualTo(10));
        Assert.That(Enumerable.Range(0, 10).Select(i => heap.GetSlot(values, HeapLayout.HeaderSlots + i)), Is.EqualTo(expected));
        Assert.That(Enumerable.Range(heap.HeapSize, HeapLayout.HeaderSlots).Select(heap.ReadSlot), Is.All.Zero);
    }

    [Test]
    public void RepeatedInteriorGarbageDoesNotIncreaseTheHeapHighWaterMark()
    {
        var memory = new ManagedMemory(initialSlots: 64);
        var heap = memory.Heap;
        var collector = new MarkSweepCollector(memory);
        var roots = new TestRoots();
        var live = memory.NewObject(typeIndex: 0, dataSlots: 1);
        roots.Handles.Add(live.Index);

        for (var i = 0; i < 100; i++)
        {
            memory.NewArray(arrayTypeIndex: -1, length: 1000, elementSlots: 1);
            var next = memory.NewObject(typeIndex: 0, dataSlots: 1);
            heap.SetSlot(next, HeapLayout.HeaderSlots, -i);
            roots.Handles.Remove(live.Index);
            roots.Handles.Add(next.Index);
            live = next;

            Assert.That(collector.Collect(roots), Is.EqualTo(2));
            Assert.That(heap.HeapSize, Is.EqualTo(1 + HeapLayout.HeaderSlots + 1));
            Assert.That(heap.LiveObjectCount, Is.EqualTo(1));
            Assert.That(heap.GetSlot(live, HeapLayout.HeaderSlots), Is.EqualTo(-i));
        }
    }

    [Test]
    public void ClearObjectAndRemoveDeadObjectsCompactWithoutDroppingOtherObjects()
    {
        var memory = new ManagedMemory(initialSlots: 64);
        var heap = memory.Heap;
        var discarded = memory.NewString("discarded");
        var reusedStringIndex = heap.GetAux(discarded);
        var survivor = memory.NewString("survivor");

        heap.ClearObject(discarded);
        heap.ClearObject(discarded);
        Assert.That(heap.GetTypeIndex(discarded), Is.EqualTo(HeapLayout.DeadTypeMarker));
        Assert.That(heap.StringCount, Is.EqualTo(1));
        Assert.That(heap.RemoveDeadObjects(), Is.EqualTo(1));
        Assert.That(heap.IsAlive(discarded), Is.False);
        Assert.That(heap.HasFlag(discarded, HeapLayout.FlagString), Is.False);
        Assert.That(heap.GetObjectSize(discarded), Is.Zero);
        Assert.That(heap.HeapSize, Is.EqualTo(1 + HeapLayout.HeaderSlots));
        Assert.That(memory.GetString(survivor), Is.EqualTo("survivor"));
        Assert.That(heap.GetAux(memory.NewString("replacement")), Is.EqualTo(reusedStringIndex));

        var roots = new TestRoots();
        roots.Handles.Add(survivor.Index);
        Assert.That(new MarkSweepCollector(memory).Collect(roots), Is.EqualTo(1));
        Assert.That(memory.GetString(survivor), Is.EqualTo("survivor"));
    }

    [Test]
    public void ClearingDeadObjectsDoesNotCorruptUnrelatedLiveObjects()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var a = memory.NewObject(0, 1);
        memory.NewObject(0, 1);
        memory.NewObject(0, 1);
        var d = memory.NewObject(0, 1);
        var e = memory.NewObject(0, 1);
        memory.Heap.SetSlot(d, HeapLayout.HeaderSlots, 42);

        var roots = new TestRoots();
        roots.Handles.UnionWith(new[] { a.Index, d.Index, e.Index });
        collector.Collect(roots);

        var f = memory.NewObject(0, 1);
        memory.Heap.SetSlot(f, HeapLayout.HeaderSlots, 1234);
        roots.Handles.Remove(d.Index);
        roots.Handles.Add(f.Index);
        collector.Collect(roots);

        Assert.That(memory.Heap.GetSlot(f, HeapLayout.HeaderSlots), Is.EqualTo(1234));
        Assert.That(IsLive(memory, f), Is.True);
        Assert.That(IsLive(memory, d), Is.False);
    }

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
        Assert.That(boxesType.ElementTypeIndex, Is.EqualTo(boxIndex));
        Assert.That(boxesType.ElementsAreReferences, Is.True);
        Assert.That(namesType.ElementsAreReferences, Is.True);
        Assert.That(numbersType.ElementsAreReferences, Is.False);
    }

    [Test]
    public void StructArrayReferenceOffsetsPreserveOnlyReferencedFields()
    {
        var memory = new ManagedMemory();
        var collector = new MarkSweepCollector(memory);
        var type = memory.Layouts.Add(new TypeLayout
        {
            Name = "Pair[]",
            DataSlots = 0,
            ReferenceSlots = [],
            ArrayElementSlotCount = 3,
            ArrayElementReferenceSlots = [1, 2],
        });
        var array = memory.NewArray(type, 2, 3);
        var falseRoot = memory.NewObject(-1, 0);
        var first = memory.NewObject(-1, 0);
        var second = memory.NewObject(-1, 0);
        var third = memory.NewObject(-1, 0);
        memory.Heap.SetSlot(array, HeapLayout.HeaderSlots, falseRoot.Index);
        memory.Heap.SetSlot(array, HeapLayout.HeaderSlots + 1, first.Index);
        memory.Heap.SetSlot(array, HeapLayout.HeaderSlots + 2, second.Index);
        memory.Heap.SetSlot(array, HeapLayout.HeaderSlots + 4, third.Index);
        var roots = new TestRoots();
        roots.Handles.Add(array.Index);

        Assert.That(collector.Collect(roots), Is.EqualTo(1));
        Assert.That(memory.Heap.IsAlive(falseRoot), Is.False);
        Assert.That(memory.Heap.IsAlive(first), Is.True);
        Assert.That(memory.Heap.IsAlive(second), Is.True);
        Assert.That(memory.Heap.IsAlive(third), Is.True);
    }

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
        Assert.That(result.CollectionCount, Is.GreaterThan(0));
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
