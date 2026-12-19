using MiniCLR.Core.Ast;
using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Core;

/// <summary>字节码生成阶段：把语义分析的绑定树翻译成栈机器指令。</summary>
internal static class CodeGenerationPhase
{
    internal static CompiledProgram? Run(ProgramNode program, Compilation compilation, DiagnosticBag diagnostics)
    {
        if (compilation.EntryPoint is null)
        {
            diagnostics.ReportError(DiagnosticCodes.InvalidBytecode, "程序缺少入口点。", program.Span, CompilationStage.CodeGeneration);
            return null;
        }

        var image = new ImageData();
        var generator = new CodeGenerator(compilation, image, diagnostics);
        var bodies = generator.Emit(program);

        foreach (var method in image.Methods)
        {
            image.GetTypeInfoIndex(method.DeclaringType.Type);
        }

        foreach (var type in compilation.OrderedTypes)
        {
            image.GetTypeInfoIndex(type.Type);
        }

        image.GetTypeInfoIndex(TypeSymbol.MakeArray(compilation.StringType.Type));
        for (var i = 0; i < image.TypeInfos.Count; i++)
        {
            image.GetTypeInfoIndex(image.TypeInfos[i].ElementType);
        }

        // 方法表顺序 = 方法索引顺序：入口最先登记，随后是运行时辅助方法，再按用户方法登记顺序。
        var methods = image.Methods.Select(m =>
        {
            if (!bodies.TryGetValue(m, out var body))
            {
                body = generator.CreateEmptyBody(m);
            }

            return body;
        }).ToList();

        return new CompiledProgram
        {
            Compilation = compilation,
            Image = image,
            Methods = methods,
        };
    }
}
