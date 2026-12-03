namespace MiniCLR.Runtime;

/// <summary>
/// 托管堆：基于槽位的标记-清除（Mark-Sweep）垃圾回收器。
///
/// 为什么用「槽位数组 + 整数句柄」而不是 .NET 对象图？
///  - 虚拟机需要完全由自己掌控的对象布局（对象头、字段槽位、数组元素），GC 才能精确扫描；
///    同时避免宿主 GC 与虚拟机 GC 互相绕过、语义不清的问题。
///  - 句柄是整数下标，复制、比较、存储在求值栈上的成本与 int 相同，也便于调试器观察与 GC 测试。
///
/// 分配：线性分配（bump allocation），所有槽位清零；
/// 回收：标记阶段从根集合（求值栈 / 栈帧 / 静态字段 / 挂起异常）出发置位对象标记位；
///       清除阶段删除死对象并收缩堆顶。堆中间的空洞暂不复用——这正是经典 Mark-Sweep 的碎片问题。
/// </summary>
public sealed class ManagedHeap
{
    private int[] _slots;
    private int _top;

    private readonly List<int> _objectStarts = new();
    private readonly List<int> _objectSizes = new();
    private readonly Dictionary<int, int> _startToIndex = new();

    private readonly List<string> _strings = new();
    private int _gcCount;

    /// <summary>创建一个托管堆。</summary>
    public ManagedHeap(int initialSlots = 65536)
    {
        _slots = new int[Math.Max(64, initialSlots) + 1];

        // 句柄 0 保留给 null：第一个对象从槽位 1 开始分配，保证「句柄 0 = 空引用」成立。
        _top = 1;
    }

    /// <summary>分配的总槽位数（1 槽 = 4 字节），用于统计。</summary>
    public long TotalAllocatedSlots { get; private set; }

    /// <summary>已执行的 GC 次数。</summary>
    public int CollectionCount => _gcCount;

    /// <summary>当前活跃对象数量。</summary>
    public int LiveObjectCount => _objectStarts.Count;

    /// <summary>堆高水位（槽位）。</summary>
    public int HeapSize => _top;

    /// <summary>字符串表大小。</summary>
    public int StringCount => _strings.Count;

    /// <summary>登记一次回收（由回收器调用）。</summary>
    public void OnCollected() => _gcCount++;

    /// <summary>枚举堆中所有存活对象。</summary>
    public IEnumerable<(ObjectRef Reference, int TypeIndex, int Flags, int Slots)> EnumerateObjects()
    {
        for (var i = 0; i < _objectStarts.Count; i++)
        {
            var start = _objectStarts[i];
            yield return (new ObjectRef(start), _slots[start + HeapLayout.TypeSlot], _slots[start + HeapLayout.SyncSlot], _objectSizes[i]);
        }
    }

    /// <summary>读取槽位（调试器用）。</summary>
    public int ReadSlot(int slot) => _slots[slot];

    /// <summary>分配对象：<paramref name="dataSlots"/> 个数据槽，所有槽清零。</summary>
    public ObjectRef Allocate(int typeIndex, int flags, int dataSlots, int aux = 0)
    {
        var size = HeapLayout.HeaderSlots + dataSlots;
        EnsureCapacity(_top + size);

        var start = _top;
        Array.Clear(_slots, start, size);

        _slots[start + HeapLayout.TypeSlot] = typeIndex;
        _slots[start + HeapLayout.SyncSlot] = flags;
        _slots[start + HeapLayout.AuxSlot] = aux;
        _top += size;

        _startToIndex[start] = _objectStarts.Count;
        _objectStarts.Add(start);
        _objectSizes.Add(size);
        TotalAllocatedSlots += size;
        return new ObjectRef(start);
    }

    /// <summary>分配字符串：内容保存在宿主字符串表中，对象的 Aux 槽保存句柄。</summary>
    public ObjectRef AllocateString(string value)
    {
        _strings.Add(value);
        return Allocate(-1, HeapLayout.FlagString, 0, aux: _strings.Count - 1);
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _slots.Length)
        {
            return;
        }

        var newSize = Math.Max(required, _slots.Length * 2);
        Array.Resize(ref _slots, newSize);
    }

    // ---------------------------------------------------------------- 对象访问 ----------------------------------------------------------------

    /// <summary>读取对象的第 <paramref name="offset"/> 个槽（0 起，含对象头）。</summary>
    public int GetSlot(ObjectRef reference, int offset)
    {
        EnsureValid(reference);
        return _slots[reference.Index + offset];
    }

    /// <summary>写入对象的第 <paramref name="offset"/> 个槽。</summary>
    public void SetSlot(ObjectRef reference, int offset, int value)
    {
        EnsureValid(reference);
        _slots[reference.Index + offset] = value;
    }

    private void EnsureValid(ObjectRef reference)
    {
        if (reference.Index <= 0 || reference.Index >= _top)
        {
            throw new InvalidOperationException("非法的对象引用：" + reference.Index);
        }
    }

    /// <summary>对象类型索引（数组为元素类型索引，字符串 / 内置异常为 -1）。</summary>
    public int GetTypeIndex(ObjectRef reference) => _slots[reference.Index + HeapLayout.TypeSlot];

    /// <summary>数组长度 / 句柄等附加信息。</summary>
    public int GetAux(ObjectRef reference) => _slots[reference.Index + HeapLayout.AuxSlot];

    /// <summary>数组长度。</summary>
    public int GetArrayLength(ObjectRef reference) => _slots[reference.Index + HeapLayout.AuxSlot];

    /// <summary>字符串内容。</summary>
    public string GetString(ObjectRef reference)
    {
        if (!HasFlag(reference, HeapLayout.FlagString))
        {
            throw new InvalidOperationException("句柄 " + reference.Index + " 不是字符串对象。");
        }

        var index = _slots[reference.Index + HeapLayout.AuxSlot];
        if (index < 0 || index >= _strings.Count)
        {
            throw new InvalidOperationException("句柄 " + reference.Index + " 的字符串索引 " + index + " 越界。");
        }

        return _strings[index];
    }

    /// <summary>对象是否具有指定标记。</summary>
    public bool HasFlag(ObjectRef reference, int flag) =>
        reference.Index > 0 && reference.Index < _top && (_slots[reference.Index + HeapLayout.SyncSlot] & flag) != 0;

    /// <summary>句柄是否指向堆中的对象。</summary>
    public bool IsAlive(ObjectRef reference) =>
        reference.Index > 0 && reference.Index < _top && _startToIndex.ContainsKey(reference.Index);

    /// <summary>对象占用的槽位数。</summary>
    public int GetObjectSize(ObjectRef reference) =>
        _startToIndex.TryGetValue(reference.Index, out var index) ? _objectSizes[index] : 0;

    /// <summary>把对象的所有槽清零（清除阶段避免残留句柄造成假引用）。</summary>
    public void ClearObject(ObjectRef reference)
    {
        if (!_startToIndex.TryGetValue(reference.Index, out var index))
        {
            return;
        }

        Array.Clear(_slots, _objectStarts[index], _objectSizes[index]);
        // 类型槽写入「已死」标记：不能用 0，因为 0 是合法的类型索引（object）。
        _slots[_objectStarts[index] + HeapLayout.TypeSlot] = HeapLayout.DeadTypeMarker;
    }

    /// <summary>
    /// 删除死对象（槽位已清零）并收缩堆顶，返回删除的对象数。
    /// 堆中间的空洞暂不合并（碎片问题），后续分配仍然线性增长。
    /// </summary>
    public int RemoveDeadObjects()
    {
        var collected = 0;
        for (var i = _objectStarts.Count - 1; i >= 0; i--)
        {
            var start = _objectStarts[i];
            if (IsCleared(start))
            {
                _startToIndex.Remove(start);
                _objectStarts.RemoveAt(i);
                _objectSizes.RemoveAt(i);
                collected++;
            }
        }

        // 从尾部回收连续空洞，收缩高水位（槽位 0 保留，不回收）。
        while (_objectStarts.Count > 0)
        {
            var lastStart = _objectStarts[^1];
            var lastEnd = lastStart + _objectSizes[^1];
            if (lastEnd == _top && IsCleared(lastStart))
            {
                _startToIndex.Remove(lastStart);
                _objectStarts.RemoveAt(_objectStarts.Count - 1);
                _objectSizes.RemoveAt(_objectStarts.Count);
                collected++;
                continue;
            }

            break;
        }

        // 收缩后重新计算高水位：必须是「所有存活对象的末尾」与 1 的最大值。
        // 直接把它设为最后一个空洞的起点是错的——后面的存活对象会掉到 _top 之外而被判为非法句柄。
        var newTop = 1;
        for (var i = 0; i < _objectStarts.Count; i++)
        {
            var end = _objectStarts[i] + _objectSizes[i];
            if (end > newTop)
            {
                newTop = end;
            }
        }

        _top = Math.Max(newTop, 1);

        return collected;
    }

    private bool IsCleared(int start) =>
        _slots[start + HeapLayout.TypeSlot] == HeapLayout.DeadTypeMarker &&
        _slots[start + HeapLayout.SyncSlot] == 0 &&
        _slots[start + HeapLayout.AuxSlot] == 0;

    /// <summary>清除所有 GC 标记位。</summary>
    public void ClearAllMarks()
    {
        foreach (var start in _objectStarts)
        {
            _slots[start + HeapLayout.SyncSlot] &= ~HeapLayout.FlagMarked;
        }
    }
}
