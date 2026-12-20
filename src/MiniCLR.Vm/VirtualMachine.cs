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
    private CallStack _callStack = new();
    private readonly StaticStorage _statics;
    private readonly int[] _staticFieldOwners;
    private readonly int[] _staticInitializerMethods;
    private readonly InitializationState[] _initializationStates;
    private readonly InitializationFailure?[] _initializationFailures;
    private readonly bool[] _staticSlotReferences;

    private int[] _stack;
    private bool[] _stackReferences;
    private int _sp;
    private int _peakSp;
    private long _instructionCount;
    private long _nextConcurrentGcPoll = long.MaxValue;
    private long _jitCalls;
    private double[]? _jitDoubleConstants;
    private bool _entryPending;
    private ExecutionResult? _startupFailure;
    private ExecutionResult? _lastFailure;
    private int _executing;
    private bool _blocksHostThread;

    /// <summary>
    /// 最近一条带有源码行号的已取出指令。运行时异常可能弹出调用栈，
    /// 因此在取指时保留行号，供构造诊断时使用。
    /// </summary>
    private int _lastInstructionSourceLine;
    private int _lastInstructionSourceColumn;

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

    /// <summary>构造函数执行完毕后需要把接收者留在栈上的帧。</summary>
    private readonly HashSet<Frame> _framesProducingObject = new();

    /// <summary>创建虚拟机。</summary>
    public VirtualMachine(ExecutableImage image, VirtualMachineOptions? options = null)
    {
        _image = image;
        _options = options ?? new VirtualMachineOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(_options.MaxStackSlots, nameof(VirtualMachineOptions.MaxStackSlots));
        ArgumentOutOfRangeException.ThrowIfNegative(_options.ConcurrentGcMinSlots, nameof(VirtualMachineOptions.ConcurrentGcMinSlots));
        _memory = new ManagedMemory(Math.Min(4096, _options.GcThresholdSlots));
        _gc = new MarkSweepCollector(_memory, _options.GcThresholdSlots);
        _statics = new StaticStorage();
        _statics.EnsureCapacity(image.StaticSlotCount);
        _staticFieldOwners = new int[image.StaticSlotCount];
        _staticSlotReferences = new bool[image.StaticSlotCount];
        foreach (var slot in image.StaticReferenceSlots)
        {
            if ((uint)slot < (uint)_staticSlotReferences.Length)
            {
                _staticSlotReferences[slot] = true;
            }
        }
        Array.Fill(_staticFieldOwners, -1);
        _staticInitializerMethods = new int[image.Types.Count];
        Array.Fill(_staticInitializerMethods, -1);
        _initializationStates = new InitializationState[image.Types.Count];
        _initializationFailures = new InitializationFailure?[image.Types.Count];
        _stack = new int[Math.Min(256, _options.MaxStackSlots)];
        _stackReferences = new bool[_stack.Length];
        for (var typeIndex = 0; typeIndex < image.Types.Count; typeIndex++)
        {
            var type = image.Types[typeIndex];
            if (type.StaticSlotCount > 0)
            {
                Array.Fill(_staticFieldOwners, typeIndex, type.StaticBase, type.StaticSlotCount);
            }

            if (image.StaticInitializers.TryGetValue(type.Name, out var initializer))
            {
                _staticInitializerMethods[typeIndex] = initializer;
            }

            _memory.Layouts.Add(new TypeLayout
            {
                Name = type.Name,
                DataSlots = type.InstanceSlotCount,
                ReferenceSlots = type.ReferenceSlots,
                ArrayElementSlotCount = type.IsArray ? Math.Max(1, type.ElementSlotCount) : 0,
                ArrayElementIsReference = type.IsArray && type.ElementsAreReferences,
                ArrayElementReferenceSlots = type.ElementReferenceSlots,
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
        Array.Resize(ref _stackReferences, newCapacity);
    }

    private void PushSlot(int value, bool isReference = false)
    {
        if (_sp + 1 > _stack.Length)
        {
            EnsureStack(1);
        }

        _stackReferences[_sp] = isReference;
        _stack[_sp++] = value;
        UpdatePeakStackDepth();
    }

    private int PopSlot() => _stack[--_sp];

    private void CopySlot(int source, int destination)
    {
        _stack[destination] = _stack[source];
        _stackReferences[destination] = _stackReferences[source];
    }

    private void PushLong(long value)
    {
        if (_sp + 2 > _stack.Length)
        {
            EnsureStack(2);
        }

        _stackReferences[_sp] = false;
        _stack[_sp++] = (int)(value & 0xFFFFFFFF);
        _stackReferences[_sp] = false;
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

    private void PushRef(ObjectRef reference) => PushSlot(reference.Index, isReference: true);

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
        if (Array.BinarySearch(type.VariantTargets, target) >= 0)
        {
            return true;
        }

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
                if (iface == target || Array.BinarySearch(TypeAt(iface).VariantTargets, target) >= 0)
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
        RuntimeExceptionKind.OperationCanceled => "异步操作已取消（OperationCanceledException）。",
        _ => "运行时错误。",
    };

    /// <summary>取得异常消息。</summary>
    public string GetExceptionMessage(ObjectRef exception) => _memory.GetExceptionMessage(exception);

    // ================================================================== GC ==================================================================

    /// <summary>显式执行一次垃圾回收，返回回收的对象数。</summary>
    public int CollectGarbage()
    {
        var collected = _gc.Collect(this);
        _nextConcurrentGcPoll = long.MaxValue;
        UpdateCollectionThreshold();
        return collected;
    }

    private void UpdateCollectionThreshold()
    {
        // 下次回收至少达到配置阈值，堆高水位的两倍超过 int 范围时取上限。
        var threshold = Math.Max(_options.GcThresholdSlots, (long)_memory.Heap.HeapSize * 2);
        _gc.AutoCollectionThreshold = (int)Math.Min(int.MaxValue, threshold);
    }

    private void PollConcurrentGc(bool wait = false)
    {
        if (_gc.TryCompleteConcurrentMark(this, wait)) UpdateCollectionThreshold();
        _nextConcurrentGcPoll = _gc.IsConcurrentMarkPending ? _instructionCount + 1024 : long.MaxValue;
    }

    /// <summary>GC 回收次数。</summary>
    public int CollectionCount => _memory.Heap.CollectionCount;

    /// <inheritdoc />
    public IEnumerable<int> EnumerateRoots()
    {
        foreach (var handle in EnumerateFiberRoots(_callStack, _stack, _stackReferences, _sp, _pendingFinally))
        {
            yield return handle;
        }

        if (_asyncScheduler is { } scheduler)
        {
            foreach (var task in scheduler.PendingTasks) yield return task.Index;
            if (scheduler.Host is { } host)
            {
                foreach (var operation in host.Pending.Values)
                {
                    if (!operation.Token.IsNull) yield return operation.Token.Index;
                }
            }
            foreach (var fiber in scheduler.Fibers)
            {
                if (ReferenceEquals(fiber, scheduler.Current)) continue;
                foreach (var handle in EnumerateFiberRoots(fiber.Frames, fiber.Stack, fiber.References, fiber.StackDepth, fiber.Finally))
                {
                    yield return handle;
                }
            }
        }

        if (_image.HasExactReferenceMaps)
        {
            foreach (var slot in _image.StaticReferenceSlots)
            {
                if ((uint)slot < (uint)_statics.Slots.Length)
                {
                    yield return _statics.Slots[slot];
                }
            }
        }
        else
        {
            foreach (var value in _statics.Slots) yield return value;
        }

        foreach (var failure in _initializationFailures)
        {
            if (failure is { } initializationFailure) yield return initializationFailure.Exception.Index;
        }
    }

    private IEnumerable<int> EnumerateFiberRoots(CallStack callStack, int[] stack, bool[] references, int depth,
        Stack<FinallyContinuation>? pendingFinally)
    {
        // 帧中的参数、this、局部变量和编译器临时槽使用精确引用位图。
        // 求值栈使用随指令移动的引用标记；旧映像使用保守扫描。
        var frames = callStack.Frames;
        for (var frameIndex = 0; frameIndex < frames.Count; frameIndex++)
        {
            var frame = frames[frameIndex];
            if (!frame.QueryCursor.IsNull) yield return frame.QueryCursor.Index;
            if (_image.HasExactReferenceMaps)
            {
                foreach (var slot in frame.Method.ReferenceSlots)
                {
                    var address = frame.SlotBase + slot;
                    if ((uint)address < (uint)depth)
                    {
                        yield return stack[address];
                    }
                }
            }
            else
            {
                var localStart = Math.Clamp(frame.SlotBase, 0, depth);
                var localEnd = Math.Clamp(frame.LocalsBase + frame.Method.LocalSlotCount, localStart, depth);
                for (var address = localStart; address < localEnd; address++)
                {
                    yield return stack[address];
                }
            }

            var evalStart = frame.LocalsBase + frame.Method.LocalSlotCount;
            var evalEnd = frameIndex + 1 < frames.Count ? frames[frameIndex + 1].StackBase : depth;
            evalStart = Math.Clamp(evalStart, 0, depth);
            evalEnd = Math.Clamp(evalEnd, evalStart, depth);
            for (var address = evalStart; address < evalEnd; address++)
            {
                if (!_image.HasExactReferenceMaps || references[address])
                {
                    yield return stack[address];
                }
            }
        }

        if (pendingFinally is not null)
        {
            foreach (var continuation in pendingFinally)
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
    public ExecutionResult Run() => RunCoreAsync(start: true, blocksHostThread: true).GetAwaiter().GetResult();

    /// <summary>执行程序入口方法，异步等待尚未完成的宿主操作。</summary>
    public Task<ExecutionResult> RunAsync() => RunCoreAsync(start: true, blocksHostThread: false).AsTask();

    /// <summary>从当前暂停位置继续执行（调试器使用；不再压入入口帧）。</summary>
    public ExecutionResult Resume() => RunCoreAsync(start: false, blocksHostThread: true).GetAwaiter().GetResult();

    /// <summary>从当前暂停位置继续执行，异步等待尚未完成的宿主操作。</summary>
    public Task<ExecutionResult> ResumeAsync() => RunCoreAsync(start: false, blocksHostThread: false).AsTask();

    private async ValueTask<ExecutionResult> RunCoreAsync(bool start, bool blocksHostThread)
    {
        if (Interlocked.Exchange(ref _executing, 1) != 0)
        {
            throw new InvalidOperationException("虚拟机正在执行。");
        }

        _blocksHostThread = blocksHostThread;
        try
        {
            if (_startupFailure is not null) return _startupFailure;
            if (_lastFailure is not null && (!start || _callStack.Count > 0)) return _lastFailure;

            if (start && _callStack.Count == 0 && _asyncScheduler is null) _entryPending = true;
            return await ExecuteAsync().ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _executing, 0);
        }
    }

    /// <summary>
    /// 入栈程序入口方法；类型初始化由首次访问相关指令触发。
    /// </summary>
    private bool TryPushStartupFrame()
    {
        if (!_entryPending)
        {
            return false;
        }

        _lastInstructionSourceLine = 0;
        _lastInstructionSourceColumn = 0;

        var entry = _image.Methods[_image.EntryPointIndex];
        PushFrame(entry, argumentSlots: 0, returnPc: -1, stackBase: 0, isEntry: true);
        _entryPending = false;
        return true;
    }

    private enum InitializationState : byte
    {
        Unstarted,
        Running,
        Complete,
        Failed,
    }

    private readonly record struct InitializationFailure(
        ObjectRef Exception, int SourceLine, int SourceColumn, IReadOnlyList<string> StackTrace);

    private bool EnsureInstructionTypeInitialized(Instruction instruction)
    {
        var typeIndex = -1;
        switch (instruction.OpCode)
        {
            case OpCode.LdSfld:
            case OpCode.StSfld:
            case OpCode.LdStaticAddress:
                var slot = instruction.Operand & 0xFFFF;
                if ((uint)slot < (uint)_staticFieldOwners.Length)
                {
                    typeIndex = _staticFieldOwners[slot];
                }
                break;

            case OpCode.Call:
                var method = _image.Methods[instruction.Operand];
                if (method.IsStatic)
                {
                    typeIndex = method.OwnerTypeIndex;
                }
                break;

            case OpCode.NewObj:
            case OpCode.NewValue:
                typeIndex = _image.Methods[instruction.Operand].OwnerTypeIndex;
                break;

            case OpCode.InvokeDelegate:
                var reference = new ObjectRef(_stack[_sp - instruction.Operand - 1]);
                if (_memory.Heap.HasFlag(reference, HeapLayout.FlagDelegate))
                {
                    var next = _memory.Heap.HasFlag(reference, HeapLayout.FlagDelegateMulticast)
                        ? GetMulticastInvocation(Top, reference).Targets.Current
                        : reference;
                    var target = GetDelegateTarget(next);
                    if (target.IsStatic)
                    {
                        typeIndex = target.OwnerTypeIndex;
                    }
                }
                break;
        }

        return typeIndex < 0 || EnsureTypeInitialized(typeIndex);
    }

    private bool EnsureTypeInitialized(int typeIndex)
    {
        switch (_initializationStates[typeIndex])
        {
            case InitializationState.Complete:
            case InitializationState.Running:
                return true;

            case InitializationState.Failed:
                var failure = _initializationFailures[typeIndex]!.Value;
                ThrowException(failure.Exception, failure.SourceLine, failure.SourceColumn, failure.StackTrace);
                return false;
        }

        var parentIndex = TypeAt(typeIndex).BaseTypeIndex;
        if (parentIndex >= 0 && !EnsureTypeInitialized(parentIndex))
        {
            return false;
        }

        var initializerIndex = _staticInitializerMethods[typeIndex];
        if (initializerIndex < 0)
        {
            _initializationStates[typeIndex] = InitializationState.Complete;
            return true;
        }

        var initializer = _image.Methods[initializerIndex];
        PushFrame(initializer, argumentSlots: 0, returnPc: Top.Pc, stackBase: _sp, isEntry: false);
        Top.InitializingTypeIndex = typeIndex;
        _initializationStates[typeIndex] = InitializationState.Running;
        return false;
    }

    private async ValueTask<ExecutionResult> ExecuteAsync()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var diagnostics = new List<Diagnostic>();
        var success = true;
        try
        {
            while (!InterpreterLoop() && _asyncScheduler?.Host is { Pending.Count: > 0 } host)
            {
                PollConcurrentGc();
                var ready = host.Completions.Reader.WaitToReadAsync();
                if (_blocksHostThread) ready.AsTask().GetAwaiter().GetResult();
                else await ready.ConfigureAwait(false);
            }
        }
        catch (UncaughtExceptionSignal signal)
        {
            success = false;
            AbandonAsyncWork();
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
            AbandonAsyncWork();
            diagnostics.Add(CreateRuntimeDiagnostic(ex));
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or InvalidOperationException or ArithmeticException or FormatException)
        {
            success = false;
            AbandonAsyncWork();
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.InvalidBytecode,
                DiagnosticSeverity.Error,
                "虚拟机内部错误：" + ex.GetType().Name + "：" + ex.Message + Environment.NewLine + ex.StackTrace,
                CurrentLocation(),
                CompilationStage.Execution));
        }

        if (success) PollConcurrentGc(wait: _callStack.Count == 0);
        else _gc.CancelConcurrentMark();
        stopwatch.Stop();
        var result = new ExecutionResult
        {
            Success = success,
            Diagnostics = diagnostics,
            InstructionsExecuted = _instructionCount,
            JitCalls = _jitCalls,
            JitBlocks = _jitBlocks,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            CollectionCount = _memory.Heap.CollectionCount,
            ConcurrentCollections = _gc.ConcurrentCollections,
            LiveObjects = _memory.Heap.LiveObjectCount,
            PeakStackSlots = _peakSp,
        };

        if (!success && _entryPending)
        {
            _entryPending = false;
            _startupFailure = result;
        }

        _lastFailure = success ? null : result;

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
        ? new SourceSpan(0, 1, _lastInstructionSourceLine, Math.Max(1, _lastInstructionSourceColumn))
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
        if (ActiveCallDepth() >= _options.MaxCallDepth)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "调用栈深度超过 " + _options.MaxCallDepth + "。");
        }

        var localsBase = _sp;
        var localSlots = method.LocalSlotCount;
        if (localSlots > 0)
        {
            EnsureStack(localSlots);
            Array.Clear(_stack, localsBase, localSlots);
            Array.Clear(_stackReferences, localsBase, localSlots);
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

    private void ReturnFromInstruction(Frame frame, bool hasValue)
    {
        var width = 0;
        if (hasValue)
        {
            if (frame.Method.ReturnsByReference) ValidateReturnedLocation(frame);
            width = frame.Method.AsyncTaskTypeIndex >= 0 ? frame.Method.AsyncResultSlotCount : frame.Method.ReturnSlotCount;
        }
        if (!ReturnFromFrame(hasValue, width)) _callStack.Clear();
    }

    /// <summary>返回：弹出当前帧并把返回值（若有）留给调用者。返回 false 表示程序入口已返回。</summary>
    private bool ReturnFromFrame(bool hasValue, int returnSlots)
    {
        var frame = _callStack.Pop();
        if (!frame.QueryCursor.IsNull)
        {
            CompleteQueryCursor(frame.QueryCursor);
            _sp = frame.StackBase;
            PushBool(false);
            return true;
        }
        if (_callStack.Count == 0 && frame.Method.AsyncTaskTypeIndex >= 0)
        {
            CompleteAsyncMethod(hasValue ? returnSlots : 0, ObjectRef.Null);
            return true;
        }
        if (frame.InitializingTypeIndex >= 0)
        {
            _initializationStates[frame.InitializingTypeIndex] = InitializationState.Complete;
            // 初始化器成功返回后重放触发初始化的原指令。
            Top.Pc--;
        }

        var resultBase = frame.StackBase;

        // 构造帧接收者位于 StackBase，返回时保留接收者的全部槽位。
        var producesObject = _framesProducingObject.Remove(frame);
        if (producesObject)
        {
            _sp = resultBase + frame.Method.InstanceReceiverSlotCount;
            return !frame.IsEntry;
        }

        if (hasValue)
        {
            var valueStart = _sp - returnSlots;
            for (var i = 0; i < returnSlots; i++)
            {
                CopySlot(valueStart + i, resultBase + i);
            }
        }

        _sp = resultBase + (hasValue ? returnSlots : 0);
        if (_callStack.Count > 0 && Top.PendingDelegateInvocation is { WaitingForTarget: true } invocation)
        {
            ResumeMulticastInvocation(Top, invocation);
        }

        return !frame.IsEntry;
    }

    private void ConstructValue(ExecutableMethod constructor, Frame caller)
    {
        if (!constructor.IsValueConstructor)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "NewValue 要求结构体构造函数。");
        }

        var receiverWidth = constructor.InstanceReceiverSlotCount;
        var totalArguments = constructor.AbsoluteArgumentSlots;
        var parameterWidth = totalArguments - receiverWidth;
        var start = _sp - parameterWidth;
        EnsureStack(receiverWidth);
        Array.Copy(_stack, start, _stack, start + receiverWidth, parameterWidth);
        Array.Copy(_stackReferences, start, _stackReferences, start + receiverWidth, parameterWidth);
        Array.Clear(_stack, start, receiverWidth);
        Array.Clear(_stackReferences, start, receiverWidth);
        _sp += receiverWidth;
        UpdatePeakStackDepth();
        PushFrame(constructor, totalArguments, caller.Pc, start, isEntry: false);
        _framesProducingObject.Add(Top);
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
