using NUnit.Framework.Interfaces;

namespace MiniCLR.TestRunner;

/// <summary>一条测试结果的统一视图。</summary>
internal sealed class CollectedTestResult
{
    public required string Name { get; init; }

    /// <summary>Passed / Failed / Skipped / Inconclusive / Warning / ...</summary>
    public required string Status { get; init; }
    public required bool IsSuite { get; init; }
    public required bool FailedInParent { get; init; }

    public string? Message { get; init; }
    public string? StackTrace { get; init; }
    public TimeSpan Duration { get; init; }
    public string? StandardOutput { get; init; }

    public bool IsPassed => Status == "Passed";
    public bool IsSkipped => Status == "Skipped";
}

/// <summary>收集并整理 NUnit 测试结果。</summary>
internal sealed class TestRunResultCollector(TextWriter liveOut)
{
    private readonly object _gate = new();
    private readonly List<CollectedTestResult> _results = new();

    /// <summary>记录一条 NUnit 测试结果（由 <see cref="CollectingListener"/> 调用）。</summary>
    public void Record(ITestResult result)
    {
        var name = result.FullName;
        var status = CollectingListener.StatusOf(result.ResultState);
        var failedInParent = result.ResultState.Site == FailureSite.Parent;

        lock (_gate)
        {
            _results.Add(new CollectedTestResult
            {
                Name = name,
                Status = status,
                IsSuite = result.Test.IsSuite,
                FailedInParent = failedInParent,
                Message = string.IsNullOrWhiteSpace(result.Message) ? null : result.Message,
                StackTrace = string.IsNullOrWhiteSpace(result.StackTrace) ? null : result.StackTrace,
                Duration = TimeSpan.FromSeconds(result.Duration),
                StandardOutput = string.IsNullOrWhiteSpace(result.Output) ? null : result.Output,
            });
        }

        if (status == "Passed" || failedInParent) return;

        try
        {
            liveOut.WriteLine($"  {status,-12} {name}{(result.Test.IsSuite ? "（套件）" : "")}");
        }
        catch (Exception)
        {
            // 输出失败不影响测试结果。
        }
    }

    /// <summary>按名称排序的结果。</summary>
    public IReadOnlyList<CollectedTestResult> Results()
    {
        lock (_gate)
        {
            var results = _results.ToArray();
            Array.Sort(results, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            return results;
        }
    }

    public static string FormatOutcome(string status) => status switch
    {
        "Passed" => "已通过",
        "Failed" => "失败",
        "Skipped" => "已跳过",
        "Inconclusive" => "未决",
        "Warning" => "警告",
        _ => status,
    };
}
