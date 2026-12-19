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
        var requestedInstances = new List<CompilationBuilder.GenericTypeRequest>();
        var requestedNames = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var passDiagnostics = new DiagnosticBag();
            var builder = Compilation.CreateBuilder(passDiagnostics);
            var compilation = builder.Build(program.Types, program.TopLevelStatements, program.Imports, requestedInstances);
            if (passDiagnostics.HasErrors)
            {
                diagnostics.AddRange(passDiagnostics.Items);
                return compilation;
            }

            try
            {
                new SemanticAnalyzer(compilation, passDiagnostics, builder).BindAll(program);
                diagnostics.AddRange(passDiagnostics.Items);
                return compilation;
            }
            catch (GenericTypeRequired demand)
            {
                // 泛型方法的具体参数绑定后才可得知此类型。下轮先完成其布局，再绑定调用。
                var name = demand.Request.TemplateName + "<" + string.Join(", ", demand.Request.ArgumentNames) + ">";
                if (!requestedNames.Add(name))
                {
                    diagnostics.ReportError(DiagnosticCodes.UndefinedType, "无法实例化泛型类型 '" + name + "'。",
                        demand.Request.Span, CompilationStage.SemanticAnalysis);
                    return compilation;
                }

                requestedInstances.Add(demand.Request);
            }
        }
    }

    internal sealed class GenericTypeRequired(CompilationBuilder.GenericTypeRequest request) : Exception
    {
        internal CompilationBuilder.GenericTypeRequest Request { get; } = request;
    }
}
