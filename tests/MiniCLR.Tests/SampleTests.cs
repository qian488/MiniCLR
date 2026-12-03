using System.Text.RegularExpressions;

namespace MiniCLR.Tests;

/// <summary>示例程序测试：samples/*.mc 必须全部编译、运行成功并产生预期输出。</summary>
[TestFixture]
public class SampleTests
{
    private static string SamplesDirectory
    {
        get
        {
            // 测试程序集输出目录下带有 samples 副本（见 csproj 的 None Include）。
            var local = Path.Combine(AppContext.BaseDirectory, "Samples");
            if (Directory.Exists(local))
            {
                return local;
            }

            // 回退：从源码树向上查找。
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, "samples");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new DirectoryNotFoundException("找不到 samples 目录。");
        }
    }

    private static IEnumerable<string> SampleFiles() =>
        Directory.GetFiles(SamplesDirectory, "*.mc").OrderBy(p => p, StringComparer.Ordinal);

    [Test]
    public void SamplesExist()
    {
        Assert.That(SampleFiles(), Is.Not.Empty);
    }

    [TestCase("readme.mc", "80")]
    public void SampleProducesExpectedOutput(string file, string expectedPrefix)
    {
        var path = Path.Combine(SamplesDirectory, file);
        Assert.That(File.Exists(path), Is.True, "找不到 " + path);

        var output = TestHost.Run(File.ReadAllText(path), path);

        Assert.That(output.Trim(), Does.StartWith(expectedPrefix));
    }

    [Test]
    public void AllSamplesCompileAndRun()
    {
        foreach (var file in SampleFiles())
        {
            var output = TestHost.Run(File.ReadAllText(file), file);
            Assert.That(output, Is.Not.Empty, Path.GetFileName(file) + " 没有任何输出");
        }
    }

    [Test]
    public void BasicsSampleShowsArithmeticAndLoops()
    {
        var path = Path.Combine(SamplesDirectory, "basics.mc");
        var output = TestHost.Run(File.ReadAllText(path), path);

        Assert.That(output, Does.Contain("a + b = 10"));
        Assert.That(output, Does.Contain("0..9 之和 = 45"));
    }

    [Test]
    public void RecursionSampleComputesFactorialAndFibonacci()
    {
        var path = Path.Combine(SamplesDirectory, "recursion.mc");
        var output = TestHost.Run(File.ReadAllText(path), path);

        Assert.That(output, Does.Contain("5! = 120"));
        Assert.That(output, Does.Contain("0 1 1 2 3 5 8 13 21 34"));
    }

    [Test]
    public void ObjectOrientedSampleUsesVirtualDispatch()
    {
        var path = Path.Combine(SamplesDirectory, "oop.mc");
        var output = TestHost.Run(File.ReadAllText(path), path);

        Assert.That(output, Does.Contain("矩形周长 = 14"));
        Assert.That(output, Does.Contain("面积 = 12"));
    }

    [Test]
    public void ExceptionSampleCatchesAllThreeKinds()
    {
        var path = Path.Combine(SamplesDirectory, "exceptions.mc");
        var output = TestHost.Run(File.ReadAllText(path), path);

        Assert.That(output, Does.Contain("捕获异常：余额不足"));
        Assert.That(output, Does.Contain("捕获数组越界"));
        Assert.That(output, Does.Contain("捕获除以零"));
    }

    [Test]
    public void NoMojibakeInSampleOutput()
    {
        // 防止编码问题让中文输出变成乱码（典型表现是出现问号或替换字符）。
        foreach (var file in SampleFiles())
        {
            var output = TestHost.Run(File.ReadAllText(file), file);
            Assert.That(output, Does.Not.Contain('\uFFFD'), Path.GetFileName(file) + " 输出含替换字符");
            Assert.That(output, Does.Not.Match(new Regex(@"\?\?+")), Path.GetFileName(file) + " 输出含连续问号");
        }
    }
}
