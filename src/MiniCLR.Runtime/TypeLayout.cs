namespace MiniCLR.Runtime;

/// <summary>对象布局元数据。</summary>
public sealed class TypeLayout
{
    /// <summary>类型名（调试 / 诊断显示用）。</summary>
    public required string Name { get; init; }

    /// <summary>对象数据槽数（不含对象头）。</summary>
    public required int DataSlots { get; init; }

    /// <summary>对象数据区中哪些槽位是引用（相对数据区起点的偏移）。</summary>
    public required int[] ReferenceSlots { get; init; }

    /// <summary>数组元素占用槽数（0 表示不是数组类型）。</summary>
    public int ArrayElementSlotCount { get; init; }

    /// <summary>数组元素是否为引用。</summary>
    public bool ArrayElementIsReference { get; init; }

    /// <summary>数组每个元素中包含引用的槽位偏移。</summary>
    public int[] ArrayElementReferenceSlots { get; init; } = Array.Empty<int>();

    /// <summary>是否是数组类型。</summary>
    public bool IsArray => ArrayElementSlotCount > 0;
}

/// <summary>类型布局表（按对象头中记录的类型索引访问）。</summary>
public sealed class TypeLayoutTable
{
    private readonly List<TypeLayout> _layouts = new();

    /// <summary>类型数量。</summary>
    public int Count => _layouts.Count;

    /// <summary>取得类型布局。</summary>
    public TypeLayout this[int index] => _layouts[index];

    internal TypeLayout[] Snapshot() => _layouts.ToArray();

    /// <summary>注册类型布局，返回其索引。</summary>
    public int Add(TypeLayout layout)
    {
        _layouts.Add(layout);
        return _layouts.Count - 1;
    }
}
