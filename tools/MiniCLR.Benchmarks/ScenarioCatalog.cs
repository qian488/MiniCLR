namespace MiniCLR.Benchmarks;

/// <summary>单个基准场景的定义。</summary>
internal sealed record Scenario
{
    /// <summary>场景名（命令行与表格中展示的唯一标识）。</summary>
    public required string Name { get; init; }

    /// <summary>场景说明。</summary>
    public required string Description { get; init; }

    /// <summary>MiniCLR 源码。</summary>
    public required string Source { get; init; }

    /// <summary>期望的标准输出（每次运行都校验，防止测到错误实现）。</summary>
    public required string ExpectedOutput { get; init; }

    /// <summary>GC 自动触发阈值（槽位）；为 null 时使用虚拟机默认值 64K。</summary>
    public int? GcThresholdSlots { get; init; }

    public int? ConcurrentGcMinSlots { get; init; }
}

/// <summary>内置基准场景集合。</summary>
internal static class ScenarioCatalog
{
    /// <summary>按固定顺序排列的全部场景。</summary>
    public static IReadOnlyList<Scenario> All { get; } = new[]
    {
        new Scenario
        {
            Name = "int-loop",
            Description = "整数循环：100 万次累加（含取模运算）",
            Source = """
                int sum = 0;
                for (int i = 0; i < 1000000; i++)
                {
                    sum = sum + (i % 1000);
                }
                print(sum);
                """,
            ExpectedOutput = "499500000",
        },
        new Scenario
        {
            Name = "scalar-method",
            Description = "标量方法：循环中使用条件分支和整数位运算",
            Source = """
                int Sum(int count) {
                    int sum = 0;
                    for (int i = 0; i < count; i++) {
                        sum += (i & 1) == 0 ? i & 7 : i & 15;
                    }
                    return sum;
                }
                print(Sum(1000000));
                """,
            ExpectedOutput = "5500000",
        },
        new Scenario
        {
            Name = "float-method",
            Description = "浮点方法：循环中分支累加两个双槽浮点值",
            Source = """
                float Sum(int count, float weight) {
                    float sum = 0.0;
                    for (int i = 0; i < count; i++) {
                        sum += (i & 1) == 0 ? weight : weight * 2.0;
                    }
                    return sum;
                }
                print(Sum(1000000, 0.5));
                """,
            ExpectedOutput = "750000",
        },
        new Scenario
        {
            Name = "fib-recursion",
            Description = "递归调用：朴素 Fib(24)，约 15 万次方法调用",
            Source = """
                class Fib
                {
                    static int Calc(int n)
                    {
                        if (n < 2)
                        {
                            return n;
                        }
                        return Calc(n - 1) + Calc(n - 2);
                    }
                }
                print(Fib.Calc(24));
                """,
            ExpectedOutput = "46368",
        },
        new Scenario
        {
            Name = "array-walk",
            Description = "数组分配 + 遍历：int[50000] 写入后 foreach 求和（不触发 GC）",
            Source = """
                int[] data = new int[50000];
                for (int i = 0; i < 50000; i++)
                {
                    data[i] = i % 97;
                }
                int sum = 0;
                foreach (int value in data)
                {
                    sum += value;
                }
                print(sum);
                """,
            ExpectedOutput = "2398830",
        },
        new Scenario
        {
            Name = "object-alloc",
            Description = "对象分配：5000 个含 2 字段的对象，调用实例方法（默认阈值，不触发 GC）",
            Source = """
                class Point
                {
                    int x;
                    int y;
                    Point(int a, int b)
                    {
                        x = a;
                        y = b;
                    }
                    int Sum()
                    {
                        return x + y;
                    }
                }
                int total = 0;
                for (int i = 0; i < 5000; i++)
                {
                    Point p = new Point(i % 100, i % 50);
                    total = total + p.Sum();
                }
                print(total);
                """,
            ExpectedOutput = "370000",
        },
        new Scenario
        {
            Name = "gc-stress",
            Description = "GC 压力：GcThresholdSlots=256，循环分配 5000 个 int[16] 并保留一个长期存活数组",
            Source = """
                int[] keep = new int[4];
                keep[2] = 77;
                int total = 0;
                for (int i = 0; i < 5000; i++)
                {
                    int[] t = new int[16];
                    t[0] = i % 100;
                    total = total + t[0];
                }
                print(keep[2] * 1000000 + total);
                """,
            ExpectedOutput = "77247500",
            GcThresholdSlots = 256,
        },
        new Scenario
        {
            Name = "gc-concurrent",
            Description = "后台标记：持有数组和子对象，同时替换引用并丢弃间隙对象",
            Source = """
                class Node { int value; Node(int n) { value = n; } }
                Node[] live = new Node[4000];
                for (int i = 0; i < live.Length; i++) live[i] = new Node(i);
                for (int i = 0; i < 40000; i++) {
                    int[] waste = new int[12];
                    live[i % live.Length] = new Node(i);
                }
                print(live[0].value, ",", live[3999].value);
                """,
            ExpectedOutput = "36000,39999",
            GcThresholdSlots = 8192,
            ConcurrentGcMinSlots = 8192,
        },
    };
}
