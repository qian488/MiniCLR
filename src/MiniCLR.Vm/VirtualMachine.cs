using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

/// <summary>
/// MiniCLR 栈式虚拟机。
///
/// 执行模型：
///  - 一个以「槽位（slot，4 字节）」为单位的求值栈，同时承载调用帧的局部变量区与临时值；
///  - 帧进入时把 this 与实参压入求值栈，紧跟局部变量区（清零），因此局部变量访问是纯栈索引；
///  - 调用通过影子栈（<see cref="CallStack"/>）保存返回地址与栈基址；
///  - 异常处理：每个方法带异常处理表，抛出时从当前帧向外逐帧查找覆盖当前偏移的 catch 子句。
/// </summary>
public sealed partial class VirtualMachine : IGcRoots
{
    private readonly ExecutableImage _image;
    private readonly VirtualMachineOptions _options;
    private readonly ManagedMemory _memory;
    private readonly MarkSweepCollector _gc;
    private readonly CallStack _callStack = new();
    private readonly StaticStorage _statics;
    private readonly int[] _staticInitializers;

    private int[] _stack;
    private int _sp;
    private int _peakSp;
    private long _instructionCount;
    private int _nextStaticInitializer;
    private bool _entryPending;
    private ExecutionResult? _startupFailure;

    /// <summary>
    /// 最近一条带有源码行号的已取出指令。运行时异常可能弹出调用栈，
    /// 因此在取指时保留行号，供构造诊断时使用。
    /// </summary>
    private int _lastInstructionSourceLine;

    /// <summary>
    /// 调试钩子：每条指令执行前回调；返回 true 表示请求暂停（解释循环立即返回）。
    /// 由 <c>MiniCLR.Debugger</c> 安装，用于支持断点与单步。
    /// </summary>
    private Func<VirtualMachine, Frame, Instruction, DebugHookResult>? _debugHook;

    /// <summary>安装 / 卸载调试钩子。</summary>
    public void SetDebugHook(Func<VirtualMachine, Frame, Instruction, DebugHookResult>? hook) => _debugHook = hook;

    /// <summary>当前指令指针（当前帧）。</summary>
    public int CurrentPc => Top.Pc;

    /// <summary>读取某个槽位的原始 32 位值（调试器求值用）。</summary>
    public int ReadSlot(int absoluteIndex) => _stack[absoluteIndex];

    /// <summary>槽位号 → 求值栈绝对下标（this/参数/局部变量统一编号）。</summary>
    public int SlotAddress(Frame frame, int slot) => frame.LocalsBase - frame.ArgumentSlots + slot;

    /// <summary>当前帧的槽位地址。</summary>
    public int CurrentSlotAddress(int slot) => Top is { } frame ? SlotAddress(frame, slot) : -1;

    /// <summary>构造函数执行完毕后需要把接收者（对象引用）留在栈上的帧。</summary>
    private readonly HashSet<Frame> _framesProducingObject = new();

    /// <summary>创建虚拟机。</summary>
    public VirtualMachine(ExecutableImage image, VirtualMachineOptions? options = null)
    {
        _image = image;
        _options = options ?? new VirtualMachineOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxStackSlots, nameof(VirtualMachineOptions.MaxStackSlots));
        _memory = new ManagedMemory(Math.Min(4096, _options.GcThresholdSlots));
        _gc = new MarkSweepCollector(_memory, _options.GcThresholdSlots);
        _statics = new StaticStorage();
        _statics.EnsureCapacity(image.StaticSlotCount);
        _staticInitializers = image.StaticInitializers.Values.Distinct().Order().ToArray();
        _stack = new int[Math.Min(256, _options.MaxStackSlots)];
        foreach (var type in image.Types)
        {
            _memory.Layouts.Add(new TypeLayout
            {
                Name = type.Name,
                DataSlots = type.InstanceSlotCount,
                ReferenceSlots = type.ReferenceSlots,
                ArrayElementSlotCount = type.IsArray ? Math.Max(1, type.ElementSlotCount) : 0,
                ArrayElementIsReference = type.IsArray && type.ElementsAreReferences,
            });
        }
    }

    /// <summary>托管内存。</summary>
    public ManagedMemory Memory => _memory;

    /// <summary>调用栈（调试器 / 测试使用）。</summary>
    public CallStack CallStack => _callStack;

    /// <summary>当前求值栈深度（槽位）。</summary>
    public int StackDepth => _sp;

    /// <summary>当前执行帧（调试器使用）。</summary>
    public Frame? CurrentFrame => _callStack.Count > 0 ? _callStack.Frames[_callStack.Count - 1] : null;

    /// <summary>已执行指令数。</summary>
    public long InstructionCount => _instructionCount;

    /// <summary>静态字段存储。</summary>
    public StaticStorage Statics => _statics;

    /// <summary>可执行映像（调试器使用）。</summary>
    public ExecutableImage Image => _image;

    private Frame Top => _callStack.Frames[_callStack.Count - 1];

    // ================================================================== 求值栈 ==================================================================

    private void EnsureStack(int needed)
    {
        if (needed <= _stack.Length - _sp)
        {
            return;
        }

        if (needed > _options.MaxStackSlots - _sp)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "求值栈溢出（超过 " + _options.MaxStackSlots + " 槽）。");
        }

        var newCapacity = (int)Math.Min(_options.MaxStackSlots, Math.Max((long)_stack.Length * 2, _sp + needed));
        Array.Resize(ref _stack, newCapacity);
    }

    private void PushSlot(int value)
    {
        if (_sp + 1 > _stack.Length)
        {
            EnsureStack(1);
        }

        _stack[_sp++] = value;
        UpdatePeakStackDepth();
    }

    private int PopSlot() => _stack[--_sp];

    private void PushLong(long value)
    {
        if (_sp + 2 > _stack.Length)
        {
            EnsureStack(2);
        }

        _stack[_sp++] = (int)(value & 0xFFFFFFFF);
        _stack[_sp++] = (int)(value >> 32);
        UpdatePeakStackDepth();
    }

    private void UpdatePeakStackDepth()
    {
        if (_sp > _peakSp)
        {
            _peakSp = _sp;
        }
    }

    private long PopLong()
    {
        var high = _stack[--_sp];
        var low = _stack[--_sp];
        return (long)high << 32 | (uint)low;
    }

    private void PushDouble(double value) => PushLong(BitConverter.DoubleToInt64Bits(value));

    private double PopDouble() => BitConverter.Int64BitsToDouble(PopLong());

    private void PushRef(ObjectRef reference) => PushSlot(reference.Index);

    private ObjectRef PopRef() => new(_stack[--_sp]);

    private ObjectRef PeekRef() => new(_stack[_sp - 1]);

    private bool PopBool() => _stack[--_sp] != 0;

    private void PushBool(bool value) => PushSlot(value ? 1 : 0);

    // ================================================================== 类型关系 ==================================================================

    private RuntimeType TypeAt(int index) => _image.Types[index];

    /// <summary>判断 <paramref name="derived"/> 是否可以赋值给 <paramref name="target"/>（含继承与接口）。</summary>
    internal bool IsAssignable(int derived, int target)
    {
        if (derived == target || target == _image.ObjectTypeIndex)
        {
            return true;
        }

        var type = TypeAt(derived);
        if (type.IsArray)
        {
            var targetType = TypeAt(target);
            return targetType.IsArray && type.ElementTypeIndex == targetType.ElementTypeIndex;
        }

        for (var current = derived; current >= 0; current = TypeAt(current).BaseTypeIndex)
        {
            if (current == target)
            {
                return true;
            }

            foreach (var iface in TypeAt(current).InterfaceIndices)
            {
                if (iface == target)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>取得对象引用所指对象的类型索引；字符串使用内置 string 类型，内置异常使用 exception 类型。</summary>
    private int ObjectTypeIndexOf(ObjectRef reference)
    {
        if (_memory.Heap.HasFlag(reference, HeapLayout.FlagString))
        {
            return _image.StringTypeIndex >= 0 ? _image.StringTypeIndex : _image.ObjectTypeIndex;
        }

        if (_memory.Heap.HasFlag(reference, HeapLayout.FlagException))
        {
            return _image.ExceptionTypeIndex >= 0 ? _image.ExceptionTypeIndex : _image.ObjectTypeIndex;
        }

        return _memory.Heap.GetTypeIndex(reference);
    }

    // ================================================================== 异常 ==================================================================

    /// <summary>创建内置异常对象。</summary>
    internal ObjectRef CreateException(RuntimeExceptionKind kind, string? message = null)
    {
        var exceptionType = _image.ExceptionTypeIndex >= 0 ? _image.ExceptionTypeIndex : _image.ObjectTypeIndex;
        var reference = _memory.Heap.Allocate(exceptionType, HeapLayout.FlagException, 1);
        _memory.SetExceptionMessage(reference, message ?? DefaultMessage(kind));
        return reference;
    }

    private static string DefaultMessage(RuntimeExceptionKind kind) => kind switch
    {
        RuntimeExceptionKind.NullReference => "对象引用未设置为对象的实例（NullReferenceException）。",
        RuntimeExceptionKind.IndexOutOfRange => "数组下标超出范围（IndexOutOfRangeException）。",
        RuntimeExceptionKind.DivideByZero => "尝试除以零（DivideByZeroException）。",
        RuntimeExceptionKind.StackOverflow => "调用栈溢出（StackOverflowException）。",
        RuntimeExceptionKind.InvalidCast => "无法将对象转换为目标类型（InvalidCastException）。",
        RuntimeExceptionKind.Assertion => "断言失败（AssertionException）。",
        RuntimeExceptionKind.User => "未指定的异常（Exception）。",
        _ => "运行时错误。",
    };

    /// <summary>取得异常消息。</summary>
    public string GetExceptionMessage(ObjectRef exception) => _memory.GetExceptionMessage(exception);

    // ================================================================== GC ==================================================================

    /// <summary>显式执行一次垃圾回收，返回回收的对象数。</summary>
    public int CollectGarbage()
    {
        var collected = _gc.Collect(this);
        // 下次回收至少达到配置阈值，堆高水位的两倍超过 int 范围时取上限。
        var threshold = Math.Max(_options.GcThresholdSlots, (long)_memory.Heap.HeapSize * 2);
        _gc.AutoCollectionThreshold = (int)Math.Min(int.MaxValue, threshold);
        return collected;
    }

    /// <summary>GC 回收次数。</summary>
    public int CollectionCount => _memory.Heap.CollectionCount;

    /// <inheritdoc />
    public IEnumerable<int> EnumerateRoots()
    {
        // 求值栈：从帧 0 的槽位底部一直到栈顶，覆盖所有活着的局部变量。
        // 关键：局部变量位于 _sp 之下时自然被覆盖，但「当前帧局部区」可能与 _sp 之上重叠
        // （_sp 只到局部区末尾），因此额外扫描每帧的完整槽位区间，避免漏掉存活对象。
        var limit = _sp;

        foreach (var frame in _callStack.Frames)
        {
            var frameEnd = frame.LocalsBase + frame.Method.LocalSlotCount;
            if (frameEnd > limit)
            {
                limit = Math.Min(frameEnd, _stack.Length);
            }
        }

        for (var i = 0; i < limit; i++)
        {
            yield return _stack[i];
        }

        foreach (var value in _statics.Slots)
        {
            yield return value;
        }

        if (_pendingFinally is not null)
        {
            foreach (var continuation in _pendingFinally)
            {
                if (!continuation.Exception.IsNull)
                {
                    yield return continuation.Exception.Index;
                }
            }
        }
    }

    // ================================================================== 执行入口 ==================================================================

    /// <summary>执行程序入口方法。</summary>
    public ExecutionResult Run()
    {
        if (_startupFailure is not null)
        {
            return _startupFailure;
        }

        _entryPending = true;
        return Execute();
    }

    /// <summary>
    /// 依次启动静态初始化器和入口，每个初始化器只启动一次。
    /// 解释器退出后仍保留进度，以便调试暂停时从当前初始化器继续。
    /// </summary>
    private bool TryPushStartupFrame()
    {
        if (!_entryPending)
        {
            return false;
        }

        _lastInstructionSourceLine = 0;
        if (_nextStaticInitializer < _staticInitializers.Length)
        {
            var initializer = _image.Methods[_staticInitializers[_nextStaticInitializer]];
            PushFrame(initializer, argumentSlots: 0, returnPc: -1, stackBase: _sp, isEntry: false);
            _nextStaticInitializer++;
            return true;
        }

        var entry = _image.Methods[_image.EntryPointIndex];
        PushFrame(entry, argumentSlots: 0, returnPc: -1, stackBase: 0, isEntry: true);
        _entryPending = false;
        return true;
    }

    /// <summary>从当前暂停位置继续执行（调试器使用；不再压入入口帧）。</summary>
    public ExecutionResult Resume() => _startupFailure ?? Execute();

    private ExecutionResult Execute()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var diagnostics = new List<Diagnostic>();
        var success = true;
        try
        {
            InterpreterLoop();
        }
        catch (UncaughtExceptionSignal signal)
        {
            success = false;
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.UncaughtException,
                DiagnosticSeverity.Error,
                "未捕获的异常：" + signal.Message,
                CurrentLocation(),
                CompilationStage.Execution));

            if (signal.MiniStackTrace.Count > 1)
            {
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.UncaughtException,
                    DiagnosticSeverity.Info,
                    "调用栈：" + string.Join(" <- ", signal.MiniStackTrace),
                    CurrentLocation(),
                    CompilationStage.Execution));
            }
        }
        catch (VmRuntimeException ex)
        {
            success = false;
            diagnostics.Add(CreateRuntimeDiagnostic(ex));
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or InvalidOperationException or ArithmeticException or FormatException)
        {
            success = false;
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.InvalidBytecode,
                DiagnosticSeverity.Error,
                "虚拟机内部错误：" + ex.GetType().Name + "：" + ex.Message + Environment.NewLine + ex.StackTrace,
                CurrentLocation(),
                CompilationStage.Execution));
        }

        stopwatch.Stop();
        var result = new ExecutionResult
        {
            Success = success,
            Diagnostics = diagnostics,
            InstructionsExecuted = _instructionCount,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            CollectionCount = _memory.Heap.CollectionCount,
            LiveObjects = _memory.Heap.LiveObjectCount,
            PeakStackSlots = _peakSp,
        };

        if (!success && _entryPending)
        {
            _entryPending = false;
            _startupFailure = result;
        }

        return result;
    }

    private Diagnostic CreateRuntimeDiagnostic(VmRuntimeException ex)
    {
        var code = ex.Kind switch
        {
            RuntimeExceptionKind.NullReference => DiagnosticCodes.NullReference,
            RuntimeExceptionKind.IndexOutOfRange => DiagnosticCodes.IndexOutOfRange,
            RuntimeExceptionKind.DivideByZero => DiagnosticCodes.DivisionByZero,
            RuntimeExceptionKind.StackOverflow => DiagnosticCodes.StackOverflow,
            RuntimeExceptionKind.InvalidCast => DiagnosticCodes.CastFailed,
            _ => DiagnosticCodes.UncaughtException,
        };
        return new Diagnostic(code, DiagnosticSeverity.Error, ex.Message, CurrentLocation(), CompilationStage.Execution);
    }

    /// <summary>
    /// 当前执行位置：取指时记录最近一条指令的源码行。
    /// 异常逐帧弹出后调用栈可能为空，因此不能依赖栈顶帧。
    /// </summary>
    private SourceSpan CurrentLocation() => _lastInstructionSourceLine > 0
        ? new SourceSpan(0, 1, _lastInstructionSourceLine, 1)
        : SourceSpan.None;

    /// <summary>调用栈快照（由内向外），用于异常报告与调试器。</summary>
    public IReadOnlyList<Frame> GetStackTrace()
    {
        var frames = new List<Frame>();
        for (var i = _callStack.Count - 1; i >= 0; i--)
        {
            frames.Add(_callStack.Frames[i]);
        }

        return frames;
    }

    // ================================================================== 帧管理 ==================================================================

    /// <summary>
    /// 压入帧时，在已有参数上方预留并清零局部变量区。
    /// SlotBase 指向参数区起点，LocalsBase 指向局部变量区起点。
    /// </summary>
    private void PushFrame(ExecutableMethod method, int argumentSlots, int returnPc, int stackBase, bool isEntry)
    {
        if (_callStack.Count >= _options.MaxCallDepth)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "调用栈深度超过 " + _options.MaxCallDepth + "。");
        }

        var localsBase = _sp;
        var localSlots = method.LocalSlotCount;
        if (localSlots > 0)
        {
            EnsureStack(localSlots);
            Array.Clear(_stack, localsBase, localSlots);
            _sp += localSlots;
            UpdatePeakStackDepth();
        }

        _callStack.Push(new Frame
        {
            Method = method,
            ReturnPc = returnPc,
            StackBase = stackBase,
            SlotBase = localsBase - argumentSlots,
            LocalsBase = localsBase,
            ArgumentSlots = argumentSlots,
            Pc = 0,
            IsEntry = isEntry,
        });
    }

    /// <summary>返回：弹出当前帧并把返回值（若有）留给调用者。返回 false 表示程序入口已返回。</summary>
    private bool ReturnFromFrame(bool hasValue, int returnSlots)
    {
        var frame = _callStack.Pop();
        var resultBase = frame.StackBase;

        // 构造函数帧：接收者（对象引用）在 StackBase 处，返回后要把它作为 NewObj 的结果留在栈上。
        var producesObject = _framesProducingObject.Remove(frame);
        if (producesObject)
        {
            // 构造函数体内可能改动过 StackBase 位置的槽位，因此从 this 读取对象引用。
            var receiver = _stack[frame.SlotBase];
            _sp = resultBase;
            _stack[resultBase] = receiver;
            _sp = resultBase + 1;
            return !frame.IsEntry;
        }

        if (hasValue)
        {
            var valueStart = _sp - returnSlots;
            for (var i = 0; i < returnSlots; i++)
            {
                _stack[resultBase + i] = _stack[valueStart + i];
            }
        }

        _sp = resultBase + (hasValue ? returnSlots : 0);
        return !frame.IsEntry;
    }
}

/// <summary>虚拟机内部运行时异常（未捕获时转为诊断）。</summary>
public sealed class VmRuntimeException : Exception
{
    /// <summary>创建异常。</summary>
    public VmRuntimeException(RuntimeExceptionKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    /// <summary>异常种类。</summary>
    public RuntimeExceptionKind Kind { get; }
}

/// <summary>未捕获异常信号携带异常消息与原始 MiniCLR 调用栈。</summary>
internal sealed class UncaughtExceptionSignal : Exception
{
    public UncaughtExceptionSignal(string message, IReadOnlyList<string> miniStackTrace)
        : base(message)
    {
        MiniStackTrace = miniStackTrace;
    }

    public IReadOnlyList<string> MiniStackTrace { get; }
}
