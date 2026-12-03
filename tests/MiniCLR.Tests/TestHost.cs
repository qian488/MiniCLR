using System.Text;
using MiniCLR.Core;
using MiniCLR.Core.Bytecode;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

/// <summary>
/// 端到端测试辅助：编译一段 MiniCLR 源码并在虚拟机里运行，返回标准输出。
/// </summary>
public static class TestHost
{
    /// <summary>编译源码；失败时抛出异常并带上诊断信息。</summary>
    public static CompiledProgram Compile(string source, string path = "<test>")
    {
        var result = Compiler.Compile(source, path);
        if (result.Value is not { } program)
        {
            throw new InvalidOperationException(
                "编译失败：" + Environment.NewLine + string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.ToString())));
        }

        return program;
    }

    /// <summary>编译并运行，返回标准输出。</summary>
    public static string Run(string source, string path = "<test>")
    {
        var program = Compile(source, path);
        var image = ImageBuilder.Build(program);
        var output = new StringBuilder();
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = new StringWriter(output),
            MaxInstructions = 5_000_000,
            MaxCallDepth = 512,
        });

        var result = vm.Run();
        if (!result.Success)
        {
            throw new InvalidOperationException(
                "运行失败：" + string.Join("; ", result.Diagnostics.Select(d => d.Message)) + " 输出=[" + output + "]");
        }

        return output.ToString();
    }

    /// <summary>运行并返回虚拟机实例与输出（需要检查求值栈 / 堆时使用）。</summary>
    public static (VirtualMachine Vm, string Output, ExecutionResult Result) RunWithVm(string source)
    {
        var program = Compile(source);
        var image = ImageBuilder.Build(program);
        var output = new StringBuilder();
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = new StringWriter(output),
            MaxInstructions = 5_000_000,
            MaxCallDepth = 512,
        });

        var result = vm.Run();
        return (vm, output.ToString(), result);
    }
}
