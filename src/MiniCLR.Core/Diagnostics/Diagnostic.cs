namespace MiniCLR.Core.Diagnostics;

/// <summary>诊断的严重级别。</summary>
public enum DiagnosticSeverity
{
    /// <summary>信息，不阻止运行。</summary>
    Info,

    /// <summary>警告，不阻止运行。</summary>
    Warning,

    /// <summary>错误，阻止继续（编译失败或运行时异常）。</summary>
    Error,
}

/// <summary>编译流程中的阶段，用于诊断分类与端到端测试。</summary>
public enum CompilationStage
{
    /// <summary>词法分析。</summary>
    Lexing,

    /// <summary>语法分析。</summary>
    Parsing,

    /// <summary>语义分析。</summary>
    SemanticAnalysis,

    /// <summary>中间表示生成。</summary>
    IrGeneration,

    /// <summary>字节码生成。</summary>
    CodeGeneration,

    /// <summary>执行阶段（仅运行时错误）。</summary>
    Execution,
}

/// <summary>
/// 一条诊断信息。位置使用 1 基的行/列（面向用户），并附带 0 基的偏移用于内部定位。
/// </summary>
public sealed record Diagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Message,
    SourceSpan Span,
    CompilationStage Stage)
{
    /// <summary>格式化后的单行描述，例如 <c>MC1001[error] 未定义的变量 'x' (line 3, column 5)</c>。</summary>
    public override string ToString()
    {
        var level = Severity switch
        {
            DiagnosticSeverity.Error => "error",
            DiagnosticSeverity.Warning => "warning",
            _ => "info",
        };
        return $"{Code}[{level}] {Message} (line {Span.StartLine}, column {Span.StartColumn})";
    }
}

/// <summary>编译结果：成功时带有产物，失败时带有按严重级别区分的问题列表。</summary>
public sealed class CompilationResult<T>
{
    internal CompilationResult(T? value, IReadOnlyList<Diagnostic> diagnostics)
    {
        Value = value;
        Diagnostics = diagnostics;
    }

    /// <summary>成功时为编译产物；失败时为 <c>null</c>。</summary>
    public T? Value { get; }

    /// <summary>本次编译产生的全部诊断（按发生顺序）。</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>是否没有任何错误级别诊断。</summary>
    public bool Success => !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>仅包含错误级别诊断。</summary>
    public IReadOnlyList<Diagnostic> Errors =>
        Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
}
