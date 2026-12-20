using MiniCLR.Core.Bytecode;

namespace MiniCLR.Vm;

/// <summary>虚拟机执行选项。</summary>
public sealed record VirtualMachineOptions
{
    /// <summary>求值栈按需增长，最多使用指定槽位数（默认 256K 槽 = 1MB）。</summary>
    public int MaxStackSlots { get; init; } = 256 * 1024;

    /// <summary>调用栈最大深度（超过抛出 StackOverflowException）。</summary>
    public int MaxCallDepth { get; init; } = 2048;

    /// <summary>最多执行多少条指令（0 表示不限制）。</summary>
    public long MaxInstructions { get; init; }

    /// <summary>自动 GC 的初始和最低堆高水位阈值（槽位）；回收后根据当前堆高水位调整。</summary>
    public int GcThresholdSlots { get; init; } = 64 * 1024;

    /// <summary>达到此堆大小时自动 GC 在后台标记。设为 0 时总是同步回收。</summary>
    public int ConcurrentGcMinSlots { get; init; } = 256 * 1024;

    /// <summary>标准输出。</summary>
    public TextWriter Output { get; init; } = TextWriter.Null;

    /// <summary>为 Task.ReadLine 提供异步且可取消的输入；返回 null 表示输入结束。</summary>
    public Func<CancellationToken, ValueTask<string?>>? AsyncReadLine { get; init; }

    /// <summary>是否输出每条指令的执行轨迹（调试用；正式运行请保持关闭）。</summary>
    public bool Trace { get; init; }

    /// <summary>启用 CLR JIT 后端。</summary>
    public bool EnableJit { get; init; } = true;
}

/// <summary>调试钩子的返回值：是否暂停，以及暂停后恢复执行时本指令是否需要重新取指。</summary>
public enum DebugHookResult
{
    /// <summary>继续执行。</summary>
    Continue,

    /// <summary>在本指令执行前暂停；恢复时重新执行本指令（断点）。</summary>
    PauseBefore,

    /// <summary>先执行本指令，再暂停解释循环。</summary>
    PauseAfter,
}

/// <summary>虚拟机执行结果。</summary>
public sealed class ExecutionResult
{
    /// <summary>是否正常结束。</summary>
    public required bool Success { get; init; }

    /// <summary>执行阶段产生的错误（未捕获异常或运行时错误）。</summary>
    public required IReadOnlyList<Core.Diagnostics.Diagnostic> Diagnostics { get; init; }

    /// <summary>执行的指令数。</summary>
    public required long InstructionsExecuted { get; init; }

    /// <summary>通过 CLR JIT 后端完成的方法调用次数。</summary>
    public long JitCalls { get; init; }

    /// <summary>通过基本块 JIT 完成的执行次数。</summary>
    public long JitBlocks { get; init; }

    /// <summary>实际耗时（毫秒）。</summary>
    public required long ElapsedMilliseconds { get; init; }

    /// <summary>GC 回收次数。</summary>
    public required int CollectionCount { get; init; }

    /// <summary>后台标记并完成压缩的回收次数。</summary>
    public int ConcurrentCollections { get; init; }

    /// <summary>活跃对象数。</summary>
    public required int LiveObjects { get; init; }

    /// <summary>求值栈峰值（槽位）。</summary>
    public required int PeakStackSlots { get; init; }

    /// <summary>错误信息（简写）。</summary>
    public string? ErrorMessage => Diagnostics.LastOrDefault(d => d.Severity == Core.Diagnostics.DiagnosticSeverity.Error)?.Message;
}

/// <summary>可执行映像：方法表、类型表、静态存储与常量池。</summary>
public sealed class ExecutableImage
{
    /// <summary>所有可执行方法（按方法索引排列）。</summary>
    public required IReadOnlyList<ExecutableMethod> Methods { get; init; }

    /// <summary>所有运行时类型（按类型索引排列）。</summary>
    public required IReadOnlyList<RuntimeType> Types { get; init; }

    /// <summary>字符串常量池。</summary>
    public required IReadOnlyList<string> Strings { get; init; }

    /// <summary>浮点常量池。</summary>
    public required IReadOnlyList<double> Doubles { get; init; }

    /// <summary>程序入口方法索引。</summary>
    public required int EntryPointIndex { get; init; }

    /// <summary>静态字段总槽数。</summary>
    public required int StaticSlotCount { get; init; }

    /// <summary>静态存储中保存托管引用的全局槽位号（精确 GC 根图）。</summary>
    public IReadOnlyList<int> StaticReferenceSlots { get; init; } = Array.Empty<int>();

    /// <summary>映像是否包含完整的帧与静态引用根图。旧版手工构造映像保持保守扫描。</summary>
    public bool HasExactReferenceMaps { get; init; }

    /// <summary>object 类型索引。</summary>
    public required int ObjectTypeIndex { get; init; }

    /// <summary>exception 类型索引。</summary>
    public required int ExceptionTypeIndex { get; init; }

    /// <summary>string 类型索引。</summary>
    public int StringTypeIndex { get; init; } = -1;

    /// <summary>string[] 类型索引，用于字符串拆分的结果数组。</summary>
    public int StringArrayTypeIndex { get; init; } = -1;

    /// <summary>类型名 → 静态初始化器方法索引。</summary>
    public IReadOnlyDictionary<string, int> StaticInitializers { get; init; } = new Dictionary<string, int>();

    /// <summary>静态字段槽位 → 名称（调试器使用）。</summary>
    public IReadOnlyList<string> StaticFieldNames { get; init; } = Array.Empty<string>();

    /// <summary>方法名 → 方法索引（调试器使用）。</summary>
    public IReadOnlyDictionary<string, int> MethodIndexByName { get; init; } = new Dictionary<string, int>();
}
