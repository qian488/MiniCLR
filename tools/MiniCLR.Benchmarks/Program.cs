using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using MiniCLR.Core;
using MiniCLR.Vm;

namespace MiniCLR.Benchmarks;

/// <summary>
/// MiniCLR 性能基准工具：编译并重复执行内置的 MiniCLR 源码场景，
/// 统计执行指令数、耗时、ns/指令与 M 指令/秒。
///
/// 用法：
///   dotnet MiniCLR.Benchmarks.dll [--runs N] [--quick] [--warmup N] [--no-jit] [--no-concurrent-gc]
/// </summary>
internal static class Program
{
    private const int DefaultRuns = 3;
    private const int DefaultWarmup = 1;

    private static int Main(string[] args)
    {
        var runs = DefaultRuns;
        var warmup = DefaultWarmup;
        var showHelp = false;
        var enableJit = true;
        var enableConcurrentGc = true;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--runs":
                    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out runs) || runs < 1)
                    {
                        Console.Error.WriteLine("错误：--runs 需要一个正整数参数。");
                        return 2;
                    }

                    i++;
                    break;

                case "--warmup":
                    if (i + 1 >= args.Length || !int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out warmup) || warmup < 0)
                    {
                        Console.Error.WriteLine("错误：--warmup 需要一个非负整数参数。");
                        return 2;
                    }

                    i++;
                    break;

                case "--quick":
                    // 快速模式：跳过预热、只正式运行 1 次。
                    warmup = 0;
                    runs = 1;
                    break;

                case "--no-jit":
                    enableJit = false;
                    break;

                case "--no-concurrent-gc":
                    enableConcurrentGc = false;
                    break;

                case "-h":
                case "--help":
                    showHelp = true;
                    break;

                default:
                    Console.Error.WriteLine("未知参数：" + args[i]);
                    Console.Error.WriteLine("用法：MiniCLR.Benchmarks [--runs N] [--quick] [--warmup N] [--no-jit] [--no-concurrent-gc] [--help]");
                    return 2;
            }
        }

        if (showHelp)
        {
            PrintUsage();
            return 0;
        }

        Console.WriteLine("MiniCLR 性能基准");
        Console.WriteLine(
            "环境：" + RuntimeInformation.FrameworkDescription +
            " | " + RuntimeInformation.OSDescription +
            " | " + RuntimeInformation.ProcessArchitecture +
            " | 逻辑处理器 " + Environment.ProcessorCount);
        Console.WriteLine(
            "配置：warmup=" + warmup.ToString(CultureInfo.InvariantCulture) +
            "，runs=" + runs.ToString(CultureInfo.InvariantCulture) +
            "，JIT=" + (enableJit ? "on" : "off") +
            "，concurrent-GC=" + (enableConcurrentGc ? "on" : "off") +
            " | 时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Console.WriteLine();

        var results = new List<BenchmarkResult>(ScenarioCatalog.All.Count);
        foreach (var scenario in ScenarioCatalog.All)
        {
            try
            {
                results.Add(RunScenario(scenario, warmup, runs, enableJit, enableConcurrentGc));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("场景 " + scenario.Name + " 执行失败：" + ex.Message);
                return 1;
            }
        }

        PrintTable(results);
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("MiniCLR 性能基准工具");
        Console.WriteLine("用法：dotnet MiniCLR.Benchmarks.dll [选项]");
        Console.WriteLine("  --runs N     每个场景正式计时 N 次（默认 " + DefaultRuns + "）");
        Console.WriteLine("  --warmup N   每个场景预热 N 次，不计入结果（默认 " + DefaultWarmup + "）");
        Console.WriteLine("  --quick      快速模式：warmup=0、runs=1");
        Console.WriteLine("  --no-jit     禁用 MiniCLR JIT");
        Console.WriteLine("  --no-concurrent-gc  使用同步标记和压缩");
        Console.WriteLine("  --help       显示本帮助");
        Console.WriteLine();
        Console.WriteLine("场景列表：");
        foreach (var scenario in ScenarioCatalog.All)
        {
            Console.WriteLine("  " + PadToWidth(scenario.Name, 14) + scenario.Description);
        }
    }

    /// <summary>按显示宽度右侧补空格（CJK 字符占 2 列）。</summary>
    private static string PadToWidth(string text, int width) =>
        text + new string(' ', Math.Max(0, width - DisplayWidth(text)));

    private static BenchmarkResult RunScenario(Scenario scenario, int warmup, int runs, bool enableJit, bool enableConcurrentGc)
    {
        var compileResult = Compiler.Compile(scenario.Source, "<benchmark:" + scenario.Name + ">");
        if (compileResult.Value is not { } program)
        {
            throw new InvalidOperationException(
                "编译失败：" + Environment.NewLine + string.Join(Environment.NewLine, compileResult.Diagnostics.Select(d => d.ToString())));
        }

        var image = ImageBuilder.Build(program);
        var options = new VirtualMachineOptions
        {
            Output = TextWriter.Null,
            MaxInstructions = enableJit ? 0 : 1_000_000_000L,
            EnableJit = enableJit,
            MaxCallDepth = 512,
            GcThresholdSlots = scenario.GcThresholdSlots ?? 64 * 1024,
            ConcurrentGcMinSlots = enableConcurrentGc ? scenario.ConcurrentGcMinSlots ?? 256 * 1024 : 0,
        };

        // 预热：同时验证程序输出，确保基准场景算的是预期的结果。
        for (var i = 0; i < warmup; i++)
        {
            ExecuteOnce(image, options, scenario, validateOutput: true);
        }

        var samples = new List<RunSample>(runs);
        for (var i = 0; i < runs; i++)
        {
            var sample = ExecuteOnce(image, options, scenario, validateOutput: true);
            samples.Add(sample);
        }

        // 指令数应当与输入无关、每次完全一致；以中位耗时对应的那次为准校验。
        var instructionCount = samples[0].Instructions;
        if (samples.Any(s => s.Instructions != instructionCount))
        {
            throw new InvalidOperationException("场景 " + scenario.Name + " 各次运行的指令数不一致。");
        }

        var times = samples.Select(s => s.ElapsedMs).OrderBy(x => x).ToArray();
        var medianMs = Percentile(times, 0.5);
        var averageMs = times.Average();
        var collectionCount = samples.Select(s => s.Collections).OrderBy(x => x).ToArray()[times.Length / 2];

        return new BenchmarkResult
        {
            Name = scenario.Name,
            Description = scenario.Description,
            Instructions = instructionCount,
            JitCalls = samples[0].JitCalls,
            JitBlocks = samples[0].JitBlocks,
            AverageMs = averageMs,
            MedianMs = medianMs,
            NanosecondsPerInstruction = medianMs * 1_000_000.0 / instructionCount,
            MillionInstructionsPerSecond = instructionCount / medianMs / 1_000.0,
            Collections = collectionCount,
            ConcurrentCollections = samples.Select(s => s.ConcurrentCollections).Order().ElementAt(times.Length / 2),
        };
    }

    private static RunSample ExecuteOnce(ExecutableImage image, VirtualMachineOptions options, Scenario scenario, bool validateOutput)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var vm = new VirtualMachine(image, options with { Output = output });

        var stopwatch = Stopwatch.StartNew();
        var result = vm.Run();
        stopwatch.Stop();

        if (!result.Success)
        {
            throw new InvalidOperationException(
                "运行失败：" + string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        }

        if (validateOutput)
        {
            var actual = output.ToString();
            if (!string.Equals(actual, scenario.ExpectedOutput, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "输出不符合预期：期望 [" + scenario.ExpectedOutput + "]，实际 [" + actual + "]。");
            }
        }

        return new RunSample
        {
            ElapsedMs = stopwatch.Elapsed.TotalMilliseconds,
            Instructions = result.InstructionsExecuted,
            JitCalls = result.JitCalls,
            JitBlocks = result.JitBlocks,
            Collections = result.CollectionCount,
            ConcurrentCollections = result.ConcurrentCollections,
        };
    }

    private static double Percentile(double[] sorted, double quantile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var position = (sorted.Length - 1) * quantile;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper)
        {
            return sorted[lower];
        }

        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    private static void PrintTable(IReadOnlyList<BenchmarkResult> results)
    {
        var headers = new[]
        {
            "场景", "指令数", "JIT 方法", "JIT 基本块", "平均耗时 ms", "中位耗时 ms", "ns/指令", "M 指令/秒", "GC 次数", "后台标记",
        };

        var rows = new List<string[]>(results.Count + 1) { headers };
        foreach (var result in results)
        {
            rows.Add(new[]
            {
                result.Name,
                result.Instructions.ToString("N0", CultureInfo.InvariantCulture),
                result.JitCalls.ToString("N0", CultureInfo.InvariantCulture),
                result.JitBlocks.ToString("N0", CultureInfo.InvariantCulture),
                result.AverageMs.ToString("F2", CultureInfo.InvariantCulture),
                result.MedianMs.ToString("F2", CultureInfo.InvariantCulture),
                result.NanosecondsPerInstruction.ToString("F1", CultureInfo.InvariantCulture),
                result.MillionInstructionsPerSecond.ToString("F2", CultureInfo.InvariantCulture),
                result.Collections.ToString(CultureInfo.InvariantCulture),
                result.ConcurrentCollections.ToString(CultureInfo.InvariantCulture),
            });
        }

        var widths = new int[headers.Length];
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                widths[i] = Math.Max(widths[i], DisplayWidth(row[i]));
            }
        }

        var separator = "+-" + string.Join("-+-", Enumerable.Range(0, widths.Length).Select(i => new string('-', widths[i]))) + "-+";
        Console.WriteLine(separator);
        printRow(headers);
        Console.WriteLine(separator);
        for (var r = 1; r < rows.Count; r++)
        {
            printRow(rows[r]);
        }

        Console.WriteLine(separator);

        Console.WriteLine();
        Console.WriteLine("说明：");
        foreach (var result in results)
        {
            Console.WriteLine("  " + PadToWidth(result.Name, 14) + result.Description);
        }

        Console.WriteLine();
        Console.WriteLine("注：ns/指令与 M 指令/秒按中位耗时计算；仅统计 VirtualMachine.Run() 执行时间，不含编译与映像构建。");

        void printRow(string[] row)
        {
            var builder = new StringBuilder("| ");
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(" | ");
                }

                builder.Append(row[i]);
                builder.Append(' ', widths[i] - DisplayWidth(row[i]));
            }

            builder.Append(" |");
            Console.WriteLine(builder.ToString());
        }
    }

    /// <summary>按终端显示宽度计算字符串宽度（CJK 字符按 2 列）。</summary>
    private static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var ch in text)
        {
            width += ch switch
            {
                >= '\u1100' and <= '\u115F' => 2,
                >= '\u2E80' and <= '\uA4CF' => 2,
                >= '\uAC00' and <= '\uD7A3' => 2,
                >= '\uF900' and <= '\uFAFF' => 2,
                >= '\uFE30' and <= '\uFE6F' => 2,
                >= '\uFF00' and <= '\uFF60' => 2,
                >= '\uFFE0' and <= '\uFFE6' => 2,
                _ => 1,
            };
        }

        return width;
    }

    private readonly record struct RunSample
    {
        public required double ElapsedMs { get; init; }

        public required long Instructions { get; init; }

        public required long JitCalls { get; init; }
        public required long JitBlocks { get; init; }

        public required int Collections { get; init; }
        public required int ConcurrentCollections { get; init; }
    }

    private sealed class BenchmarkResult
    {
        public required string Name { get; init; }

        public required string Description { get; init; }

        public required long Instructions { get; init; }

        public required long JitCalls { get; init; }
        public required long JitBlocks { get; init; }

        public required double AverageMs { get; init; }

        public required double MedianMs { get; init; }

        public required double NanosecondsPerInstruction { get; init; }

        public required double MillionInstructionsPerSecond { get; init; }

        public required int Collections { get; init; }
        public required int ConcurrentCollections { get; init; }
    }
}
