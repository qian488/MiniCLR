namespace MiniCLR.Core.Diagnostics;

/// <summary>
/// 诊断收集器：各阶段把问题写入这里，最后统一转换成 <see cref="Diagnostic"/> 列表。
/// </summary>
public sealed class DiagnosticBag
{
    private readonly List<Diagnostic> _diagnostics = new();

    /// <summary>当前已收集的诊断。</summary>
    public IReadOnlyList<Diagnostic> Items => _diagnostics;

    /// <summary>是否已经出现错误级别诊断。</summary>
    public bool HasErrors => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>错误数量。</summary>
    public int ErrorCount => _diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>记录一条诊断。</summary>
    public Diagnostic Add(string code, DiagnosticSeverity severity, string message, SourceSpan span, CompilationStage stage)
    {
        var diagnostic = new Diagnostic(code, severity, message, span, stage);
        _diagnostics.Add(diagnostic);
        return diagnostic;
    }

    /// <summary>记录一条错误。</summary>
    public Diagnostic ReportError(string code, string message, SourceSpan span, CompilationStage stage) =>
        Add(code, DiagnosticSeverity.Error, message, span, stage);

    /// <summary>记录一条警告。</summary>
    public Diagnostic ReportWarning(string code, string message, SourceSpan span, CompilationStage stage) =>
        Add(code, DiagnosticSeverity.Warning, message, span, stage);

    /// <summary>追加另一组诊断（用于合并各阶段的结果）。</summary>
    public void AddRange(IEnumerable<Diagnostic> diagnostics) => _diagnostics.AddRange(diagnostics);

    /// <summary>清空所有诊断。</summary>
    public void Clear() => _diagnostics.Clear();
}
