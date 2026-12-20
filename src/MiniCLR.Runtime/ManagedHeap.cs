namespace MiniCLR.Runtime;

/// <summary>
/// 托管堆：对象存储在线性槽位数组中，由独立的整数句柄寻址。
/// GC 将存活对象移到连续的槽位，并同步更新句柄映射。
/// </summary>
public sealed class ManagedHeap
{
    private int[] _slots;
    private readonly int _initialCapacity;
    private int _top = 1;

    private readonly List<(int Handle, int Start, int Size)> _objects = new();
    // 句柄 0 保留给 null。正值为对象表序号加 1，空闲句柄用非正值链接到下一个空闲句柄。
    private int[] _handleToIndex = new int[16];
    private int _nextHandle = 1;
    private int _firstFreeHandle;

    private readonly List<string?> _strings = new();
    private readonly Stack<int> _freeStringSlots = new();
    private int _gcCount;
    private HashSet<int>? _changedDuringMark;

    /// <summary>创建一个托管堆。</summary>
    public ManagedHeap(int initialSlots = 65536)
    {
        _initialCapacity = checked(Math.Max(64, initialSlots) + 1);
        _slots = new int[_initialCapacity];
    }

    /// <summary>分配的总槽位数（1 槽 = 4 字节），用于统计。</summary>
    public long TotalAllocatedSlots { get; private set; }

    /// <summary>已执行的 GC 次数。</summary>
    public int CollectionCount => _gcCount;

    /// <summary>当前活跃对象数量。</summary>
    public int LiveObjectCount => _objects.Count;

    /// <summary>堆高水位（槽位）。</summary>
    public int HeapSize => _top;

    /// <summary>当前槽位数组的容量，含保留的槽位 0。</summary>
    public int CapacitySlots => _slots.Length;

    /// <summary>当前由字符串表持有的字符串数量。</summary>
    public int StringCount => _strings.Count - _freeStringSlots.Count;

    /// <summary>登记一次回收（由回收器调用）。</summary>
    public void OnCollected() => _gcCount++;

    /// <summary>枚举堆中所有存活对象。</summary>
    public IEnumerable<(ObjectRef Reference, int TypeIndex, int Flags, int Slots)> EnumerateObjects()
    {
        for (var i = 0; i < _objects.Count; i++)
        {
            var (handle, start, size) = _objects[i];
            yield return (new ObjectRef(handle), _slots[start + HeapLayout.TypeSlot], _slots[start + HeapLayout.SyncSlot], size);
        }
    }

    /// <summary>读取物理槽位（调试器用）。对象在 GC 后的位置可能改变。</summary>
    public int ReadSlot(int slot) => _slots[slot];

    /// <summary>分配对象：<paramref name="dataSlots"/> 个数据槽，所有槽清零。</summary>
    public ObjectRef Allocate(int typeIndex, int flags, int dataSlots, int aux = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataSlots);
        var size = checked(HeapLayout.HeaderSlots + dataSlots);
        var end = checked(_top + size);
        EnsureCapacity(ref _slots, end);
        _objects.EnsureCapacity(_objects.Count + 1);

        var handle = AllocateHandle();
        var start = _top;
        _slots[start + HeapLayout.TypeSlot] = typeIndex;
        _slots[start + HeapLayout.SyncSlot] = flags;
        _slots[start + HeapLayout.AuxSlot] = aux;
        _top = end;

        _handleToIndex[handle] = _objects.Count + 1;
        _objects.Add((handle, start, size));
        TotalAllocatedSlots += size;
        return new ObjectRef(handle);
    }

    private int AllocateHandle()
    {
        if (_firstFreeHandle != 0)
        {
            var handle = _firstFreeHandle;
            _firstFreeHandle = -_handleToIndex[handle];
            return handle;
        }

        EnsureCapacity(ref _handleToIndex, checked(_nextHandle + 1));
        return _nextHandle++;
    }

    /// <summary>分配字符串：内容保存在宿主字符串表中，对象的 Aux 槽保存句柄。</summary>
    public ObjectRef AllocateString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_freeStringSlots.TryPeek(out var index))
        {
            var reference = Allocate(-1, HeapLayout.FlagString, 0, aux: index);
            _freeStringSlots.Pop();
            _strings[index] = value;
            return reference;
        }

        var indexToAdd = _strings.Count;
        _strings.EnsureCapacity(indexToAdd + 1);
        _freeStringSlots.EnsureCapacity(indexToAdd + 1);
        var newReference = Allocate(-1, HeapLayout.FlagString, 0, aux: indexToAdd);
        _strings.Add(value);
        return newReference;
    }

    private static void EnsureCapacity(ref int[] slots, int required)
    {
        if (required <= slots.Length)
        {
            return;
        }

        var newSize = (int)Math.Min(Array.MaxLength, Math.Max(required, (long)slots.Length * 2));
        if (newSize < required)
        {
            throw new OutOfMemoryException();
        }
        Array.Resize(ref slots, newSize);
    }

    // ---------------------------------------------------------------- 对象访问 ----------------------------------------------------------------

    /// <summary>读取对象的第 <paramref name="offset"/> 个槽（0 起，含对象头）。</summary>
    public int GetSlot(ObjectRef reference, int offset) => GetObjectSlots(reference)[offset];

    /// <summary>写入对象的第 <paramref name="offset"/> 个槽。</summary>
    public void SetSlot(ObjectRef reference, int offset, int value)
    {
        GetObjectSlots(reference)[offset] = value;
        _changedDuringMark?.Add(reference.Index);
    }

    internal Span<int> GetObjectSlots(ObjectRef reference)
    {
        var index = FindObjectIndex(reference);
        if (index < 0)
        {
            throw new InvalidOperationException("非法的对象引用：" + reference.Index);
        }

        var (_, start, size) = _objects[index];
        return _slots.AsSpan(start, size);
    }

    /// <summary>对象类型索引（数组为数组类型索引，字符串为 -1）。</summary>
    public int GetTypeIndex(ObjectRef reference) => GetSlot(reference, HeapLayout.TypeSlot);

    /// <summary>数组长度 / 句柄等附加信息。</summary>
    public int GetAux(ObjectRef reference) => GetSlot(reference, HeapLayout.AuxSlot);

    /// <summary>数组长度。</summary>
    public int GetArrayLength(ObjectRef reference) => GetAux(reference);

    /// <summary>字符串内容。</summary>
    public string GetString(ObjectRef reference)
    {
        var slots = GetObjectSlots(reference);
        if ((slots[HeapLayout.SyncSlot] & HeapLayout.FlagString) == 0)
        {
            throw new InvalidOperationException("句柄 " + reference.Index + " 不是字符串对象。");
        }

        var index = slots[HeapLayout.AuxSlot];
        if ((uint)index >= (uint)_strings.Count || _strings[index] is not { } value)
        {
            throw new InvalidOperationException("句柄 " + reference.Index + " 的字符串索引 " + index + " 无效。");
        }

        return value;
    }

    /// <summary>对象是否具有指定标记。</summary>
    public bool HasFlag(ObjectRef reference, int flag)
    {
        var index = FindObjectIndex(reference);
        return index >= 0 && (_slots[_objects[index].Start + HeapLayout.SyncSlot] & flag) != 0;
    }

    /// <summary>句柄是否指向堆中的对象。</summary>
    public bool IsAlive(ObjectRef reference) => FindObjectIndex(reference) >= 0;

    /// <summary>对象占用的槽位数。</summary>
    public int GetObjectSize(ObjectRef reference)
    {
        var index = FindObjectIndex(reference);
        return index >= 0 ? _objects[index].Size : 0;
    }

    private int FindObjectIndex(ObjectRef reference)
    {
        var handle = reference.Index;
        return (uint)handle < (uint)_nextHandle ? _handleToIndex[handle] - 1 : -1;
    }

    /// <summary>清零对象的槽位并写入死亡标记，等待压缩时移除。</summary>
    public void ClearObject(ObjectRef reference)
    {
        var index = FindObjectIndex(reference);
        if (index < 0)
        {
            return;
        }

        var (_, start, size) = _objects[index];
        ReleaseString(start, _slots[start + HeapLayout.SyncSlot]);
        Array.Clear(_slots, start, size);
        _slots[start + HeapLayout.TypeSlot] = HeapLayout.DeadTypeMarker;
        _changedDuringMark?.Add(reference.Index);
    }

    private void ReleaseString(int start, int flags)
    {
        if ((flags & HeapLayout.FlagString) != 0)
        {
            var index = _slots[start + HeapLayout.AuxSlot];
            if ((uint)index < (uint)_strings.Count && _strings[index] is not null)
            {
                _strings[index] = null;
                _freeStringSlots.Push(index);
            }
        }
    }

    /// <summary>
    /// 删除已由 <see cref="ClearObject"/> 清除的对象并压缩堆，返回删除的对象数。
    /// </summary>
    public int RemoveDeadObjects() => Compact(live: null);

    internal int CompactLiveSet(bool[] live) => Compact(live);

    internal int HandleCapacity => _nextHandle;

    internal HeapSnapshot StartSnapshotMark()
    {
        var snapshot = new HeapSnapshot(_slots.AsSpan(0, _top).ToArray(), _objects.ToArray(),
            _handleToIndex.AsSpan(0, _nextHandle).ToArray());
        _changedDuringMark = new HashSet<int>();
        return snapshot;
    }

    internal HashSet<int>? StopSnapshotMark()
    {
        var changed = _changedDuringMark;
        _changedDuringMark = null;
        return changed;
    }

    internal sealed class HeapSnapshot(int[] slots, (int Handle, int Start, int Size)[] objects, int[] handles)
    {
        internal int HandleCapacity => handles.Length;

        internal ReadOnlySpan<int> GetObjectSlots(ObjectRef reference)
        {
            if ((uint)reference.Index >= (uint)handles.Length || handles[reference.Index] <= 0) return [];
            var (_, start, size) = objects[handles[reference.Index] - 1];
            return slots.AsSpan(start, size);
        }
    }

    private int Compact(bool[]? live)
    {
        var count = _objects.Count;
        var survivors = 0;
        var nextStart = 1;
        for (var read = 0; read < count; read++)
        {
            var (handle, start, size) = _objects[read];
            var flags = _slots[start + HeapLayout.SyncSlot];
            if (IsCleared(start, flags) || (live is not null && !live[handle]))
            {
                ReleaseString(start, flags);
                _handleToIndex[handle] = -_firstFreeHandle;
                _firstFreeHandle = handle;
                continue;
            }

            if (live is not null && (flags & HeapLayout.FlagMarked) != 0)
            {
                _slots[start + HeapLayout.SyncSlot] = flags & ~HeapLayout.FlagMarked;
            }

            if (nextStart != start)
            {
                // 源和目标可能重叠，按物理地址从低到高搬移保证后续对象可读。
                Array.Copy(_slots, start, _slots, nextStart, size);
                _objects[survivors] = (handle, nextStart, size);
                _handleToIndex[handle] = survivors + 1;
            }

            survivors++;
            nextStart += size;
        }

        _objects.RemoveRange(survivors, count - survivors);
        Array.Clear(_slots, nextStart, _top - nextStart);
        _top = nextStart;

        // 存活数据降到容量的四分之一时回收过大的数组，并留出后续分配空间。
        if (_slots.Length > _initialCapacity && _top <= _slots.Length / 4)
        {
            Array.Resize(ref _slots, Math.Max(_initialCapacity, _top * 2));
        }

        return count - survivors;
    }

    private bool IsCleared(int start, int flags) =>
        _slots[start + HeapLayout.TypeSlot] == HeapLayout.DeadTypeMarker &&
        flags == 0 &&
        _slots[start + HeapLayout.AuxSlot] == 0;

    /// <summary>清除所有 GC 标记位。</summary>
    public void ClearAllMarks()
    {
        foreach (var (_, start, _) in _objects)
        {
            _slots[start + HeapLayout.SyncSlot] &= ~HeapLayout.FlagMarked;
        }
    }

}
