using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Core;

/// <summary>
/// 语义分析阶段：建立类型环境、合成编译器成员、绑定所有方法体。
/// 返回可用于后续阶段的编译环境；若出现错误则返回 <c>null</c>。
/// </summary>
internal static class SemanticPhase
{
    /// <summary>执行语义分析（绑定结果挂在 <see cref="Compilation.BoundMethodBodies"/> 上）。</summary>
    internal static Compilation? Run(ProgramNode program, DiagnosticBag diagnostics)
    {
        var builder = Compilation.CreateBuilder(diagnostics);
        var compilation = builder.Build(program.Types, program.TopLevelStatements);
        if (diagnostics.HasErrors)
        {
            return compilation;
        }

        var analyzer = new SemanticAnalyzer(compilation, diagnostics);
        analyzer.BindAll(program);
        return compilation;
    }
}
