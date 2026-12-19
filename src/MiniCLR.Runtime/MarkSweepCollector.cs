namespace MiniCLR.Runtime;

/// <summary>GC 的根集合提供者：求值栈、调用栈帧、静态字段区等。</summary>
public interface IGcRoots
{
    /// <summary>枚举根引用（对象句柄）。</summary>
    IEnumerable<int> EnumerateRoots();
}

/// <summary>
/// 标记-压缩（Mark-Compact）垃圾回收器。
///
/// 标记阶段：从根出发深度优先遍历所有可达对象，在对象头同步块中置位 <see cref="HeapLayout.FlagMarked"/>；
/// 压缩阶段：线性扫描对象表，释放死对象，移动存活对象并更新句柄映射。
///
/// 回收在安全点执行，期间虚拟机暂停且根集合保持不变。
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
        var pending = new Stack<ObjectRef>();
        foreach (var root in roots.EnumerateRoots())
        {
            EnqueueIfUnmarked(heap, pending, root);
        }

        while (pending.TryPop(out var reference))
        {
            PushChildren(heap, reference, pending);
        }

        // 3. 清除死对象并压缩堆。
        LastCollected = heap.CompactUnmarked();
        _memory.CommitSweep();
        return LastCollected;
    }

    private void PushChildren(ManagedHeap heap, ObjectRef reference, Stack<ObjectRef> pending)
    {
        var slots = heap.GetObjectSlots(reference);
        var flags = slots[HeapLayout.SyncSlot];
        // 字符串没有子引用。
        if ((flags & HeapLayout.FlagString) != 0)
        {
            return;
        }

        var data = slots[HeapLayout.HeaderSlots..];
        var typeIndex = slots[HeapLayout.TypeSlot];
        var layout = (uint)typeIndex < (uint)_layouts.Count ? _layouts[typeIndex] : null;
        if ((flags & HeapLayout.FlagArray) != 0)
        {
            if (layout is { IsArray: true })
            {
                var offsets = layout.ArrayElementReferenceSlots;
                if (offsets.Length > 0 || layout.ArrayElementIsReference)
                {
                    var stride = layout.ArrayElementSlotCount;
                    var length = Math.Min(slots[HeapLayout.AuxSlot], data.Length / stride);
                    for (var i = 0; i < length; i++)
                    {
                        var start = i * stride;
                        if (offsets.Length == 0)
                        {
                            EnqueueIfUnmarked(heap, pending, data[start]);
                            continue;
                        }

                        foreach (var offset in offsets)
                        {
                            EnqueueIfUnmarked(heap, pending, data[start + offset]);
                        }
                    }
                }
            }
            else
            {
                // 未知数组布局沿用保守扫描。
                ScanSlots(heap, pending, data);
            }

            return;
        }

        // 异常对象：数据槽 [0] 是消息字符串引用。
        if ((flags & HeapLayout.FlagException) != 0)
        {
            EnqueueIfUnmarked(heap, pending, data[0]);
            return;
        }

        if (layout is null)
        {
            ScanSlots(heap, pending, data);
            return;
        }

        foreach (var offset in layout.ReferenceSlots)
        {
            EnqueueIfUnmarked(heap, pending, data[offset]);
        }
    }

    private static void ScanSlots(ManagedHeap heap, Stack<ObjectRef> pending, ReadOnlySpan<int> data)
    {
        foreach (var value in data)
        {
            EnqueueIfUnmarked(heap, pending, value);
        }
    }

    private static void EnqueueIfUnmarked(ManagedHeap heap, Stack<ObjectRef> pending, int handle)
    {
        var reference = new ObjectRef(handle);
        if (heap.TryMark(reference))
        {
            pending.Push(reference);
        }
    }
}
