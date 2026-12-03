namespace MiniCLR.Runtime;

/// <summary>GC 的根集合提供者：求值栈、调用栈帧、静态字段区等。</summary>
public interface IGcRoots
{
    /// <summary>枚举根引用（对象句柄）。</summary>
    IEnumerable<int> EnumerateRoots();
}

/// <summary>
/// 标记-清除（Mark-Sweep）垃圾回收器。
///
/// 标记阶段：从根出发深度优先遍历所有可达对象，在对象头同步块中置位 <see cref="HeapLayout.FlagMarked"/>；
/// 清除阶段：线性扫描堆上的对象表，回收未标记对象（槽位清零），删除死对象并收缩堆顶。
///
/// 已知性能问题（与经典 Mark-Sweep 相同）：
///  - 停止世界（stop-the-world）：GC 期间虚拟机不能执行任何指令，停顿时间与堆大小成正比；
///  - 碎片化：堆中间的空洞无法复用，长寿命大对象与短寿命小对象交错分配会让堆持续增长；
///  - 标记需要暂停扫描：本实现要求在安全点调用，根集合在回收期间保持不变。
/// </summary>
public sealed class MarkSweepCollector
{
    private readonly ManagedMemory _memory;
    private readonly TypeLayoutTable _layouts;

    /// <summary>触发自动回收的堆高水位阈值（槽位）。</summary>
    public int AutoCollectionThreshold { get; set; }

    /// <summary>创建回收器。</summary>
    public MarkSweepCollector(ManagedMemory memory, int initialThresholdSlots = 1024 * 1024)
    {
        _memory = memory;
        _layouts = memory.Layouts;
        AutoCollectionThreshold = initialThresholdSlots;
    }

    /// <summary>最近一次回收的对象数。</summary>
    public int LastCollected { get; private set; }

    /// <summary>执行一次完整 GC，返回回收的对象数。</summary>
    public int Collect(IGcRoots roots)
    {
        var heap = _memory.Heap;

        // 1. 清除标记位。
        heap.ClearAllMarks();

        // 2. 标记：从根对象出发，按类型布局精确扫描引用槽。
        var pending = new Stack<int>();
        foreach (var root in roots.EnumerateRoots())
        {
            if (root > 0)
            {
                pending.Push(root);
            }
        }

        while (pending.Count > 0)
        {
            var reference = new ObjectRef(pending.Pop());
            if (!heap.IsAlive(reference) || IsMarked(heap, reference))
            {
                continue;
            }

            SetMarked(heap, reference, true);
            PushChildren(heap, reference, pending);
        }

        // 3. 清除。
        LastCollected = Sweep(heap);
        _memory.CommitSweep();
        return LastCollected;
    }

    private void PushChildren(ManagedHeap heap, ObjectRef reference, Stack<int> pending)
    {
        // 字符串没有子引用。
        if (heap.HasFlag(reference, HeapLayout.FlagString))
        {
            return;
        }

        if (heap.HasFlag(reference, HeapLayout.FlagArray))
        {
            var elementType = heap.GetTypeIndex(reference);
            if (elementType >= 0 && elementType < _layouts.Count && _layouts[elementType].ArrayElementIsReference)
            {
                var length = heap.GetArrayLength(reference);
                for (var i = 0; i < length; i++)
                {
                    var child = heap.GetSlot(reference, HeapLayout.HeaderSlots + i);
                    if (child > 0)
                    {
                        pending.Push(child);
                    }
                }
            }

            return;
        }

        // 异常对象：数据槽 [0] 是消息字符串引用。
        if (heap.HasFlag(reference, HeapLayout.FlagException))
        {
            var message = heap.GetSlot(reference, HeapLayout.HeaderSlots);
            if (message > 0)
            {
                pending.Push(message);
            }

            return;
        }

        var typeIndex = heap.GetTypeIndex(reference);
        if (typeIndex < 0 || typeIndex >= _layouts.Count)
        {
            // 未知布局（例如内置异常定义在类型表末尾时）：保守扫描对象的所有数据槽。
            var dataSlots = Math.Max(0, heap.GetObjectSize(reference) - HeapLayout.HeaderSlots);
            for (var i = 0; i < dataSlots; i++)
            {
                var child = heap.GetSlot(reference, HeapLayout.HeaderSlots + i);
                if (child > 0)
                {
                    pending.Push(child);
                }
            }

            return;
        }

        foreach (var offset in _layouts[typeIndex].ReferenceSlots)
        {
            var child = heap.GetSlot(reference, HeapLayout.HeaderSlots + offset);
            if (child > 0)
            {
                pending.Push(child);
            }
        }
    }

    private int Sweep(ManagedHeap heap)
    {
        var collected = 0;
        var dead = new List<ObjectRef>();
        foreach (var (reference, _, _, _) in heap.EnumerateObjects())
        {
            if (IsMarked(heap, reference))
            {
                SetMarked(heap, reference, false);
                continue;
            }

            dead.Add(reference);
        }

        foreach (var reference in dead)
        {
            heap.ClearObject(reference);
            collected++;
        }

        heap.RemoveDeadObjects();
        return collected;
    }

    private static bool IsMarked(ManagedHeap heap, ObjectRef reference) =>
        (heap.GetSlot(reference, HeapLayout.SyncSlot) & HeapLayout.FlagMarked) != 0;

    private static void SetMarked(ManagedHeap heap, ObjectRef reference, bool marked)
    {
        var sync = heap.GetSlot(reference, HeapLayout.SyncSlot);
        heap.SetSlot(reference, HeapLayout.SyncSlot, marked ? sync | HeapLayout.FlagMarked : sync & ~HeapLayout.FlagMarked);
    }
}
