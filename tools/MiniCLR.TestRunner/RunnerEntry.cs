using System.Diagnostics;
using System.Text;

namespace MiniCLR.TestRunner;

/// <summary>
/// 运行器主流程：加载测试程序集 → 用 NUnit 执行 → 打印摘要 → 返回退出码。
///
/// 这是本沙箱里唯一可行的路径（进程内执行，不启动 testhost）：
/// testhost 启动时必然调用 Process.EnableRaisingEvents 监视父进程，而沙箱禁止该操作。
/// </summary>
internal static class RunnerEntry
{
    public static int Run(string[] args, CancellationToken ct)
    {
        var options = RunnerOptions.Parse(args);
        var assemblyPath = options.TestAssemblyPath;
        var stopwatch = Stopwatch.StartNew();

        TrySetUtf8Console();
        Console.WriteLine("MiniCLR.TestRunner - 受限沙箱下的 NUnit 测试运行器");
        Console.WriteLine("  测试程序集: " + assemblyPath);
        Console.WriteLine("  工作目录  : " + Path.GetDirectoryName(assemblyPath));

        if (!string.IsNullOrWhiteSpace(options.Filter))
        {
            Console.WriteLine("  过滤器    : 名称包含 \"" + options.Filter + "\"（不区分大小写）");
        }

        var results = new TestRunResultCollector(Console.Out);
        var diagnostics = new HostDiagnostics();

        Console.WriteLine();
        Console.WriteLine("开始运行测试...");

        // 看门狗：测试代码可能死循环/永久阻塞（NUnit 自身的 [Timeout] 不覆盖所有情况），
        // 这里用后台定时器兜底，超时直接强制退出，保证不会挂死。正常情况下不会触发。
        using var watchdogCancellation = new CancellationTokenSource();
        using var watchdog = new Timer(
            _ =>
            {
                Console.Error.WriteLine(
                    $"错误: 测试运行超过 {options.Timeout.TotalSeconds:0} 秒仍未结束，已强制终止。");
                RunnerHost.FlushConsole();
                Environment.Exit(ExitCodes.TestFailures);
            },
            null,
            options.Timeout,
            Timeout.InfiniteTimeSpan);

        try
        {
            NUnitRunner.Run(assemblyPath, options.Filter, results, diagnostics);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("错误: 测试运行被取消。");
            return ExitCodes.TestFailures;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误: 测试运行失败: " + RunnerHost.DescribeException(ex));
            return ExitCodes.RunnerError;
        }
        finally
        {
            watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            stopwatch.Stop();
        }

        watchdogCancellation.Cancel();

        return PrintSummary(results, options, stopwatch, diagnostics);
    }

    private static void TrySetUtf8Console()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch (Exception)
        {
            // 某些宿主不允许改编码，忽略。
        }
    }

    /// <summary>打印人类可读摘要并返回退出码。</summary>
    private static int PrintSummary(
        TestRunResultCollector results,
        RunnerOptions options,
        Stopwatch stopwatch,
        HostDiagnostics diagnostics)
    {
        var all = results.Results();

        var passed = 0;
        var skipped = 0;
        var failed = 0;
        var other = 0;
        var suiteFailures = 0;
        var problemReports = new List<CollectedTestResult>();

        foreach (var result in all)
        {
            if (result.IsSuite)
            {
                suiteFailures++;
                problemReports.Add(result);
            }
            else if (result.IsPassed)
            {
                passed++;
            }
            else if (result.IsSkipped)
            {
                skipped++;
            }
            else
            {
                if (result.Status == "Failed") failed++;
                else other++;

                if (!result.FailedInParent) problemReports.Add(result);
            }
        }

        Console.WriteLine();
        if (problemReports.Count > 0)
        {
            Console.WriteLine("失败详情:");
            Console.WriteLine("----------------------------------------");
            for (var i = 0; i < problemReports.Count; i++)
            {
                PrintFailure(i + 1, problemReports[i]);
            }

            Console.WriteLine("----------------------------------------");
        }

        if (options.Diagnose)
        {
            foreach (var result in all)
            {
                if (result.IsPassed && result.StandardOutput is { } output)
                {
                    Console.WriteLine($"  {result.Name} 的标准输出");
                    WriteIndented(output.TrimEnd('\n', '\r'));
                }
            }

            foreach (var line in diagnostics.Snapshot()) Console.Error.WriteLine(line);
        }

        var total = all.Count - suiteFailures;
        Console.WriteLine($"Passed: {passed}, Failed: {failed}, Skipped: {skipped}, Total: {total}");
        if (suiteFailures > 0) Console.WriteLine($"测试套件异常: {suiteFailures}");
        Console.WriteLine($"耗时: {stopwatch.Elapsed.TotalSeconds:0.00}s");

        if (total == 0 && suiteFailures == 0)
        {
            Console.WriteLine("运行状态: 没有测试被执行（检查 --filter、测试程序集是否包含 [Test]）。");
            return ExitCodes.TestFailures;
        }

        if (failed > 0 || other > 0 || suiteFailures > 0) return ExitCodes.TestFailures;

        return ExitCodes.Ok;
    }

    private static void PrintFailure(int index, CollectedTestResult failure)
    {
        Console.WriteLine($"{index}) {failure.Name}{(failure.IsSuite ? "（套件）" : "")}");

        if (failure.Status != "Failed")
        {
            Console.WriteLine($"   结果: {TestRunResultCollector.FormatOutcome(failure.Status)}");
        }

        if (!string.IsNullOrWhiteSpace(failure.Message))
        {
            Console.WriteLine("   消息:");
            WriteIndented(failure.Message);
        }

        if (!string.IsNullOrWhiteSpace(failure.StackTrace))
        {
            Console.WriteLine("   堆栈:");
            WriteIndented(failure.StackTrace);
        }

        if (!string.IsNullOrWhiteSpace(failure.StandardOutput))
        {
            Console.WriteLine("   标准输出:");
            WriteIndented(failure.StandardOutput.TrimEnd('\n', '\r'));
        }

        if (failure.Duration > TimeSpan.Zero)
        {
            Console.WriteLine($"   耗时: {failure.Duration.TotalMilliseconds:0} ms");
        }

        Console.WriteLine();
    }

    private static void WriteIndented(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            Console.WriteLine("     " + line);
        }
    }
}
