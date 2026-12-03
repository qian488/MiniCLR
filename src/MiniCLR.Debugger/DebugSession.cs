using System.Globalization;
using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;
using MiniCLR.Vm;

namespace MiniCLR.Debugger;

/// <summary>暂停原因。</summary>
public enum DebugPauseReason
{
    /// <summary>命中源码断点。</summary>
    Breakpoint,

    /// <summary>单步（进入被调用方法）。</summary>
    StepIn,

    /// <summary>单步（跳过被调用方法）。</summary>
    StepOver,

    /// <summary>单步（跳出当前方法）。</summary>
    StepOut,
}

/// <summary>调用栈中的一帧（调试展示用）。</summary>
public sealed class DebugFrameInfo
{
    /// <summary>方法名。</summary>
    public required string MethodName { get; init; }

    /// <summary>源码行号（未知为 0）。</summary>
    public required int Line { get; init; }

    /// <inheritdoc />
    public override string ToString() => Line > 0 ? MethodName + " (line " + Line + ")" : MethodName;
}

/// <summary>一个变量（参数 / 局部变量 / this / 静态字段）。</summary>
public sealed class DebugVariable
{
    /// <summary>变量名。</summary>
    public required string Name { get; init; }

    /// <summary>类型名。</summary>
    public required string TypeName { get; init; }

    /// <summary>格式化后的值。</summary>
    public required string Value { get; init; }

    /// <inheritdoc />
    public override string ToString() => TypeName + " " + Name + " = " + Value;
}

/// <summary>调试暂停时的现场快照。</summary>
public sealed class DebugState
{
    /// <summary>暂停原因。</summary>
    public required DebugPauseReason Reason { get; init; }

    /// <summary>暂停所在方法名。</summary>
    public required string MethodName { get; init; }

    /// <summary>暂停所在的源码行（1 起；未知为 0）。</summary>
    public required int Line { get; init; }

    /// <summary>指令指针。</summary>
    public required int Pc { get; init; }

    /// <summary>调用栈（最内层在前）。</summary>
    public required IReadOnlyList<DebugFrameInfo> CallStack { get; init; }

    /// <summary>当前帧可见变量。</summary>
    public required IReadOnlyList<DebugVariable> Variables { get; init; }

    /// <summary>已执行指令数。</summary>
    public required long InstructionCount { get; init; }

    /// <inheritdoc />
    public override string ToString() => MethodName + " (line " + Line + ") [" + Reason + "]";
}

/// <summary>
/// MiniCLR 调试器：在虚拟机指令流上实现断点、单步（进入 / 跳过 / 跳出）与变量检查。
/// 通过 <see cref="VirtualMachine.SetDebugHook"/> 安装钩子，命中条件时暂停解释循环。
/// </summary>
public sealed class DebugSession
{
    private readonly VirtualMachine _vm;
    private readonly Dictionary<string, HashSet<int>> _breakpoints = new(StringComparer.Ordinal);
    private readonly HashSet<string> _globalBreakpoints = new(StringComparer.Ordinal);
    private readonly HashSet<int> _globalBreakpointLines = new();

    private DebugPauseReason? _pendingStep;
    private int _stepDepth;

    /// <summary>创建调试会话并安装钩子。</summary>
    public DebugSession(VirtualMachine vm)
    {
        _vm = vm;
        vm.SetDebugHook(OnInstruction);
    }

    /// <summary>是否处于暂停状态。</summary>
    public bool IsPaused { get; private set; }

    /// <summary>最近一次暂停现场。</summary>
    public DebugState? Current { get; private set; }

    /// <summary>所有暂停现场的记录。</summary>
    public List<DebugState> History { get; } = new();

    /// <summary>当前断点集合（方法名 → 行号）。</summary>
    public IReadOnlyDictionary<string, HashSet<int>> Breakpoints => _breakpoints;

    /// <summary>虚拟机实例。</summary>
    public VirtualMachine VirtualMachine => _vm;

    /// <summary>在指定方法上设置断点。</summary>
    public void AddBreakpoint(string methodName, int line)
    {
        if (!_breakpoints.TryGetValue(methodName, out var lines))
        {
            lines = new HashSet<int>();
            _breakpoints[methodName] = lines;
        }

        lines.Add(line);
    }

    /// <summary>在所有方法上设置断点（行号匹配）。</summary>
    public void AddGlobalBreakpoint(int line) => _globalBreakpointLines.Add(line);

    /// <summary>按方法名设置断点（该方法的第 1 行起全部命中时需显式给行号）。</summary>
    public void AddMethodBreakpoint(string methodName) => _globalBreakpoints.Add(methodName);

    /// <summary>删除断点。</summary>
    public bool RemoveBreakpoint(string methodName, int line) =>
        _breakpoints.TryGetValue(methodName, out var lines) && lines.Remove(line);

    /// <summary>清空所有断点。</summary>
    public void ClearBreakpoints()
    {
        _breakpoints.Clear();
        _globalBreakpoints.Clear();
        _globalBreakpointLines.Clear();
    }

    /// <summary>单步进入：执行一条指令。</summary>
    public void StepIn()
    {
        _pendingStep = DebugPauseReason.StepIn;
        _stepDepth = _vm.CallStack.Count;
        IsPaused = false;
        _vm.SetDebugHook(OnInstruction);
    }

    /// <summary>单步跳过：执行到同一帧的下一行。</summary>
    public void StepOver()
    {
        _pendingStep = DebugPauseReason.StepOver;
        _stepDepth = _vm.CallStack.Count;
        IsPaused = false;
    }

    /// <summary>单步跳出：执行到当前帧返回之后。</summary>
    public void StepOut()
    {
        _pendingStep = DebugPauseReason.StepOut;
        _stepDepth = _vm.CallStack.Count - 1;
        IsPaused = false;
    }

    /// <summary>继续执行（直到下一个断点或程序结束）。</summary>
    public ExecutionResult Continue()
    {
        _pendingStep = null;
        IsPaused = false;

        // 不要在刚刚暂停的同一条指令上再次停下：让钩子在恢复后的第一条指令上放行。
        _resumeFrom = Current is { } current ? (current.MethodName, current.Pc) : null;

        // 继续执行时忽略当前源码行的其余指令，避免一行对应多条指令时反复停在同一行。
        _continuingLine = Current is { } paused ? (paused.MethodName, paused.Line) : null;
        return _vm.Resume();
    }

    /// <summary>暂停位置（方法名 + 指令指针）：恢复执行时跳过这一次重新命中，避免原地死循环。</summary>
    private (string MethodName, int Pc)? _resumeFrom;

    /// <summary>继续执行时需要跳过的源码行（同一行余下指令不再打断）。</summary>
    private (string MethodName, int Line)? _continuingLine;



    /// <summary>取得当前帧的变量。</summary>
    public IReadOnlyList<DebugVariable> InspectVariables()
    {
        var result = new List<DebugVariable>();
        if (_vm.CurrentFrame is not { } frame)
        {
            return result;
        }

        var method = frame.Method;
        if (!method.IsStatic)
        {
            result.Add(Make("this", method.OwnerTypeName ?? "object", 0));
        }

        var slot = method.IsStatic ? 0 : 1;
        for (var i = 0; i < method.ParameterNames.Length; i++)
        {
            var typeName = i < method.ParameterTypeNames.Length ? method.ParameterTypeNames[i] : "?";
            result.Add(Make(method.ParameterNames[i], typeName, slot));
            slot += method.ParameterSlotCounts[i];
        }

        foreach (var pair in method.SlotNames.OrderBy(p => p.Key))
        {
            if (pair.Key < slot)
            {
                continue;
            }

            result.Add(Make(pair.Value, "local", pair.Key));
        }

        return result;

        DebugVariable Make(string name, string typeName, int slotIndex)
        {
            var address = _vm.SlotAddress(frame, slotIndex);
            return new DebugVariable
            {
                Name = name,
                TypeName = typeName,
                Value = FormatSlot(address >= 0 && address < ushort.MaxValue ? _vm.ReadSlot(address) : 0),
            };
        }
    }

    /// <summary>取得静态字段。</summary>
    public IReadOnlyList<DebugVariable> InspectStatics()
    {
        var result = new List<DebugVariable>();
        for (var slot = 0; slot < _vm.Image.StaticFieldNames.Count; slot++)
        {
            var name = _vm.Image.StaticFieldNames[slot];
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            result.Add(new DebugVariable { Name = name, TypeName = "static", Value = FormatSlot(_vm.Statics.Get(slot)) });
        }

        return result;
    }

    private static string FormatSlot(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>指令钩子：判断是否应该暂停。</summary>
    private DebugHookResult OnInstruction(VirtualMachine vm, Frame frame, Instruction instruction)
    {
        var line = instruction.SourceLine;
        var methodName = frame.Method.Name;
        var depth = vm.CallStack.Count;

        // 恢复执行后的第一条指令如果正是刚刚暂停的那条，直接放行，避免原地死循环。
        // 说明：暂停时已经把 Pc 记成「下一条待执行指令」的偏移；恢复执行时钩子再次被调用时
        // frame.Pc 已经由解释循环自增到这条指令之后，因此比较 frame.Pc 即可。

        // 恢复执行：跳过刚刚暂停的那条指令，并在继续执行时忽略同一源码行的其余指令，
        // 避免一行对应多条指令时反复停在同一行（断点语义：每行只停一次）。
        if (_resumeFrom is { } resumeFrom)
        {
            _resumeFrom = null;
            if (resumeFrom.MethodName == methodName && resumeFrom.Pc == frame.Pc - 1)
            {
                return DebugHookResult.Continue;
            }
        }

        if (_continuingLine is { } continuingLine)
        {
            if (continuingLine.MethodName == methodName && continuingLine.Line == line)
            {
                return DebugHookResult.Continue;
            }

            // 已经离开那一行：恢复正常的断点 / 单步判定。
            _continuingLine = null;
        }

        DebugPauseReason? reason = null;

        if (_globalBreakpointLines.Contains(line) ||
            _globalBreakpoints.Contains(methodName) ||
            (_breakpoints.TryGetValue(methodName, out var lines) && lines.Contains(line)))
        {
            reason = DebugPauseReason.Breakpoint;
        }
        else if (_pendingStep is { } step)
        {
            reason = step switch
            {
                DebugPauseReason.StepIn => DebugPauseReason.StepIn,
                DebugPauseReason.StepOver when depth <= _stepDepth => DebugPauseReason.StepOver,
                DebugPauseReason.StepOut when depth <= _stepDepth => DebugPauseReason.StepOut,
                _ => null,
            };
        }

        if (reason is null)
        {
            return DebugHookResult.Continue;
        }

        _pendingStep = null;
        IsPaused = true;
        var state = new DebugState
        {
            Reason = reason.Value,
            MethodName = methodName,
            Line = line,
            Pc = frame.Pc - 1,
            CallStack = vm.GetStackTrace()
                .Select(f => new DebugFrameInfo { MethodName = f.Method.Name, Line = f.Line })
                .ToArray(),
            Variables = InspectVariables(),
            InstructionCount = vm.InstructionCount,
        };

        Current = state;
        History.Add(state);

        // 断点暂停：重新执行本指令；单步暂停：直接执行本指令。
        return reason.Value == DebugPauseReason.Breakpoint
            ? DebugHookResult.PauseBefore
            : DebugHookResult.PauseAfter;
    }
}
