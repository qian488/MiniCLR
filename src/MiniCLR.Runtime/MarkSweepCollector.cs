namespace MiniCLR.Runtime;

/// <summary>GC 的根集合提供者：求值栈、调用栈帧、静态字段区等。</summary>
public interface IGcRoots
{
    IEnumerable<int> EnumerateRoots();
}

/// <summary>标记并压缩堆。自动回收可在后台扫描不可变快照，再在 VM 安全点处理变更和搬移。</summary>
public sealed class MarkSweepCollector
{
    private readonly ManagedMemory _memory;
    private readonly MarkSet _foreground = new();
    private ConcurrentMark? _concurrent;

    private sealed record ConcurrentMark(Task<bool[]> Live, CancellationTokenSource Cancellation);

    public MarkSweepCollector(ManagedMemory memory, int initialThresholdSlots = 1024 * 1024)
    {
        _memory = memory;
        AutoCollectionThreshold = initialThresholdSlots;
    }

    public int AutoCollectionThreshold { get; set; }
    public int LastCollected { get; private set; }
    public int ConcurrentCollections { get; private set; }
    public bool IsConcurrentMarkPending => _concurrent is not null;

    /// <summary>执行完整回收，使用本次安全点的根。</summary>
    public int Collect(IGcRoots roots)
    {
        CancelConcurrentMark();
        var heap = _memory.Heap;
        _foreground.Reset(heap.HandleCapacity);
        _foreground.AddRoots(roots.EnumerateRoots());
        TraceCurrentHeap(heap);
        return Sweep(_foreground.Live);
    }

    /// <summary>在安全点复制根和堆视图，并启动后台标记。</summary>
    public void StartConcurrentMark(IGcRoots roots)
    {
        if (_concurrent is not null) return;

        var rootSnapshot = roots.EnumerateRoots().ToArray();
        var layouts = _memory.Layouts.Snapshot();
        var snapshot = _memory.Heap.StartSnapshotMark();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var worker = Task.Run(() => TraceSnapshot(snapshot, layouts, rootSnapshot, token), token);
        _concurrent = new ConcurrentMark(worker, cancellation);
    }

    /// <summary>在安全点协调快照期间的写入和新根，再压缩堆。</summary>
    public bool TryCompleteConcurrentMark(IGcRoots roots, bool wait = false)
    {
        if (_concurrent is not { } mark) return false;
        if (wait && !mark.Live.IsCompleted)
        {
            try { mark.Live.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (Exception) when (mark.Live.IsFaulted) { }
        }
        if (!mark.Live.IsCompleted) return false;

        var heap = _memory.Heap;
        var changed = heap.StopSnapshotMark()!;
        _concurrent = null;
        mark.Cancellation.Dispose();

        if (!mark.Live.IsCompletedSuccessfully)
        {
            _ = mark.Live.Exception;
            Collect(roots);
            return true;
        }

        _foreground.Reset(heap.HandleCapacity, mark.Live.Result);
        foreach (var owner in changed)
        {
            // 已被快照标记的对象只在写入后重扫。其余对象由新根和当前边发现。
            _foreground.Revisit(owner);
        }
        _foreground.AddRoots(roots.EnumerateRoots());
        TraceCurrentHeap(heap);
        Sweep(_foreground.Live);
        ConcurrentCollections++;
        return true;
    }

    /// <summary>取消快照，保留堆供后续同步或并发回收。</summary>
    public void CancelConcurrentMark()
    {
        if (_concurrent is not { } mark) return;
        _concurrent = null;
        _memory.Heap.StopSnapshotMark();
        mark.Cancellation.Cancel();
        mark.Cancellation.Dispose();
        _ = mark.Live.ContinueWith(static worker => _ = worker.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private int Sweep(bool[] live)
    {
        LastCollected = _memory.Heap.CompactLiveSet(live);
        _memory.CommitSweep();
        return LastCollected;
    }

    private void TraceCurrentHeap(ManagedHeap heap)
    {
        while (_foreground.Pending.TryPop(out var handle))
        {
            var reference = new ObjectRef(handle);
            if (!heap.IsAlive(reference)) continue;
            var slots = heap.GetObjectSlots(reference);
            var index = slots[HeapLayout.TypeSlot];
            _foreground.Scan(slots, (uint)index < (uint)_memory.Layouts.Count ? _memory.Layouts[index] : null);
        }
    }

    private static bool[] TraceSnapshot(ManagedHeap.HeapSnapshot snapshot, TypeLayout[] layouts, int[] roots, CancellationToken cancellation)
    {
        var marks = new MarkSet();
        marks.Reset(snapshot.HandleCapacity);
        marks.AddRoots(roots);
        while (marks.Pending.TryPop(out var handle))
        {
            cancellation.ThrowIfCancellationRequested();
            var slots = snapshot.GetObjectSlots(new ObjectRef(handle));
            if (slots.IsEmpty) continue;
            var index = slots[HeapLayout.TypeSlot];
            marks.Scan(slots, (uint)index < (uint)layouts.Length ? layouts[index] : null);
        }
        return marks.Live;
    }

    private sealed class MarkSet
    {
        internal bool[] Live { get; private set; } = [];
        internal Stack<int> Pending { get; } = new();
        private int _limit;

        internal void Reset(int limit, bool[]? previous = null)
        {
            _limit = limit;
            Pending.Clear();
            if (previous is not null && previous.Length >= limit)
            {
                Live = previous;
                return;
            }
            if (Live.Length < limit) Live = new bool[limit];
            else Array.Clear(Live, 0, limit);
            previous?.CopyTo(Live, 0);
        }

        internal void AddRoots(IEnumerable<int> roots)
        {
            foreach (var root in roots) Mark(root);
        }

        internal void Revisit(int handle)
        {
            if ((uint)handle < (uint)_limit && Live[handle]) Pending.Push(handle);
        }

        private void Mark(int handle)
        {
            if ((uint)(handle - 1) >= (uint)(_limit - 1) || Live[handle]) return;
            Live[handle] = true;
            Pending.Push(handle);
        }

        internal void Scan(ReadOnlySpan<int> slots, TypeLayout? layout)
        {
            var flags = slots[HeapLayout.SyncSlot];
            if ((flags & HeapLayout.FlagString) != 0 || slots[HeapLayout.TypeSlot] == HeapLayout.DeadTypeMarker) return;

            var data = slots[HeapLayout.HeaderSlots..];
            if ((flags & HeapLayout.FlagArray) != 0 && layout is { IsArray: true })
            {
                var offsets = layout.ArrayElementReferenceSlots;
                if (offsets.Length == 0 && !layout.ArrayElementIsReference) return;
                var stride = layout.ArrayElementSlotCount;
                var end = Math.Min(slots[HeapLayout.AuxSlot], data.Length / stride) * stride;
                if (offsets.Length == 0)
                {
                    for (var start = 0; start < end; start += stride) Mark(data[start]);
                }
                else
                {
                    for (var start = 0; start < end; start += stride)
                    {
                        foreach (var offset in offsets) Mark(data[start + offset]);
                    }
                }
            }
            else if ((flags & HeapLayout.FlagException) != 0)
            {
                Mark(data[0]);
            }
            else if (layout is null || (flags & HeapLayout.FlagArray) != 0)
            {
                foreach (var slot in data) Mark(slot);
            }
            else
            {
                foreach (var offset in layout.ReferenceSlots) Mark(data[offset]);
            }
        }
    }
}
