using MiniCLR.Core.Ast;
using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;
using MiniCLR.Core.Parsing;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Core;

/// <summary>
/// MiniCLR 编译器：把源码依次经过 词法 → 语法 → 语义 → 字节码 四个阶段，产出可执行程序。
///
/// 流水线各阶段都不抛异常，而是把问题写入 <see cref="DiagnosticBag"/>；
/// 只要出现错误级别诊断就停止进入下一阶段，返回带诊断信息的失败结果。
/// </summary>
public static class Compiler
{
    /// <summary>编译源码。</summary>
    /// <param name="source">源码文本。</param>
    /// <param name="path">源文件路径（仅用于诊断信息展示）。</param>
    public static CompilationResult<CompiledProgram> Compile(string source, string path = "<memory>")
    {
        var sourceFile = new SourceFile(path, source);
        var diagnostics = new DiagnosticBag();

        // ---- 1. 词法分析 ----
        var tokens = Lexer.Tokenize(source, diagnostics);
        if (diagnostics.HasErrors)
        {
            return new CompilationResult<CompiledProgram>(null, diagnostics.Items);
        }

        // ---- 2. 语法分析 ----
        var program = Parser.Parse(tokens, diagnostics);
        if (diagnostics.HasErrors)
        {
            return new CompilationResult<CompiledProgram>(null, diagnostics.Items);
        }

        // ---- 3. 语义分析 ----
        var compilation = SemanticPhase.Run(program, diagnostics);
        if (compilation is null || diagnostics.HasErrors)
        {
            return new CompilationResult<CompiledProgram>(null, diagnostics.Items);
        }

        // ---- 4. 字节码生成 ----
        var compiled = CodeGenerationPhase.Run(program, compilation, diagnostics);
        if (compiled is null || diagnostics.HasErrors)
        {
            return new CompilationResult<CompiledProgram>(null, diagnostics.Items);
        }

        return new CompilationResult<CompiledProgram>(compiled, diagnostics.Items);
    }
}
