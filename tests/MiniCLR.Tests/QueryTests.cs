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
    public void LookupKeepsNullGroupsAndSkipsNullJoinMatches()
    {
        var output = TestHost.Run("""
            string[] keys = new string[4]; keys[1] = "x"; keys[3] = "x";
            var grouped = from key in keys group 1 by key into g select $"{g.Key}:{g.Values.Length};";
            foreach (var group in grouped) print(group);
            var joined = from key in keys join value in keys on key equals value into matches select matches.Length;
            foreach (var count in joined) print(count);
            var nullLiteral = from key in keys join value in keys on null equals value select value;
            print(nullLiteral.ToArray().Length);
            """);

        Assert.That(output, Is.EqualTo("null:2;x:2;02020"));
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
    public void HashLookupsTreatAllNaNsAsEqualAndNormalizeSignedZero()
    {
        var output = TestHost.Run("""
            float big = 1.0e308;
            float infinity = big * big;
            float nan = infinity - infinity;
            float[] keys = new float[5];
            keys[0] = -0.0; keys[1] = nan; keys[2] = 1.0; keys[3] = 0.0; keys[4] = -nan;
            var groups = from key in keys group key by key into g select g.Values.Length;
            foreach (var count in groups) print(count);
            float[] wanted = new float[2]; wanted[0] = -nan; wanted[1] = 0.0;
            var joined = from key in wanted join match in keys on key equals match into items select items.Length;
            foreach (var count in joined) print(count);
            """);

        Assert.That(output, Is.EqualTo("22122"));
    }

    [TestCase(0)]
    [TestCase(1)]
    public void HashLookupRetainsNestedStructKeysAndValuesAcrossCollections(int concurrentGcMinSlots)
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            struct Detail { string text; float rank; }
            struct Key { int id; Detail detail; }
            struct Item { Key key; string label; }
            Item[] items = new Item[48];
            for (int i = 0; i < items.Length; i++) {
                int id = i % 12;
                items[i] = new Item(new Key(id, new Detail($"key{id}", id + 0.5)), $"item{i}");
            }
            var buckets = from item in items group item by item.key;
            var matches = from g in buckets join item in items on g.Key equals item.key select item.label;
            int count = 0;
            foreach (var item in matches) {
                if (count == 0 || count == 3 || count == 47) print(item, ";");
                count++;
                int[] discarded = new int[24];
            }
            print(count);
            """));
        using var output = new StringWriter();
        var execution = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = output, GcThresholdSlots = 8, ConcurrentGcMinSlots = concurrentGcMinSlots,
        }).Run();

        Assert.That(execution.Success, Is.True, execution.ErrorMessage);
        Assert.That(execution.CollectionCount, Is.Positive);
        if (concurrentGcMinSlots > 0) Assert.That(execution.ConcurrentCollections, Is.Positive);
        Assert.That(output.ToString(), Is.EqualTo("item0;item36;item47;48"));
    }

    [Test]
    public void LargeDistinctHashLookupsFinishWithinALinearInstructionBudget()
    {
        var (vm, output, execution) = TestHost.RunWithVm("""
            int[] values = new int[2000];
            for (int i = 0; i < values.Length; i++) values[i] = i;
            var grouped = from value in values group value by value;
            var joined = from g in grouped join value in values on g.Key equals value select value;
            int count = 0;
            int sum = 0;
            foreach (int value in joined) { count++; sum += value; }
            print(count, ":", sum);
            """);

        Assert.That(execution.Success, Is.True, execution.ErrorMessage);
        Assert.That(vm.InstructionCount, Is.LessThan(1_500_000));
        Assert.That(output, Is.EqualTo("2000:1999000"));
    }

    [Test]
    public void QueryAndForeachUseGenericEnumeratorPatternsAndDisposeNestedCursors()
    {
        var output = TestHost.Run("""
            struct Cursor<T> {
                T[] values;
                int index;
                bool MoveNext() { print("m"); index++; return index <= values.Length; }
                T Current { get { return values[index - 1]; } }
                void Dispose() { print("d"); }
            }
            interface ISequence<T> { Cursor<T> GetEnumerator(); }
            class List<T> implements ISequence<T> {
                T[] values;
                List(T[] source) { values = source; }
                Cursor<T> GetEnumerator() { print("g"); return new Cursor<T>(values, 0); }
            }
            string[] values = new string[2]; values[0] = "a"; values[1] = "b";
            ISequence<string> items = new List<string>(values);
            foreach (var value in items) { if (value == "a") continue; print(value); break; }
            var first = from value in items select value;
            var second = from value in first select $"[{value}]";
            print("q");
            foreach (var value in second) { print(value); break; }
            print(second.ToArray().Length);
            """);

        Assert.That(output, Is.EqualTo("gmmbdqgm[a]dgmmmd2"));
    }

    [Test]
    public void DisposingQueryOnReturnAndExceptionDoesNotEvaluateMoreItems()
    {
        var output = TestHost.Run("""
            class Cursor {
                bool MoveNext() { print("m"); return true; }
                int Current { get { return 7; } }
                void Dispose() { print("d"); }
            }
            class Source { Cursor GetEnumerator() { return new Cursor(); } }
            int First() {
                var query = from value in new Source() select value;
                foreach (var value in query) { return value; }
                return 0;
            }
            print(First());
            try {
                var query = from value in new Source() select value;
                foreach (var value in query) throw new exception("stop");
            } catch (exception error) { print(error.Message()); }
            """);

        Assert.That(output, Is.EqualTo("md7mdstop"));
    }

    [Test]
    public void JoinEnumeratesItsPatternSourceOnceAfterTheFirstOuterItem()
    {
        var output = TestHost.Run("""
            class Cursor {
                int index;
                bool MoveNext() { print("m"); index++; return index <= 2; }
                char Current { get { return 'x'; } }
                void Dispose() { print("d"); }
            }
            class Source { Cursor GetEnumerator() { print("g"); return new Cursor(); } }
            bool Include(char value) { print(value); return value == 'x'; }
            var query = from value in "yxxx" where Include(value)
                        join item in new Source() on value equals item select item;
            foreach (var value in query) { print(value); break; }
            """);

        Assert.That(output, Is.EqualTo("yxgmmmdx"));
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
