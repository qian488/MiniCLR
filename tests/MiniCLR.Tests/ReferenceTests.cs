using MiniCLR.Core;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class ReferenceTests
{
    [Test]
    public void ReferenceAliasesAndReturnsWriteThroughToOriginalLocations()
    {
        var output = TestHost.Run("""
            class Holder { static int Shared; int Value; }
            ref int Forward(ref int value) { return ref value; }
            ref int Shared() { return ref Holder.Shared; }
            ref int Element(int[] array, int index) { return ref array[index]; }
            Holder holder = new Holder();
            ref int alias = ref Forward(ref holder.Value);
            alias = 1;
            Forward(ref alias) += 2;
            alias = ref Shared();
            alias = 5;
            int[] values = new int[1];
            ref var element = ref Element(values, 0);
            element++;
            print(holder.Value, Shared(), values[0], element);
            """);
        Assert.That(output, Is.EqualTo("3511"));
    }

    [Test]
    public void ReferenceReturnKeepsHeapLocationAliveAcrossFinallyAndCollections()
    {
        var output = TestHost.Run("""
            struct Entry {
                string Text;
                void Write(string text) { Text = text; }
            }
            class Holder { Entry entry; }
            ref Entry Get() {
                Holder holder = new Holder();
                holder.entry.Text = "before";
                try { return ref holder.entry; }
                finally {
                    holder = null;
                    for (int i = 0; i < 3000; i++) { int[] garbage = new int[100]; }
                }
            }
            ref Entry alias = ref Get();
            alias.Write(alias.Text + "-after");
            for (int i = 0; i < 3000; i++) { int[] garbage = new int[100]; }
            print(alias.Text);
            """);
        Assert.That(output, Is.EqualTo("before-after"));
    }

    [Test]
    public void ExceptionThroughReferenceReturnLeavesPriorWriteVisible()
    {
        var output = TestHost.Run("""
            ref int WriteAndThrow(ref int value) {
                try { value = 8; return ref value; }
                finally { throw new exception("failure"); }
            }
            int number = 1;
            try { WriteAndThrow(ref number) = 9; }
            catch (exception e) { print(e.Message, ":", number); }
            """);
        Assert.That(output, Is.EqualTo("failure:8"));
    }

    [Test]
    public void InterfaceAndDelegateCallsReturnWritableReferences()
    {
        var output = TestHost.Run("""
            interface IValue { ref int Get(); }
            class Box implements IValue {
                int value;
                ref int Get() { return ref value; }
            }
            delegate ref int Getter();
            IValue box = new Box();
            Getter get = box.Get;
            get() = 5;
            Getter lambda = () => ref box.Get();
            lambda() += 2;
            print(box.Get());
            """);
        Assert.That(output, Is.EqualTo("7"));
    }

    [Test]
    public void GenericReferenceParametersCanBeForwarded()
    {
        var output = TestHost.Run("""
            ref T Forward<T>(ref T value) { return ref value; }
            string value = "first";
            ref string alias = ref Forward(ref value);
            alias = alias + "second";
            print(value);
            """);
        Assert.That(output, Is.EqualTo("firstsecond"));
    }

    [Test]
    public void RefReturnCanOutliveAnInnerAliasToOuterStorage()
    {
        var output = TestHost.Run("""
            class Holder { static int X; }
            ref int Get() {
                ref int local = ref Holder.X;
                { ref int nested = ref local; return ref nested; }
            }
            Get()++;
            print(Holder.X);
            """);
        Assert.That(output, Is.EqualTo("1"));
    }

    [Test]
    public void BoxedStructInterfaceCanForwardAnIndependentReference()
    {
        var output = TestHost.Run("""
            interface IRef { ref int Forward(ref int value); }
            struct Forwarder implements IRef {
                ref int Forward(ref int value) { return ref value; }
            }
            IRef forwarder = new Forwarder();
            int number = 3;
            ref int alias = ref forwarder.Forward(ref number);
            alias = 7;
            print(number);
            """);
        Assert.That(output, Is.EqualTo("7"));
    }

    [Test]
    public void StructReferenceReturnUsesOriginalReceiverLocation()
    {
        var output = TestHost.Run("""
            struct Counter {
                int value;
                ref int Alias() { return ref value; }
            }
            class Holder { Counter value; static Counter shared; }
            ref int Field(Holder holder) { return ref holder.value.Alias(); }
            ref int Element(Counter[] array) { return ref array[0].Alias(); }
            ref int Static() { return ref Holder.shared.Alias(); }
            Holder holder = new Holder();
            Counter[] array = new Counter[1];
            Field(holder) = 1;
            Element(array) = 2;
            Static() = 3;
            Counter local;
            ref int alias = ref local.Alias();
            alias = 4;
            print(holder.value.value, array[0].value, Holder.shared.value, local.value, new Counter().Alias());
            """);
        Assert.That(output, Is.EqualTo("12340"));
    }

    [Test]
    public void AsyncFiberPreservesLocalAndHeapAliasesAcrossSuspension()
    {
        var output = TestHost.Run("""
            class Holder { int value; }
            async Task<int> Run() {
                int number = 2;
                ref int local = ref number;
                Holder holder = new Holder();
                ref int field = ref holder.value;
                holder = null;
                await Task.Yield();
                for (int i = 0; i < 3000; i++) { int[] garbage = new int[100]; }
                field = 5;
                local += 3;
                return local + field;
            }
            print(await Run());
            """);
        Assert.That(output, Is.EqualTo("10"));
    }

    [TestCase("ref int Bad() { int local = 1; return ref local; }")]
    [TestCase("ref int Bad(int local) { return ref local; }")]
    [TestCase("ref int Forward(ref int value) { return ref value; } ref int Bad() { int local = 1; return ref Forward(ref local); }")]
    [TestCase("ref int Bad(out int value) { value = 1; return ref value; }")]
    [TestCase("class C { static int X; } ref int r = ref C.X; { int local = 1; r = ref local; }")]
    [TestCase("class C { static int X; } ref int Bad() { return C.X; }")]
    [TestCase("class C { static int X; } int Bad() { return ref C.X; }")]
    [TestCase("class C { static int X; } ref float x = ref C.X;")]
    [TestCase("struct S { int value; ref int Get() { return ref value; } } ref int Bad() { S s; return ref s.Get(); }")]
    [TestCase("struct S { int value; ref int Get() { return ref value; } } ref int x = ref new S().Get();")]
    [TestCase("struct S { int value; ref int Get() { return ref value; } } new S().Get() = 1;")]
    [TestCase("delegate ref T Getter<out T>();")]
    [TestCase("interface I { ref int Get(); } class C implements I { int Get() { return 1; } }")]
    [TestCase("delegate int Getter(); int x = 1; ref int alias = ref x; Getter getter = () => alias;")]
    public void UnsafeOrMismatchedReferencesAreDiagnosed(string source)
    {
        Assert.That(Compiler.Compile(source).Value, Is.Null);
    }
}
