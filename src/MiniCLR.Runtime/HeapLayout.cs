namespace MiniCLR.Runtime;

/// <summary>引用：对象存活期间保持不变的逻辑句柄。0 表示 null。</summary>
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
    /// <summary>类型索引槽（普通对象和数组为各自的类型表索引；字符串为 -1）。</summary>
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

    /// <summary>委托对象（数据区保存方法索引与目标对象引用）。</summary>
    public const int FlagDelegate = 1 << 4;

    /// <summary>包含多个调用目标的委托节点。</summary>
    public const int FlagDelegateMulticast = 1 << 5;

    /// <summary>
    /// 显式清除对象时使用的类型槽标记，用于区分待移除对象和类型索引为 0 的对象。
    /// </summary>
    public const int DeadTypeMarker = int.MinValue;
}
