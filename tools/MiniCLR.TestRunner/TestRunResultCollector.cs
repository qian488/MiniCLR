using NUnit.Framework.Interfaces;

namespace MiniCLR.TestRunner;

/// <summary>一条测试结果的统一视图。</summary>
internal sealed class CollectedTestResult
{
    public required string Name { get; init; }

    /// <summary>Passed / Failed / Skipped / Inconclusive / Warning / ...</summary>
    public required string Status { get; init; }

    public string? Message { get; init; }
    public string? StackTrace { get; init; }
    public TimeSpan Duration { get; init; }
    public string? StandardOutput { get; init; }

    public bool IsPassed => Status == "Passed";
    public bool IsSkipped => Status == "Skipped";
    public bool IsFailed => !IsPassed && !IsSkipped;
}

/// <summary>收集并整理 NUnit 测试结果。</summary>
internal sealed class TestRunResultCollector(string? filter, TextWriter liveOut)
{
    private readonly string? _filter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
    private readonly object _gate = new();
    private readonly List<CollectedTestResult> _results = new();

    public bool MatchesFilter(string name)
        => _filter is null || name.Contains(_filter, StringComparison.OrdinalIgnoreCase);

    /// <summary>记录一条 NUnit 测试结果（由 <see cref="CollectingListener"/> 调用）。</summary>
    public void Record(ITestResult result)
    {
        var test = result.Test;
        var name = string.IsNullOrWhiteSpace(test?.FullName) ? test?.Name ?? "<unknown test>" : test.FullName;
        if (!MatchesFilter(name)) return;

        var status = CollectingListener.StatusOf(result.ResultState);

        lock (_gate)
        {
            _results.Add(new CollectedTestResult
            {
                Name = name,
                Status = status,
                Message = string.IsNullOrWhiteSpace(result.Message) ? null : result.Message,
                StackTrace = string.IsNullOrWhiteSpace(result.StackTrace) ? null : result.StackTrace,
                Duration = TimeSpan.FromSeconds(result.Duration),
                StandardOutput = string.IsNullOrWhiteSpace(result.Output) ? null : result.Output,
            });
        }

        if (status == "Passed") return;

        try
        {
            liveOut.WriteLine($"  {status,-12} {name}");
        }
        catch (Exception)
        {
            // 输出失败不影响测试结果。
        }
    }

    /// <summary>去重后的结果（同名用例只保留第一次出现），按名称排序。</summary>
    public IReadOnlyList<CollectedTestResult> Results()
    {
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<CollectedTestResult>(_results.Count);
            foreach (var result in _results)
            {
                if (seen.Add(result.Name)) list.Add(result);
            }

            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return list;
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
