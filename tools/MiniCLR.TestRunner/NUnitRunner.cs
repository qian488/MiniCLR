using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using NUnit.Framework.Api;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace MiniCLR.TestRunner;

/// <summary>
/// 自研的最小 NUnit 运行器（进程内执行，不依赖 testhost）。
///
/// 为什么不用 testhost：testhost 启动时必然调用 Process.EnableRaisingEvents 监视父进程，
/// 而本沙箱禁止该操作（Win32 error 5），因此任何 testhost 子进程方案都会当场崩溃。
///
/// 这里直接用 NUnit 4 的 public API：
///   NUnitTestAssemblyRunner(new DefaultTestAssemblyBuilder()).Load(Assembly, settings) → Run(ITestListener, ITestFilter)
/// 通过 <see cref="ITestListener.TestFinished"/> 收集每个用例的结果。
/// </summary>
internal static class NUnitRunner
{
    /// <summary>运行所有测试，结果写入 <paramref name="results"/>。</summary>
    public static void Run(string assemblyPath, TestRunResultCollector results, HostDiagnostics diagnostics)
    {
        var assemblyDir = Path.GetDirectoryName(assemblyPath)!;
        var loader = new TestAssemblyLoader(assemblyPath, assemblyDir);
        var testAssembly = loader.LoadTestAssembly();

        diagnostics.Add("[nunit] framework=" + typeof(TestFilter).Assembly.Location);
        diagnostics.Add("[nunit] test assembly=" + testAssembly.Location);

        Console.WriteLine("  NUnit     : " + typeof(TestFilter).Assembly.GetName().Version +
                          "（" + Path.GetFileName(typeof(TestFilter).Assembly.Location) + "）");
        Console.WriteLine("  已加载    : " + testAssembly.GetName().Name + " " + testAssembly.GetName().Version);

        var runner = new NUnitTestAssemblyRunner(new DefaultTestAssemblyBuilder());
        var loadSettings = new Dictionary<string, object>
        {
            ["WorkDirectory"] = assemblyDir,
            ["LoadingAssembly"] = assemblyPath,
        };

        runner.Load(testAssembly, loadSettings);
        Console.WriteLine("  发现测试  : " + runner.CountTestCases(TestFilter.Empty) + " 个");

        var listener = new CollectingListener(results, Console.Out);
        var stopwatch = Stopwatch.StartNew();
        var runResult = runner.Run(listener, TestFilter.Empty);
        stopwatch.Stop();

        listener.TestRunResult = runResult;
        diagnostics.Add("[nunit] run complete in " + stopwatch.ElapsedMilliseconds + " ms");
        Console.WriteLine($"  NUnit 耗时: {stopwatch.Elapsed.TotalSeconds:0.00}s");
    }

    /// <summary>用独立的 <see cref="AssemblyLoadContext"/> 加载测试程序集及其依赖。</summary>
    private sealed class TestAssemblyLoader
    {
        private readonly AssemblyDependencyResolver? _resolver;
        private readonly string _assemblyDir;
        private readonly string _assemblyPath;
        private readonly AssemblyLoadContext _context = new("MiniCLR.Tests");

        public TestAssemblyLoader(string assemblyPath, string assemblyDir)
        {
            _assemblyPath = assemblyPath;
            _assemblyDir = assemblyDir;

            try
            {
                _resolver = new AssemblyDependencyResolver(assemblyPath);
            }
            catch (Exception)
            {
                _resolver = null;
            }

            _context.Resolving += OnResolving;
        }

        public Assembly LoadTestAssembly()
        {
            var name = AssemblyName.GetAssemblyName(_assemblyPath);

            // 宿主已加载同名程序集时优先复用（例如 NUnit 框架自身），否则在独立 ALC 中加载。
            var loaded = AssemblyLoadContext.Default.Assemblies
                .FirstOrDefault(a => a.GetName().FullName == name.FullName);
            return loaded ?? _context.LoadFromAssemblyPath(Path.GetFullPath(_assemblyPath));
        }

        private Assembly? OnResolving(AssemblyLoadContext context, AssemblyName name)
        {
            // 1) 复用宿主已加载的同名程序集：保证 NUnit 类型身份一致（否则断言/特性会失效）。
            var loaded = AssemblyLoadContext.Default.Assemblies
                .FirstOrDefault(a => string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase));
            if (loaded is not null) return loaded;

            // 2) 按测试程序集的 deps.json 解析。
            try
            {
                var resolved = _resolver?.ResolveAssemblyToPath(name);
                if (resolved is not null && File.Exists(resolved)) return context.LoadFromAssemblyPath(resolved);
            }
            catch (Exception)
            {
                // 回退到目录探测。
            }

            // 3) 测试 DLL 同目录探测。
            if (name.Name is null) return null;
            var candidate = Path.Combine(_assemblyDir, name.Name + ".dll");
            return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
        }
    }
}

/// <summary>收集 NUnit 用例结果并转交 <see cref="TestRunResultCollector"/>。</summary>
internal sealed class CollectingListener(TestRunResultCollector results, TextWriter output)
    : ITestListener
{
    public ITestResult? TestRunResult { get; set; }

    public void TestStarted(ITest test)
    {
    }

    public void TestFinished(ITestResult result)
    {
        // 只关心离散的测试用例；套件/容器的聚合结果不计入。
        if (result.Test.IsSuite) return;

        var name = string.IsNullOrWhiteSpace(result.Test?.FullName)
            ? result.Test?.Name ?? "<unknown test>"
            : result.Test.FullName!;

        if (!results.MatchesFilter(name)) return;

        results.Record(result);
    }

    public void TestOutput(TestOutput testOutput)
    {
        foreach (var line in testOutput.Text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length > 0) output.WriteLine("    [out] " + line);
        }
    }

    public void SendMessage(TestMessage message)
    {
        if (message is null) return;
        var text = message.ToString();
        if (!string.IsNullOrWhiteSpace(text)) output.WriteLine("    [msg] " + text);
    }

    /// <summary>把 NUnit 的 ResultState 归一成摘要使用的状态名。</summary>
    public static string StatusOf(ResultState state) => state.Status switch
    {
        TestStatus.Passed => "Passed",
        TestStatus.Failed => "Failed",
        TestStatus.Skipped => "Skipped",
        TestStatus.Inconclusive => "Inconclusive",
        TestStatus.Warning => "Warning",
        _ => state.Label is { Length: > 0 } label ? label : state.Status.ToString(),
    };
}
