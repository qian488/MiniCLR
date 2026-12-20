using System.Globalization;
using System.Text;
using MiniCLR.Core;
using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Debugger;
using MiniCLR.Vm;

namespace MiniCLR.Cli;

/// <summary>
/// 命令行入口。用法：
/// <code>
///   miniclr run    &lt;file.mc&gt;            编译并运行
///   miniclr compile &lt;file.mc&gt; [-o out]  只编译（检查诊断）
///   miniclr dump   &lt;file.mc&gt;            输出字节码反汇编
///   miniclr trace  &lt;file.mc&gt;            带指令轨迹运行
///   miniclr debug  &lt;file.mc&gt; [-b 方法:行]  交互式调试
/// </code>
/// </summary>
public static class Program
{
    /// <summary>程序入口。</summary>
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        if (args[0] is "--version" or "-v")
        {
            Console.WriteLine("MiniCLR 1.0（迷你 C# 虚拟机）");
            return 0;
        }

        var command = args[0];
        var rest = args.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "run" => Run(rest, trace: false),
                "trace" => Run(rest, trace: true),
                "compile" => Compile(rest),
                "dump" => Dump(rest),
                "debug" => Debug(rest),
                _ => Unknown(command),
            };
        }
        catch (FileNotFoundException ex)
        {
            Console.Error.WriteLine("错误：找不到文件 " + ex.FileName);
            return 1;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine("错误：" + ex.Message);
            return 1;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine("未知命令：" + command);
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("MiniCLR —— 迷你 C# 虚拟机");
        Console.WriteLine();
        Console.WriteLine("用法：miniclr <命令> <文件.mc> [选项]");
        Console.WriteLine();
        Console.WriteLine("命令：");
        Console.WriteLine("  run     <文件>              编译并运行程序");
        Console.WriteLine("  compile <文件> [-o <输出>]  只编译（报告诊断信息）");
        Console.WriteLine("  dump    <文件>              输出字节码反汇编");
        Console.WriteLine("  trace   <文件>              运行时打印每条指令");
        Console.WriteLine("  debug   <文件> [-b 方法:行] 启动交互式调试器");
        Console.WriteLine();
        Console.WriteLine("选项：");
        Console.WriteLine("  --gc <槽数>   堆自动回收阈值（默认 65536）");
        Console.WriteLine("  --concurrent-gc <槽数>  后台标记阈值（默认 262144，0 禁用）");
        Console.WriteLine("  --max <指令>  指令数上限（防止死循环）");
        Console.WriteLine("  --no-jit     禁用 CLR JIT 后端");
    }

    // ================================================================== run ==================================================================

    private static int Run(string[] args, bool trace)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("错误：缺少源文件。");
            return 2;
        }

        var path = args[0];
        var source = File.ReadAllText(path);
        var result = Compiler.Compile(source, path);
        if (result.Value is not { } program)
        {
            PrintDiagnostics(result.Diagnostics);
            return 1;
        }

        var image = ImageBuilder.Build(program);
        var options = BuildOptions(args, trace);
        var vm = new VirtualMachine(image, options);
        var execution = vm.Run();
        PrintDiagnostics(execution.Diagnostics);

        if (!execution.Success)
        {
            return 1;
        }

        if (trace || HasFlag(args, "--stats"))
        {
            Console.Error.WriteLine(
                "[stat] 指令 " + execution.InstructionsExecuted +
                "，耗时 " + execution.ElapsedMilliseconds + "ms" +
                "，GC " + execution.CollectionCount + " 次" +
                "，后台标记回收 " + execution.ConcurrentCollections + " 次" +
                "，存活对象 " + execution.LiveObjects +
                "，峰值栈 " + execution.PeakStackSlots + " 槽" +
                "，JIT 方法 " + execution.JitCalls + "，JIT 基本块 " + execution.JitBlocks);
        }

        return 0;
    }

    private static VirtualMachineOptions BuildOptions(string[] args, bool trace)
    {
        var options = new VirtualMachineOptions
        {
            Output = Console.Out,
            AsyncReadLine = new ConsoleInput(Console.In).ReadLineAsync,
            Trace = trace,
            EnableJit = !HasFlag(args, "--no-jit"),
        };

        if (GetOptionValue(args, "--gc") is { } gcText && int.TryParse(gcText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gc) && gc > 0)
        {
            options = options with { GcThresholdSlots = gc };
        }

        if (GetOptionValue(args, "--concurrent-gc") is { } concurrentGcText &&
            int.TryParse(concurrentGcText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var concurrentGc) && concurrentGc >= 0)
        {
            options = options with { ConcurrentGcMinSlots = concurrentGc };
        }

        if (GetOptionValue(args, "--max") is { } maxText && long.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) && max > 0)
        {
            options = options with { MaxInstructions = max };
        }

        return options;
    }

    // ================================================================== compile ==================================================================

    private static int Compile(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("错误：缺少源文件。");
            return 2;
        }

        var path = args[0];
        var result = Compiler.Compile(File.ReadAllText(path), path);
        PrintDiagnostics(result.Diagnostics);
        if (result.Value is not { } program)
        {
            return 1;
        }

        var bodyCount = program.Methods.Count;
        var instructionCount = program.Methods.Sum(m => m.Instructions.Count);
        Console.WriteLine("编译成功：" + path);
        Console.WriteLine("  方法 " + bodyCount + " 个，指令 " + instructionCount + " 条");

        if (GetOptionValue(args, "-o") is { } output)
        {
            File.WriteAllText(output, FormatListing(program));
            Console.WriteLine("  已写出字节码清单：" + output);
        }

        return 0;
    }

    // ================================================================== dump ==================================================================

    private static int Dump(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("错误：缺少源文件。");
            return 2;
        }

        var path = args[0];
        var result = Compiler.Compile(File.ReadAllText(path), path);
        PrintDiagnostics(result.Diagnostics);
        if (result.Value is not { } program)
        {
            return 1;
        }

        Console.Write(FormatListing(program));
        return 0;
    }

    /// <summary>字节码反汇编清单。</summary>
    private static string FormatListing(CompiledProgram program)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < program.Methods.Count; i++)
        {
            var symbol = program.Image.Methods[i];
            var body = program.Methods[i];
            builder.Append('[').Append(i).Append("] ").Append(symbol.Name);
            if (symbol.Intrinsic != MiniCLR.Core.Semantics.IntrinsicKind.None)
            {
                builder.Append("  <内建 ").Append(symbol.Intrinsic).Append('>');
            }

            builder.Append("  (").Append(body.Instructions.Count).Append(" 条指令, 局部槽 ")
                .Append(body.LocalSlotCount).Append(", 最大栈 ").Append(body.MaxStack).AppendLine(")");

            for (var pc = 0; pc < body.Instructions.Count; pc++)
            {
                var instruction = body.Instructions[pc];
                builder.Append("  ").Append(pc.ToString("D4", CultureInfo.InvariantCulture)).Append("  ")
                    .Append(instruction.OpCode.ToString().PadRight(14))
                    .Append(instruction.Operand.ToString(CultureInfo.InvariantCulture).PadLeft(6))
                    .Append("   ; line ").AppendLine(instruction.SourceLine.ToString(CultureInfo.InvariantCulture));
            }

            builder.AppendLine();
        }

        return builder.ToString();
    }

    // ================================================================== debug ==================================================================

    private static int Debug(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("错误：缺少源文件。");
            return 2;
        }

        var path = args[0];
        var result = Compiler.Compile(File.ReadAllText(path), path);
        PrintDiagnostics(result.Diagnostics);
        if (result.Value is not { } program)
        {
            return 1;
        }

        var image = ImageBuilder.Build(program);
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = Console.Out });
        var session = new DebugSession(vm);

        // -b 方法:行 / -b :行
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] is not "-b")
            {
                continue;
            }

            var spec = args[i + 1];
            var colon = spec.LastIndexOf(':');
            if (colon < 0)
            {
                session.AddMethodBreakpoint(spec);
                continue;
            }

            var method = spec[..colon];
            if (int.TryParse(spec[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var line))
            {
                if (method.Length == 0)
                {
                    session.AddGlobalBreakpoint(line);
                }
                else
                {
                    session.AddBreakpoint(method, line);
                }
            }
        }

        Console.WriteLine("MiniCLR 调试器。命令：continue(c) / step(s) / next(n) / out(o) / vars / statics / bt / quit(q)");
        var lastResult = vm.Run();
        if (!session.IsPaused)
        {
            PrintDiagnostics(lastResult.Diagnostics);
            if (lastResult.Success)
            {
                Console.WriteLine("程序已运行完毕（没有命中任何断点）。");
            }
            return lastResult.Success ? 0 : 1;
        }

        PrintPause(session.Current!);
        while (session.IsPaused)
        {
            Console.Write("(dbg) ");
            var input = Console.ReadLine();
            if (input is null)
            {
                break;
            }

            switch (input.Trim())
            {
                case "":
                case "continue":
                case "c":
                    lastResult = session.Continue();
                    PrintPauseIfPaused(session);
                    break;

                case "step":
                case "s":
                    session.StepIn();
                    lastResult = vm.Resume();
                    PrintPauseIfPaused(session);
                    break;

                case "next":
                case "n":
                    session.StepOver();
                    lastResult = vm.Resume();
                    PrintPauseIfPaused(session);
                    break;

                case "out":
                case "o":
                    session.StepOut();
                    lastResult = vm.Resume();
                    PrintPauseIfPaused(session);
                    break;

                case "vars":
                case "locals":
                    foreach (var variable in session.InspectVariables())
                    {
                        Console.WriteLine("  " + variable);
                    }

                    break;

                case "statics":
                    foreach (var variable in session.InspectStatics())
                    {
                        Console.WriteLine("  " + variable);
                    }

                    break;

                case "bt":
                case "stack":
                    foreach (var frame in session.Current?.CallStack ?? Array.Empty<DebugFrameInfo>())
                    {
                        Console.WriteLine("  " + frame);
                    }

                    break;

                case "break":
                case "b":
                    PrintBreakpoints(session);
                    break;

                case "quit":
                case "q":
                    return 0;

                default:
                    Console.WriteLine("未知命令：'" + input + "'");
                    Console.WriteLine("可用：continue(c) / step(s) / next(n) / out(o) / vars / statics / bt / break / quit(q)");
                    break;
            }
        }

        PrintDiagnostics(lastResult.Diagnostics);
        return lastResult.Success ? 0 : 1;
    }

    private static void PrintPauseIfPaused(DebugSession session)
    {
        if (session.IsPaused && session.Current is { } state)
        {
            PrintPause(state);
        }
    }

    private static void PrintPause(DebugState state)
    {
        Console.WriteLine("暂停于 " + state.MethodName + "，源代码行 " + state.Line + "（" + state.Reason + "）");
        foreach (var variable in state.Variables)
        {
            Console.WriteLine("  " + variable);
        }
    }

    private static void PrintBreakpoints(DebugSession session)
    {
        foreach (var pair in session.Breakpoints)
        {
            foreach (var line in pair.Value)
            {
                Console.WriteLine("  " + pair.Key + ":" + line);
            }
        }
    }

    // ================================================================== 工具 ==================================================================

    private static void PrintDiagnostics(IEnumerable<Diagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            Console.Error.WriteLine(diagnostic.ToString());
        }
    }

    private static bool HasFlag(string[] args, string flag) =>
        args.Any(a => string.Equals(a, flag, StringComparison.Ordinal));

    private static string? GetOptionValue(string[] args, string option)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], option, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
