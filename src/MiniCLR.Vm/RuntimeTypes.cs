using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

/// <summary>可执行方法（指令表与元数据）。</summary>
public sealed class ExecutableMethod
{
    internal PrimitiveMethodJit.CacheEntry? ScalarCode;
    internal VirtualMachine.CompiledBlocks? BasicBlocks;

    /// <summary>方法名（完全限定）。</summary>
    public required string Name { get; init; }

    /// <summary>指令表。</summary>
    public required Instruction[] Instructions { get; init; }

    /// <summary>返回槽位数（0 表示 void）。</summary>
    public required int ReturnSlotCount { get; init; }

    public bool ReturnsByReference { get; init; }

    /// <summary>异步方法对调用方返回的任务类型索引；-1 为同步方法。</summary>
    public int AsyncTaskTypeIndex { get; init; } = -1;

    internal int HostTaskTypeIndex { get; init; } = -1;

    public int AsyncResultSlotCount { get; init; }

    public int QueryElementSlotCount { get; init; }
    internal IReadOnlyList<int> QueryElementReferences { get; init; } = Array.Empty<int>();
    internal int QueryCursorTypeIndex { get; set; } = -1;
    internal QueryKeySlot[]? QueryKeySlots { get; init; }

    /// <summary>返回类型名（调试显示）。</summary>
    public required string ReturnTypeName { get; init; }

    /// <summary>是否为静态方法。</summary>
    public required bool IsStatic { get; init; }

    /// <summary>实例接收者槽宽，普通对象引用占一槽。</summary>
    public int InstanceReceiverSlotCount { get; init; } = 1;

    /// <summary>此方法是内联结构体的构造函数。</summary>
    public bool IsValueConstructor { get; init; }

    public bool HasManagedReceiver { get; init; }

    /// <summary>每个参数的槽位数。</summary>
    public required int[] ParameterSlotCounts { get; init; }

    public IReadOnlyList<bool> ParameterReferences { get; init; } = Array.Empty<bool>();

    /// <summary>参数名（调试显示）。</summary>
    public required string[] ParameterNames { get; init; }

    /// <summary>参数类型名（调试显示）。</summary>
    public string[] ParameterTypeNames { get; init; } = Array.Empty<string>();

    /// <summary>声明该方法的类型名（调试显示）。</summary>
    public string? OwnerTypeName { get; init; }

    /// <summary>槽位 → 局部变量名（调试显示，含 this 与参数槽位）。</summary>
    public IReadOnlyDictionary<int, string> SlotNames { get; init; } = new Dictionary<int, string>();

    /// <summary>帧槽位中保存托管引用的槽位号（精确 GC 根图）。</summary>
    public IReadOnlyList<int> ReferenceSlots { get; init; } = Array.Empty<int>();

    public IReadOnlyList<int> RefLocalSlots { get; init; } = Array.Empty<int>();

    /// <summary>局部变量槽位数（不含参数）。</summary>
    public required int LocalSlotCount { get; init; }

    /// <summary>异常处理表。</summary>
    public required ExceptionClause[] ExceptionClauses { get; init; }

    /// <summary>内建方法（由虚拟机直接实现）；普通方法为 None。</summary>
    public MiniCLR.Core.Semantics.IntrinsicKind Intrinsic { get; init; }

    /// <summary>方法所属类型的信息索引。</summary>
    public int OwnerTypeIndex { get; init; } = -1;

    /// <summary>虚方法槽位（-1 表示非虚方法）。</summary>
    public int VirtualSlot { get; init; } = -1;

    /// <summary>参数总槽位。</summary>
    public int TotalArgumentSlots
    {
        get
        {
            var total = 0;
            foreach (var count in ParameterSlotCounts)
            {
                total += count;
            }

            return total + (IsStatic ? 0 : InstanceReceiverSlotCount);
        }
    }

    /// <summary>参数的绝对槽位总数（含实例方法的 this）。</summary>
    public int AbsoluteArgumentSlots
    {
        get
        {
            var total = IsStatic ? 0 : InstanceReceiverSlotCount;
            foreach (var count in ParameterSlotCounts)
            {
                total += count;
            }

            return total;
        }
    }

    /// <summary>取得指令偏移对应的源码行号。</summary>
    public int GetLine(int offset)
    {
        if (Instructions.Length == 0)
        {
            return 0;
        }

        var index = Math.Clamp(offset, 0, Instructions.Length - 1);
        return Instructions[index].SourceLine;
    }

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>调用帧：保存返回信息与栈基址。</summary>
public sealed class Frame
{
    /// <summary>正在执行的方法。</summary>
    public required ExecutableMethod Method { get; init; }

    /// <summary>返回地址（调用方的下一条指令索引）。</summary>
    public int ReturnPc;

    /// <summary>调用方的求值栈基址。</summary>
    public int StackBase;

    /// <summary>槽位 0 在求值栈上的绝对位置（实例方法即 this 所在槽位；静态方法即第一个参数）。</summary>
    public int SlotBase;

    /// <summary>参数区之后的局部变量区基址（位于求值栈上）。</summary>
    public int LocalsBase;

    /// <summary>本次调用的参数槽数（返回时清理）。</summary>
    public int ArgumentSlots;

    /// <summary>指令指针。</summary>
    public int Pc;

    /// <summary>当前调用点源码行（调试显示；未知为 0）。</summary>
    public int Line => Method.GetLine(Pc - 1);

    /// <summary>是否为程序入口帧。</summary>
    public bool IsEntry;

    /// <summary>此帧执行静态初始化器时对应的类型索引；普通调用为 -1。</summary>
    internal int InitializingTypeIndex = -1;

    internal MulticastInvocation? PendingDelegateInvocation { get; set; }
    internal bool RetryingAwait { get; set; }
    internal ObjectRef QueryCursor { get; set; }
    internal bool IsDisposingQuery { get; set; }
    internal VirtualMachine.CompiledBlocks? CompiledCode { get; set; }
}

internal sealed class MulticastInvocation(IEnumerator<ObjectRef> targets, int argumentEnd)
{
    internal IEnumerator<ObjectRef> Targets { get; } = targets;
    internal int ArgumentEnd { get; } = argumentEnd;
    internal bool IsContinuation { get; set; }
    internal bool WaitingForTarget { get; set; }
}

/// <summary>静态字段存储。</summary>
public sealed class StaticStorage
{
    /// <summary>槽位数组。</summary>
    public int[] Slots { get; private set; } = new int[64];

    /// <summary>确保容量。</summary>
    public void EnsureCapacity(int slotCount)
    {
        if (slotCount > Slots.Length)
        {
            var grown = new int[Math.Max(slotCount, Slots.Length * 2)];
            Slots.AsSpan().CopyTo(grown);
            Slots = grown;
        }
    }

    /// <summary>取得静态字段。</summary>
    public int Get(int slot) => Slots[slot];

    /// <summary>设置静态字段。</summary>
    public void Set(int slot, int value) => Slots[slot] = value;
}

/// <summary>虚拟机运行时调用栈。</summary>
public sealed class CallStack
{
    private readonly List<Frame> _frames = new();

    /// <summary>帧数量。</summary>
    public int Count => _frames.Count;

    /// <summary>取得指定层的帧（0 为最外层）。</summary>
    public Frame this[int index] => _frames[index];

    /// <summary>压入帧。</summary>
    public void Push(Frame frame) => _frames.Add(frame);

    /// <summary>弹出帧。</summary>
    public Frame Pop()
    {
        var frame = _frames[_frames.Count - 1];
        _frames.RemoveAt(_frames.Count - 1);
        return frame;
    }

    /// <summary>清空调用栈。</summary>
    public void Clear() => _frames.Clear();

    /// <summary>枚举帧（由外层到内层）。</summary>
    public IReadOnlyList<Frame> Frames => _frames;
}

/// <summary>虚拟机运行时类型信息（对象布局与虚方法表）。</summary>
public sealed class RuntimeType
{
    public bool IsTask { get; init; }
    public int TaskResultSlotCount { get; init; }
    public IReadOnlyList<int> TaskResultReferences { get; init; } = Array.Empty<int>();
    /// <summary>类型名。</summary>
    public required string Name { get; init; }

    /// <summary>对象数据槽数（不含对象头）。</summary>
    public required int InstanceSlotCount { get; init; }

    /// <summary>数据区中的引用槽偏移（GC 精确扫描）。</summary>
    public required int[] ReferenceSlots { get; init; }

    /// <summary>虚方法表（槽位 → 方法索引，-1 表示未绑定）。</summary>
    public required int[] VirtualTable { get; init; }

    internal IReadOnlyDictionary<int, int>? GenericVirtualTable { get; init; }

    /// <summary>基类类型索引（-1 表示没有基类或为内建类型）。</summary>
    public int BaseTypeIndex { get; init; } = -1;

    /// <summary>直接实现 / 继承的接口索引。</summary>
    public IReadOnlyList<int> InterfaceIndices { get; init; } = Array.Empty<int>();

    /// <summary>是否为 exception 派生类型（可抛出 / 可捕获）。</summary>
    public bool IsException { get; init; }

    /// <summary>是否为接口。</summary>
    public bool IsInterface { get; init; }

    public bool IsStruct { get; init; }

    /// <summary>是否为委托类型。</summary>
    public bool IsDelegate { get; init; }

    /// <summary>可经泛型变异转换到的闭合接口或委托类型索引，按索引升序。</summary>
    public int[] VariantTargets { get; init; } = Array.Empty<int>();

    /// <summary>是否为数组类型。</summary>
    public bool IsArray { get; init; }

    /// <summary>数组元素类型索引。</summary>
    public int ElementTypeIndex { get; init; } = -1;

    /// <summary>数组元素槽数。</summary>
    public int ElementSlotCount { get; init; }

    /// <summary>静态字段起始槽位。</summary>
    public int StaticBase { get; init; }

    /// <summary>静态字段槽数。</summary>
    public int StaticSlotCount { get; init; }

    /// <summary>数组元素是否为引用。</summary>
    public bool ElementsAreReferences { get; init; }

    /// <summary>每个数组元素包含的引用槽位偏移。</summary>
    public int[] ElementReferenceSlots { get; init; } = Array.Empty<int>();

    /// <inheritdoc />
    public override string ToString() => Name;
}
