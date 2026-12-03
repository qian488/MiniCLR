namespace MiniCLR.Runtime;

/// <summary>引用：堆中的对象句柄。0 表示 null。</summary>
public readonly record struct ObjectRef(int Index)
{
    /// <summary>空引用。</summary>
    public static readonly ObjectRef Null = new(0);

    /// <summary>是否为 null。</summary>
    public bool IsNull => Index == 0;
}

/// <summary>对象头布局常量。</summary>
public static class HeapLayout
{
    /// <summary>类型索引槽（普通对象为类型表索引；数组为元素类型索引；字符串为 -1）。</summary>
    public const int TypeSlot = 0;

    /// <summary>同步块槽（GC 标记位与种类标记）。</summary>
    public const int SyncSlot = 1;

    /// <summary>长度 / 附加数据槽（数组长度、普通对象为 0）。</summary>
    public const int AuxSlot = 2;

    /// <summary>对象头长度（槽位数）。</summary>
    public const int HeaderSlots = 3;

    /// <summary>GC 标记位。</summary>
    public const int FlagMarked = 1 << 0;

    /// <summary>数组。</summary>
    public const int FlagArray = 1 << 1;

    /// <summary>字符串。</summary>
    public const int FlagString = 1 << 2;

    /// <summary>异常对象。</summary>
    public const int FlagException = 1 << 3;

    /// <summary>
    /// 已死对象的类型槽标记：清除阶段写入类型槽，用于区分「已被回收」与
    /// 「合法的类型索引 0（object）」，避免把存活的 object 实例误判为空洞。
    /// </summary>
    public const int DeadTypeMarker = int.MinValue;
}
