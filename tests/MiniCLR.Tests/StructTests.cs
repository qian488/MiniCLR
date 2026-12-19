using MiniCLR.Core;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class StructTests
{
    [Test]
    public void ClosedGenericStructsKeepIndependentLayoutsAndReferences()
    {
        var output = TestHost.Run("""
            using Values;
            namespace Values {
                struct Cell<T> { T data; }
                struct Item { Cell<string> name; Cell<float> amount; }
            }
            Item[] items = new Item[1];
            items[0].name.data = "a";
            items[0].amount.data = 7.25;
            Item copy = items[0];
            copy.name.data = "b";
            for (int i = 0; i < 3000; i++) { int[] garbage = new int[100]; }
            print(items[0].name.data, copy.name.data, copy.amount.data);
            """);
        Assert.That(output, Is.EqualTo("ab7.25"));
    }

    [Test]
    public void StructAssignmentCopiesAllSlots()
    {
        var output = TestHost.Run("""
            struct Point { int x; float y; string label; }
            Point original = new Point() { x = 7, y = 2.5, label = "a" };
            Point copy = original;
            copy.x = 9;
            copy.y = 8.5;
            print(original.x, ",", original.y, ",", original.label, ";", copy.x, ",", copy.y);
            """);
        Assert.That(output, Is.EqualTo("7,2.5,a;9,8.5"));
    }

    [Test]
    public void NestedValueAndHeapFieldsCanBeReadAndWritten()
    {
        var output = TestHost.Run("""
            struct Point { int x; float y; }
            struct Record { Point point; string name; }
            class Storage { Record value; }
            Storage storage = new Storage();
            storage.value.point.x = 4;
            storage.value.point.y = 3.5;
            storage.value.name = "a";
            Record[] records = new Record[2];
            records[0] = storage.value;
            records[0].point.x = 8;
            records[1].name = "b";
            print(storage.value.point.x, ",", records[0].point.x, ",", records[0].point.y, ",", records[0].name, ",", records[1].name);
            """);
        Assert.That(output, Is.EqualTo("4,8,3.5,a,b"));
    }

    [Test]
    public void StructArgumentsAndReturnsAreByValue()
    {
        var output = TestHost.Run("""
            struct Pair { int left; int right; }
            Pair Change(Pair p) { p.left = 9; return p; }
            Pair source = new Pair() { left = 2, right = 3 };
            Pair result = Change(source);
            print(source.left, ",", result.left, ",", Change(source).right);
            """);
        Assert.That(output, Is.EqualTo("2,9,3"));
    }

    [Test]
    public void StructPositionalConstructionInitializesDeclaredFieldsInOrder()
    {
        var output = TestHost.Run("""
            struct Point { int x; float y; string label; }
            Point point = new Point(7, 2.5, "a");
            print(point.x, ",", point.y, ",", point.label);
            """);

        Assert.That(output, Is.EqualTo("7,2.5,a"));
    }

    [Test]
    public void ExplicitStructConstructorsInitializeInlineValueBeforeFieldOverrides()
    {
        var output = TestHost.Run("""
            struct Point {
                int x;
                float y;
                string label;
                Point() { x = 3; }
                Point(int requested, float y, string label) {
                    x = requested + 1;
                    this.y = y;
                    this.label = label;
                }
            }
            Point empty;
            Point a = new Point();
            Point b = new Point(7, 2.5, "b") { x = 10 };
            Point copy = b;
            copy.label = "copy";
            print(empty.x, ",", a.x, ",", b.x, ",", b.y, ",", b.label, ",", copy.label);
            """);

        Assert.That(output, Is.EqualTo("0,3,10,2.5,b,copy"));
    }

    [Test]
    public void StructConstructorKeepsCurrentValueAndArgumentsAliveAcrossCollections()
    {
        var output = TestHost.Run("""
            struct Text {
                int guard;
                string first;
                string second;
                Text(string first, string second) {
                    this.first = first;
                    first = null;
                    for (int i = 0; i < 3000; i++) { int[] discard = new int[100]; }
                    this.second = second;
                    guard = 7;
                }
            }
            Text value = new Text("first", "second");
            print(value.guard, value.first, value.second);
            """);

        Assert.That(output, Is.EqualTo("7firstsecond"));
    }

    [Test]
    public void ThrowFromStructConstructorDiscardsReceiverAndRunsFinally()
    {
        var output = TestHost.Run("""
            struct Sample {
                int value;
                Sample(int n) { value = n; throw new exception("failed"); }
            }
            try {
                try { Sample discarded = new Sample(7); }
                finally { print("finally:"); }
            } catch (exception e) { print(e.Message); }
            """);

        Assert.That(output, Is.EqualTo("finally:failed"));
    }

    [Test]
    public void DeclaredFieldInitializersRunInOrderBeforeExplicitConstructorBody()
    {
        var output = TestHost.Run("""
            struct Counter {
                int first = 2;
                int second = first + 3;
                string text = "start" + second;
                Counter(int first) { this.first = first; }
            }
            Counter value = new Counter(9);
            Counter plain = new Counter();
            Counter[] defaults = new Counter[1];
            print(value.first, ",", value.second, ",", value.text, ";", plain.second, ",", defaults[0].second);
            """);

        Assert.That(output, Is.EqualTo("9,5,start5;0,0"));
    }

    [Test]
    public void StructWithoutExplicitConstructorInitializesFieldsWithNew()
    {
        var output = TestHost.Run("""
            struct Number { int data = 5; }
            Number a = new Number();
            Number b = new Number() { data = 8 };
            Number c = new Number(7);
            Number empty;
            print(a.data, b.data, c.data, empty.data);
            """);

        Assert.That(output, Is.EqualTo("5870"));
    }

    [Test]
    public void StructStaticMembersInitializeLazilyInDeclarationOrder()
    {
        var output = TestHost.Run("""
            struct State {
                static int start = Start();
                static int Value { get; set; } = start + 2;
                static int next = Value + 3;
                static int Start() { print("init:"); return 10; }
                static int Read() { return Value + next; }
                static int Offset { get { return Value + 1; } set { Value = value - 1; } }
            }
            struct Unused { static int Zero; static int Fails = 1 / Zero; }
            print("before:");
            print(State.Read());
            State.Offset = 7;
            print(",", State.Value, ",", State.Offset);
            """);

        Assert.That(output, Is.EqualTo("before:init:27,6,7"));
    }

    [Test]
    public void StructStaticStoragePreservesValuesAndNestedReferences()
    {
        var output = TestHost.Run("""
            class Separate { static int Number { get; set; } = 14; }
            struct Payload {
                int id;
                string text;
                static Payload Saved { get; set; } = new Payload(3, "root");
                Payload(int id, string text) { this.id = id; this.text = text; }
                static Payload Read(Payload value) { value.id += 2; return value; }
            }
            Payload copy = Payload.Read(Payload.Saved);
            copy.text = "copy";
            for (int i = 0; i < 3000; i++) { int[] discard = new int[100]; }
            print(Payload.Saved.id, Payload.Saved.text, copy.id, copy.text, Separate.Number);
            """);

        Assert.That(output, Is.EqualTo("3root5copy14"));
    }

    [Test]
    public void StructFirstStaticWriteAndExplicitConstructionTriggerInitialization()
    {
        var output = TestHost.Run("""
            struct Written {
                static int Value = Initialize();
                static int Initialize() { print("write:"); return 3; }
            }
            struct Created {
                int number;
                static int Value = Initialize();
                static int Initialize() { print("new:"); return 2; }
                Created(int number) { this.number = number; print("ctor:"); }
            }
            Written.Value = 10;
            print(Written.Value, ",");
            Created created = new Created(5);
            print(created.number, ",", Created.Value);
            """);

        Assert.That(output, Is.EqualTo("write:10,new:ctor:5,2"));
    }

    [Test]
    public void StructFieldCompoundAssignmentsUpdateActualStorage()
    {
        var output = TestHost.Run("""
            struct Counter { int n; float total; }
            Counter c;
            c.n = 4;
            print(c.n++);
            Counter[] counters = new Counter[2];
            counters[1] = c;
            counters[1].n += 2;
            counters[1].total = 1.5;
            counters[1].total += 2.5;
            print(c.n, counters[1].n, counters[1].total);
            """);
        Assert.That(output, Is.EqualTo("4574"));
    }

    [Test]
    public void StructReferenceFieldsRemainAliveDuringGc()
    {
        var output = TestHost.Run("""
            struct Text { int guard; string value; string second; }
            struct Nested { int prefix; Text text; }
            class Storage { static Nested saved; }
            Nested[] values = new Nested[2];
            values[0].text.value = "array";
            values[1].text.second = "second";
            Storage.saved.text.value = "static";
            Nested local;
            local.text.value = "local";
            for (int i = 0; i < 3000; i++) { int[] garbage = new int[100]; }
            print(values[0].text.value, values[1].text.second, Storage.saved.text.value, local.text.value);
            """);
        Assert.That(output, Is.EqualTo("arraysecondstaticlocal"));
    }

    [Test]
    public void StructForeachAndGenericArgumentsUseValueCopies()
    {
        var output = TestHost.Run("""
            struct Item { int value; string text; }
            class Box<T> { T value; Box(T v) { value = v; } T Get() { return value; } }
            Item[] items = new Item[2];
            items[0].value = 4;
            items[0].text = "a";
            items[1].value = 7;
            items[1].text = "b";
            foreach (Item item in items) { print(item.value, item.text); }
            Box<Item> box = new Box<Item>(items[0]);
            Item copy = box.Get();
            copy.value = 9;
            print(box.Get().value, copy.value);
            """);
        Assert.That(output, Is.EqualTo("4a7b49"));
    }

    [TestCase("struct A { A value; }")]
    [TestCase("struct A { B value; } struct B { A value; }")]
    [TestCase("struct A<T> { A<T> value; } A<int> a;")]
    [TestCase("struct A { int x = \"incorrect type\"; }")]
    [TestCase("struct A { int x = n; A(int n) { } }")]
    [TestCase("struct A { int F() { return 1; } }")]
    [TestCase("struct A { static int F() { return 1; } static int F { get; set; } }")]
    [TestCase("struct A { static int F { get; set; } static int F { get; set; } }")]
    [TestCase("struct A { int x; A(int n) : base() { x = n; } }")]
    [TestCase("struct A { int x; int y; } A a = new A(1);")]
    [TestCase("struct A { int x; } A a = null;")]
    [TestCase("struct A { int x; } A a; print(a);")]
    [TestCase("struct A { int x; } A a; print(a,1);")]
    [TestCase("struct A { int x; } A a; print((string)a);")]
    [TestCase("struct A { int x; } A a; object o = a;")]
    public void InvalidValueStructDeclarationsAreDiagnosed(string source)
    {
        Assert.That(Compiler.Compile(source).Value, Is.Null);
    }
}
