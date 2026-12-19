using System.Globalization;
using System.Text;

namespace MiniCLR.TestRunner;

/// <summary>
/// MiniCLR.TestRunner —— 在受限沙箱里运行 NUnit 测试（等价于 `dotnet test`）。
///
/// 为什么不用 `dotnet test`：标准 `dotnet test` 会启动 testhost 子进程，而 testhost 启动时
/// （DefaultEngineInvoker.SetParentProcessExitCallback → ProcessHelper.SetExitCallback）
/// 必然对父进程执行 <see cref="System.Diagnostics.Process.EnableRaisingEvents"/> = true，
/// 本沙箱禁止该操作（实测即使作用于 testhost 自己的进程也是 Win32 error 5），testhost 会当场崩溃。
///
/// 因此本运行器改为「自研最小 NUnit runner」：直接在运行器进程内加载测试程序集，
/// 用 NUnit 4 的 public API（NUnitTestAssemblyRunner）执行并收集结果。
/// 详见 <see cref="NUnitRunner"/>。
///
/// 退出码：0 = 全部通过；1 = 有失败/未决，或无测试可运行；2 = 运行器自身异常。
/// </summary>
internal static class RunnerHost
{
    /// <summary>用户没给参数或给了 --help 时打印的说明。</summary>
    internal const string UsageText =
        """
        用法:
          MiniCLR.TestRunner <测试程序集.dll> [选项]

        选项:
          --filter <子串>        只运行测试全名（FullName）包含该子串的测试（不区分大小写）
          --timeout <秒>         看门狗：超过该时长仍未跑完则强制结束并返回 1（默认 120）
          --diagnose             显示通过用例的输出，并将运行器诊断信息写入 stderr
          -h, --help             显示本帮助

        退出码:
          0 = 全部通过
          1 = 有失败/未决，或没有测试被执行（含 --filter 无匹配）
          2 = 运行器自身异常（参数错误、测试程序集加载失败等）
        """;

    public static void Main(string[] args)
    {
        int exitCode;
        try
        {
            exitCode = RunnerEntry.Run(args, CancellationToken.None);
        }
        catch (UsageException ex)
        {
            if (ex.IsHelpRequest)
            {
                Console.WriteLine(UsageText);
                exitCode = ExitCodes.Ok;
            }
            else
            {
                Console.Error.WriteLine("错误: " + ex.Message);
                Console.Error.WriteLine();
                Console.WriteLine(UsageText);
                exitCode = ExitCodes.RunnerError;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("运行器内部错误: " + DescribeException(ex));
            exitCode = ExitCodes.RunnerError;
        }

        FlushConsole();

        // 显式退出：测试代码可能留下后台线程/句柄，不能让进程卡住。
        Environment.Exit(exitCode);
    }

    internal static void FlushConsole()
    {
        try
        {
            Console.Out.Flush();
            Console.Error.Flush();
        }
        catch (Exception)
        {
            // 忽略
        }
    }

    internal static string DescribeException(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (sb.Length > 0) sb.Append(" ---> ");
            sb.Append(e.GetType().FullName).Append(": ").Append(e.Message);
        }

        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine().Append(ex.StackTrace);
        }

        return sb.ToString();
    }
}

/// <summary>退出码约定。</summary>
internal static class ExitCodes
{
    /// <summary>全部通过。</summary>
    public const int Ok = 0;

    /// <summary>有失败/未决，或没有测试被执行。</summary>
    public const int TestFailures = 1;

    /// <summary>运行器自身异常（参数错误、程序集加载失败等）。</summary>
    public const int RunnerError = 2;
}

/// <summary>命令行用法错误（退出码 2，并打印帮助）。</summary>
internal sealed class UsageException(string message, bool isHelpRequest = false) : Exception(message)
{
    /// <summary>true 表示用户主动请求帮助（--help），应打印用法并返回退出码 0。</summary>
    public bool IsHelpRequest { get; } = isHelpRequest;
}

/// <summary>解析后的命令行参数。</summary>
internal sealed class RunnerOptions
{
    public string TestAssemblyPath { get; private set; } = string.Empty;
    public string? Filter { get; private set; }
    public TimeSpan Timeout { get; private set; } = TimeSpan.FromSeconds(120);
    public bool Diagnose { get; private set; }

    public static RunnerOptions Parse(string[] args)
    {
        var o = new RunnerOptions();
        var positional = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "-h":
                case "--help":
                case "/?":
                    throw new UsageException(string.Empty, isHelpRequest: true);
                case "--filter":
                case "--where":
                    o.Filter = TakeValue(args, ref i, a);
                    break;
                case "--timeout":
                    {
                        var v = TakeValue(args, ref i, a);
                        if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                            seconds <= 0)
                        {
                            throw new UsageException($"--timeout 需要一个正数（秒），实际收到 '{v}'。");
                        }

                        o.Timeout = TimeSpan.FromSeconds(seconds);
                        break;
                    }
                case "--diagnose":
                    o.Diagnose = true;
                    break;
                default:
                    if (a.StartsWith('-') && a.Length > 1)
                    {
                        throw new UsageException($"未知选项 '{a}'。");
                    }

                    positional.Add(a);
                    break;
            }
        }

        if (positional.Count == 0) throw new UsageException("缺少测试程序集路径。");
        if (positional.Count > 1)
        {
            throw new UsageException("只接受一个测试程序集路径，但收到: " + string.Join(", ", positional));
        }

        o.TestAssemblyPath = Path.GetFullPath(positional[0]);
        if (!File.Exists(o.TestAssemblyPath))
        {
            throw new UsageException($"测试程序集不存在: {o.TestAssemblyPath}");
        }

        if (!string.IsNullOrEmpty(o.Filter))
        {
            o.Filter = o.Filter.Trim();
            if (o.Filter.Length == 0) o.Filter = null;
        }

        return o;
    }

    private static string TakeValue(string[] args, ref int i, string option)
    {
        if (i + 1 >= args.Length) throw new UsageException($"选项 {option} 缺少参数值。");
        return args[++i];
    }
}

/// <summary>收集运行期诊断信息（--diagnose 时输出到 stderr）。</summary>
internal sealed class HostDiagnostics
{
    private readonly object _gate = new();
    private readonly List<string> _lines = new();

    public bool Verbose { get; init; }

    public void Add(string line)
    {
        lock (_gate)
        {
            _lines.Add(line);
            if (_lines.Count > 2000) _lines.RemoveRange(0, 500);
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate) return _lines.ToArray();
    }
}
