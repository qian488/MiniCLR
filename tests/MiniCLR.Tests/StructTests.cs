using MiniCLR.Core;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class StructTests
{
    [Test]
    public void StructInstanceMethodsAndPropertiesMutateOriginalStorage()
    {
        var output = TestHost.Run("""
            struct Counter {
                int amount;
                int Value { get { return amount; } set { amount = value; } }
                int Scale { get; set; } = 3;
                void Add(int n) { Value += n * Scale; }
                int AddAndRead(int n) { Add(n); return Value; }
            }
            struct Packet { Counter counter; }
            class Holder { Packet packet; }
            Holder holder = new Holder();
            holder.packet.counter = new Counter();
            holder.packet.counter.Value = 4;
            Counter copy = holder.packet.counter;
            copy.Add(2);
            Packet[] data = new Packet[1];
            data[0] = holder.packet;
            int Find() { print("i"); return 0; }
            print(holder.packet.counter.Value, ",", copy.Value, ",");
            print(data[Find()].counter.Value++, ",");
            print(data[Find()].counter.AddAndRead(2), ",", data[0].counter.Value);
            """);
        Assert.That(output, Is.EqualTo("4,10,i4,i11,11"));
    }

    [Test]
    public void StructObjectInitializerCallsExplicitSetterInSourceOrder()
    {
        var output = TestHost.Run("""
            struct Counter {
                int value;
                int Factor { get; set; } = 2;
                int Amount { get { return value; } set { this.value = value * Factor; } }
            }
            Counter c = new Counter() { Factor = 3, Amount = 5 };
            print(c.Amount);
            """);
        Assert.That(output, Is.EqualTo("15"));
    }

    [Test]
    public void StructMutationsRemainVisibleWhenMethodThrowsDuringCollection()
    {
        var output = TestHost.Run("""
            struct Item {
                string Text { get; set; }
                void Change(string text) {
                    Text = text;
                    text = null;
                    for (int i = 0; i < 3000; i++) { int[] discard = new int[100]; }
                    throw new exception("failure");
                }
            }
            class Holder { Item item; }
            Holder holder = new Holder();
            try { holder.item.Change("survives"); }
            catch (exception e) { print(e.Message, ":", holder.item.Text); }
            """);
        Assert.That(output, Is.EqualTo("failure:survives"));
    }

    [Test]
    public void ManagedReceiverKeepsTemporaryHeapOwnerAliveThroughCollection()
    {
        var output = TestHost.Run("""
            struct Item {
                string text;
                string Read() {
                    for (int i = 0; i < 3000; i++) { int[] discard = new int[100]; }
                    return text;
                }
            }
            class Holder { Item item; }
            Holder Make() {
                Holder holder = new Holder();
                holder.item.text = "root";
                return holder;
            }
            print(Make().item.Read());
            """);
        Assert.That(output, Is.EqualTo("root"));
    }

    [Test]
    public void RefAndOutArgumentsAliasLocalFieldAndArrayLocations()
    {
        var output = TestHost.Run("""
            struct Pair { int number; string text; }
            class Holder { Pair pair; }
            void Change(ref int first, ref int alias, out string text) {
                first = 4;
                alias += 3;
                text = "out";
            }
            void Forward(ref int number, out string text) { Change(ref number, ref number, out text); }
            Holder holder = new Holder();
            Pair[] values = new Pair[1];
            int Find() { print("i"); return 0; }
            string local;
            Forward(ref holder.pair.number, out local);
            Forward(ref values[Find()].number, out values[Find()].text);
            print(holder.pair.number, local, values[0].number, values[0].text);
            """);
        Assert.That(output, Is.EqualTo("ii7out7out"));
    }

    [Test]
    public void OutAssignmentTracksStructFieldsAndFinallyOnNormalReturns()
    {
        var output = TestHost.Run("""
            struct Pair { int number; string text; }
            void Write(out Pair pair, bool flag) {
                pair.number = 7;
                try { if (flag) { return; } }
                finally { pair.text = "done"; }
            }
            Pair result;
            Write(out result, true);
            print(result.number, result.text);
            """);
        Assert.That(output, Is.EqualTo("7done"));
    }

    [Test]
    public void OutVariablesSupportExplicitTypesAndInference()
    {
        var output = TestHost.Run("""
            void Write<T>(T input, out T output) { output = input; }
            bool TryWrite(out int value) { value = 5; return true; }
            void Conditional(bool enabled, out int value) {
                if (enabled && TryWrite(out value)) { print(value); }
                else { value = 3; }
            }
            Write("typed", out string message);
            Write(7, out var number);
            Conditional(true, out var result);
            print(message, number, result);
            """);
        Assert.That(output, Is.EqualTo("5typed75"));
    }

    [Test]
    public void RefAndOutAreForwardedThroughDelegatesAndExplicitlyTypedLambdas()
    {
        var output = TestHost.Run("""
            delegate void Update(ref int count, out string name);
            void First(ref int count, out string name) { count++; name = "first"; }
            Update callback = First;
            callback += (ref int count, out string name) => { count += 2; name = "last"; };
            int count = 4;
            callback(ref count, out var name);
            print(count, name);
            """);
        Assert.That(output, Is.EqualTo("7last"));
    }

    [TestCase("void Write(out int value) { }")]
    [TestCase("void Write(out int value, bool flag) { if (flag) { value = 1; } }")]
    [TestCase("void Write(out int value) { print(value); value = 1; }")]
    [TestCase("void Write(ref int value) { } int number; Write(out number);")]
    [TestCase("void Write(ref float value) { } int number; Write(ref number);")]
    [TestCase("void Write(ref int value) { } Write(ref 1);")]
    public void InvalidReferenceArgumentsAndOutControlFlowAreDiagnosed(string source)
    {
        Assert.That(Compiler.Compile(source).Value, Is.Null);
    }

    [Test]
    public void BoxedStructInterfaceCallsMutateOnlyTheBoxedCopy()
    {
        var output = TestHost.Run("""
            interface ICounter { int Value { get; set; } void Add(int n); }
            struct Counter implements ICounter {
                int Value { get; set; }
                string text;
                void Add(int n) { Value += n; }
            }
            Counter source;
            source.Value = 1;
            source.text = "boxed";
            ICounter contract = source;
            source.text = null;
            contract.Add(2);
            contract.Value++;
            object value = contract;
            for (int i = 0; i < 3000; i++) { int[] discard = new int[100]; }
            Counter copy = (Counter)value;
            copy.Value += 10;
            print(source.Value, contract.Value, copy.Value, copy.text, value is Counter);
            """);
        Assert.That(output, Is.EqualTo("1414boxedtrue"));
    }

    [Test]
    public void StructMethodGroupDelegateRetainsCopiedReceiver()
    {
        var output = TestHost.Run("""
            delegate int Reader(int n);
            struct Counter {
                int value;
                int Add(int n) { value += n; return value; }
            }
            Counter c;
            c.value = 2;
            Reader read = c.Add;
            c.value = 10;
            print(read(3), read(2), c.value);
            """);
        Assert.That(output, Is.EqualTo("5710"));
    }

    [Test]
    public void UnboxingAnUnrelatedStructThrowsACatchableException()
    {
        var output = TestHost.Run("""
            struct A { int number; }
            struct B { int number; }
            A source;
            object boxed = source;
            try { B value = (B)boxed; }
            catch (exception e) { print("invalid"); }
            """);
        Assert.That(output, Is.EqualTo("invalid"));
    }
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
    [TestCase("struct A { virtual int F() { return 1; } }")]
    [TestCase("struct A { static int F() { return 1; } static int F { get; set; } }")]
    [TestCase("struct A { static int F { get; set; } static int F { get; set; } }")]
    [TestCase("struct A { int x; A(int n) : base() { x = n; } }")]
    [TestCase("struct A { int x; int y; } A a = new A(1);")]
    [TestCase("struct A { int x; } A a = null;")]
    [TestCase("struct A { int x; } A a; print(a);")]
    [TestCase("struct A { int x; } A a; print(a,1);")]
    [TestCase("struct A { int x; } A a; print((string)a);")]
    [TestCase("interface I { void Work(); } struct A implements I { int x; }")]
    public void InvalidValueStructDeclarationsAreDiagnosed(string source)
    {
        Assert.That(Compiler.Compile(source).Value, Is.Null);
    }
}
