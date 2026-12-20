using MiniCLR.Core;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class QueryTests
{
    [Test]
    public void QueriesCaptureTheSourceOnceAndDeferSelectorsUntilEnumeration()
    {
        var output = TestHost.Run("""
            int[] Data() {
                print("source;");
                int[] values = new int[3];
                values[0] = 1; values[1] = 3; values[2] = 4;
                return values;
            }
            int Project(int x) { print("project;"); return x * 3; }
            int limit = 3;
            var query = from x in Data() where x >= limit select Project(x);
            print("created;");
            limit = 4;
            foreach (var value in query) { print(value, ";"); }
            limit = 3;
            int[] repeated = query.ToArray();
            print(repeated[0], ",", repeated[1]);
            """);
        Assert.That(output, Is.EqualTo("source;created;project;12;project;project;9,12"));
    }

    [Test]
    public void NestedFromLetAndContinuationComposeWithExplicitRangeTypes()
    {
        var output = TestHost.Run("""
            var query = from int a in "AB"
                        from b in "12"
                        let s = a + b
                        where s > 114
                        select s into sum
                        where sum < 116
                        select sum;
            foreach (var value in query) print(value);
            """);
        Assert.That(output, Is.EqualTo("115115"));
    }

    [Test]
    public void BreakingAQueryStopsSourceAndProjectionAndKeepsFinallyBehavior()
    {
        var output = TestHost.Run("""
            int Project(char value) { print(value); return 1; }
            var query = from value in "abc" select Project(value) into count where count > 0 select count;
            foreach (float value in query) {
                try { print(value); break; } finally { print("!"); }
            }
            foreach (var value in query) { print(value); if (value > 0) break; }
            """);
        Assert.That(output, Is.EqualTo("a1!a1"));
    }

    [Test]
    public void JoinDefersItsRightSourceAndFindsACommonKeyType()
    {
        var output = TestHost.Run("""
            string[] Right() { print("right;"); return new string[1]; }
            var empty = from x in new string[1] where x != null join y in Right() on x equals y select x;
            print(empty.ToArray().Length);
            var nulls = from x in new string[1] join y in Right() on x equals y select x;
            print(nulls.ToArray().Length);
            int[] ints = new int[1]; ints[0] = 1;
            float[] floats = new float[1]; floats[0] = 1.0;
            var matched = from x in ints join y in floats on x equals y select 42;
            foreach (var value in matched) print(value);
            """);
        Assert.That(output, Is.EqualTo("0right;042"));
    }

    [Test]
    public void SuspendedQueryCursorSurvivesCollectionDuringAsyncForeach()
    {
        var output = TestHost.Run("""
            async Task Work() {
                var query = from character in "ab" select $"[{character}]";
                foreach (var value in query) {
                    await Task.Yield();
                    for (int i = 0; i < 3000; i++) { int[] garbage = new int[32]; }
                    print(value);
                }
            }
            await Work();
            """);
        Assert.That(output, Is.EqualTo("[a][b]"));
    }

    [Test]
    public void OrderingComputesKeysOnceAndKeepsStableTies()
    {
        var output = TestHost.Run("""
            string[] values = new string[5];
            values[0] = "b2"; values[1] = "a1"; values[2] = "a2"; values[3] = "a2"; values[4] = "b1";
            int keyCalls = 0;
            var query = from s in values let key = keyCalls++
                        orderby s.Substring(0, 1), s[1] descending
                        select $"{s}:{key};";
            foreach (string result in query) print(result);
            print(keyCalls);
            """);
        Assert.That(output, Is.EqualTo("a2:2;a2:3;a1:1;b2:0;b1:4;5"));
    }

    [Test]
    public void JoinAndGroupJoinMatchKeysInSourceOrder()
    {
        var output = TestHost.Run("""
            var query = from x in "abb" join y in "bBa" on x equals y select $"{x}{y}";
            foreach (var value in query) print(value);
            var groups = from x in "xc" join y in "cc" on x equals y into matches select matches.Length;
            foreach (var count in groups) print(count);
            """);
        Assert.That(output, Is.EqualTo("aabbbb02"));
    }

    [Test]
    public void GroupingUsesValueEqualityAndSupportsGroupEnumerationAndContinuation()
    {
        var output = TestHost.Run("""
            string[] values = new string[4];
            values[0] = "b2"; values[1] = "a1"; values[2] = "b3"; values[3] = "a4";
            var groups = from value in values group value[1] by value.Substring(0, 1);
            foreach (var group in groups) {
                print(group.Key);
                foreach (var item in group) print(item);
            }
            var sizes = from value in values group value by value[0] into g select g.Values.Length;
            foreach (var size in sizes) print(size);
            """);
        Assert.That(output, Is.EqualTo("b23a1422"));
    }

    [Test]
    public void QueryKeepsWideNestedReferencesAliveThroughCollection()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            struct Item { string label; float count; }
            Item[] items = new Item[4];
            for (int i = 0; i < items.Length; i++) items[i] = new Item($"item{i}", i + 0.5);
            var query = from item in items orderby item.count descending select item;
            for (int i = 0; i < 25; i++) { int[] discarded = new int[10]; }
            foreach (var item in query) print(item.label, item.count);
            """));
        using var output = new StringWriter();
        var execution = new VirtualMachine(image, new VirtualMachineOptions { Output = output, GcThresholdSlots = 8 }).Run();
        Assert.That(execution.Success, Is.True, execution.ErrorMessage);
        Assert.That(execution.CollectionCount, Is.GreaterThan(1));
        Assert.That(output.ToString(), Is.EqualTo("item33.5item22.5item11.5item00.5"));
    }

    [TestCase("var q = from x in 2 select x;")]
    [TestCase("int[] values = new int[0]; var q = from x in values where x select x;")]
    [TestCase("var q = from x in \"abc\" let x = 1 select x;")]
    [TestCase("var q = from x in \"abc\" select x into y select x;")]
    public void InvalidQueryClausesGiveDiagnostics(string source)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics, Is.Not.Empty);
    }
}
