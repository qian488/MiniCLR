using MiniCLR.Core.Semantics;

namespace MiniCLR.Core.Bytecode;

/// <summary>一条字节码指令。操作数为 int32，含义由操作码决定。</summary>
public readonly record struct Instruction(OpCode OpCode, int Operand, int SourceLine)
{
    /// <summary>指令对应的源码列（1 起，0 表示未知）。</summary>
    public int SourceColumn { get; init; }

    /// <inheritdoc />
    public override string ToString() => OpCode + " " + Operand;
}

/// <summary>MiniCLR 字节码方法体：指令、局部槽位数、参数个数、行号表与异常处理表。</summary>
public sealed class MethodBody
{
    /// <summary>完全限定的方法名（用于反汇编与调试）。</summary>
    public required string Name { get; init; }

    /// <summary>返回类型。</summary>
    public required Semantics.TypeSymbol ReturnType { get; init; }

    /// <summary>参数列表。</summary>
    public required IReadOnlyList<ParameterSymbol> Parameters { get; init; }

    /// <summary>是否为实例方法（运行时期望栈上有 this）。</summary>
    public required bool IsStatic { get; init; }

    /// <summary>指令序列。</summary>
    public required IReadOnlyList<Instruction> Instructions { get; init; }

    /// <summary>局部变量槽位总数（不含 this 与参数）。</summary>
    public required int LocalSlotCount { get; init; }

    /// <summary>求值栈最大深度（用于调试信息展示与栈溢出预检查）。</summary>
    public required int MaxStack { get; init; }

    /// <summary>异常处理表。</summary>
    public required IReadOnlyList<ExceptionClause> ExceptionClauses { get; init; }

    /// <summary>槽位 → 变量名（调试器展示局部变量用；含 this 与参数槽位）。</summary>
    public IReadOnlyDictionary<int, string> SlotNames { get; init; } = new Dictionary<int, string>();

    /// <summary>帧槽位中保存托管引用的槽位号（含 this、参数和局部变量）。</summary>
    public IReadOnlyList<int> ReferenceSlots { get; init; } = Array.Empty<int>();

    public IReadOnlyList<int> RefLocalSlots { get; init; } = Array.Empty<int>();

    /// <summary>异常处理表的数量。</summary>
    public int InstructionCount => Instructions.Count;

    /// <summary>根据指令偏移取得源码行号（最近的带行号指令）。</summary>
    public int GetSourceLine(int offset)
    {
        if (Instructions.Count == 0)
        {
            return 0;
        }

        var index = Math.Clamp(offset, 0, Instructions.Count - 1);
        for (var i = index; i >= 0; i--)
        {
            if (Instructions[i].SourceLine > 0)
            {
                return Instructions[i].SourceLine;
            }
        }

        return 0;
    }
}

/// <summary>异常处理表的 try 方向。</summary>
public enum ExceptionClauseKind
{
    /// <summary>catch：异常会跳转到 HandlerOffset。</summary>
    Catch,

    /// <summary>finally：离开受保护区间时跳转到 HandlerOffset。</summary>
    Finally,
}

/// <summary>异常处理表的一行。区间为 [Start, End) 的指令偏移。</summary>
public sealed class ExceptionClause
{
    /// <summary>处理块种类。</summary>
    public required ExceptionClauseKind Kind { get; init; }

    /// <summary>受保护区间起点（含）。</summary>
    public required int Start { get; init; }

    /// <summary>受保护区间终点（不含）。</summary>
    public required int End { get; init; }

    /// <summary>处理块起点。</summary>
    public required int HandlerOffset { get; init; }

    /// <summary>处理块终点（不含）。</summary>
    public int HandlerEnd { get; init; }

    /// <summary>catch 块结束时保存挂起异常到该局部槽位；finally 为 -1。</summary>
    public int PendingExceptionSlot { get; init; } = -1;
}
