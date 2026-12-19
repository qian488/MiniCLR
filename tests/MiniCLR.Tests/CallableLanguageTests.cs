using MiniCLR.Core;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class CallableLanguageTests
{
    [Test]
    public void LambdasBindAgainstCallParametersAndExpandedDelegateArrays()
    {
        var output = TestHost.Run("""
            delegate int Unary(int input);
            delegate int Binary(int left, int right);
            int Apply(Unary function) { return function(3); }
            int Apply(Binary function) { return function(3, 5); }
            int ApplyAll(params Unary[] functions) {
                int result = 0;
                foreach (Unary function in functions) { result += function(2); }
                return result;
            }
            int offset = 10;
            print(Apply(value => value + offset), ",", Apply((left, right) => left + right), ",");
            print(ApplyAll(x => x + offset, x => x * 2));
            """);
        Assert.That(output, Is.EqualTo("13,8,16"));
    }

    [Test]
    public void ConstructorDelegationRunsBaseAndFieldInitializersOnceOnTheSameObject()
    {
        var output = TestHost.Run("""
            class Parent { Parent(int value) { print("base", value); } }
            class Child extends Parent {
                static int Init() { print("init"); return 1; }
                int value = Init();
                Child(int seed) : base(seed) { value += seed; print("inner"); }
                Child() : this(3) { value *= 2; print("outer"); }
            }
            Child child = new Child();
            print(child.value);
            """);
        Assert.That(output, Is.EqualTo("base3initinnerouter8"));
    }

    [TestCase("class C { C() : this() {} }")]
    [TestCase("class C { C() : this(1) {} C(int n) : this() {} }")]
    public void ConstructorDelegationRejectsCycles(string source)
    {
        Assert.That(Compiler.Compile(source).Diagnostics.Select(diagnostic => diagnostic.Code),
            Does.Contain(DiagnosticCodes.ConstructorViolation));
    }

    [Test]
    public void SelectsOverloadByExactArgumentType()
    {
        var output = TestHost.Run("""
            class MathBox {
                static string Pick(int value) { return "int"; }
                static string Pick(float value) { return "float"; }
            }
            print(MathBox.Pick(3));
            print(MathBox.Pick(3.5));
            """);

        Assert.That(output, Is.EqualTo("intfloat"));
    }

    [Test]
    public void SelectsOverloadedConstructor()
    {
        var output = TestHost.Run("""
            class Box {
                int value;
                Box() { value = 1; }
                Box(int value) { this.value = value; }
                int Read() { return value; }
            }
            print(new Box().Read());
            print(new Box(7).Read());
            """);

        Assert.That(output, Is.EqualTo("17"));
    }

    [Test]
    public void OverloadedBaseConstructorsAndFieldInitializers()
    {
        var output = TestHost.Run("""
            class Base { protected int value = 3; Base(int x) { value = x; } Base() { } }
            class Derived extends Base {
                int extra = 2;
                Derived() { }
                Derived(int x) : base(x) { }
                int Read() { return value + extra; }
            }
            print(new Derived().Read());
            print(new Derived(7).Read());
            """);

        Assert.That(output, Is.EqualTo("59"));
    }

    [Test]
    public void PrefersFixedOverParamsOverload()
    {
        var output = TestHost.Run("""
            class Pick {
                static string Select(int value) { return "fixed"; }
                static string Select(params int[] values) { return "params"; }
            }
            print(Pick.Select(1));
            print(Pick.Select(1, 2));
            """);

        Assert.That(output, Is.EqualTo("fixedparams"));
    }

    [Test]
    public void ReportsAmbiguousNullOverload()
    {
        var diagnostics = Compiler.Compile("""
            class Left { }
            class Right { }
            class Pick {
                static string Select(Left value) { return "left"; }
                static string Select(Right value) { return "right"; }
            }
            print(Pick.Select(null));
            """).Diagnostics;

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Code), Does.Contain(DiagnosticCodes.InvalidOperandTypes));
    }

    [Test]
    public void OverrideMatchesParameterTypes()
    {
        var diagnostics = Compiler.Compile("""
            class Base { virtual int Read(int value) { return value; } }
            class Derived extends Base { override int Read(float value) { return 1; } }
            """).Diagnostics;

        Assert.That(diagnostics.Select(diagnostic => diagnostic.Code), Does.Contain(DiagnosticCodes.DuplicateModifier));
    }

    [Test]
    public void GenericInterfacesInstantiateAndDispatch()
    {
        var output = TestHost.Run("""
            interface IReader<T> { T Read(); }
            class Reader implements IReader<int>
            {
                int Read() { return 7; }
            }
            IReader<int> reader = new Reader();
            print(reader.Read());
            """);

        Assert.That(output, Is.EqualTo("7"));
    }

    [Test]
    public void GenericMethodsInstantiateExplicitAndInferredTypes()
    {
        var output = TestHost.Run("""
            class Helpers {
                static T Echo<T>(T value) { return value; }
            }
            print(Helpers.Echo<int>(4));
            print(Helpers.Echo("ok"));
            """);

        Assert.That(output, Is.EqualTo("4ok"));
    }

    [Test]
    public void GenericMethodsCanRecursivelyCallSameInstantiation()
    {
        var output = TestHost.Run("""
            class Helpers {
                static T Echo<T>(T value, int count) {
                    if (count == 0) return value;
                    return Echo<T>(value, count - 1);
                }
            }
            print(Helpers.Echo<int>(7, 3));
            """);

        Assert.That(output, Is.EqualTo("7"));
    }

    [Test]
    public void GenericMethodBodyIntroducesClosedClassesArraysAndDelegates()
    {
        var output = TestHost.Run("""
            namespace Containers {
                interface IBox<T> { T Read(); }
                class Box<T> implements IBox<T> {
                    T value;
                    Box(T item) { value = item; }
                    T Read() { return value; }
                }
                delegate T Transform<T>(T item);
                class Helpers {
                    static T Copy<T>(T item) {
                        T[] items = new T[1];
                        items[0] = item;
                        IBox<T> box = new Box<T>(items[0]);
                        Transform<T> identity = value => value;
                        return identity(box.Read());
                    }
                }
            }
            print(Containers.Helpers.Copy(4.5));
            print(Containers.Helpers.Copy("ok"));
            """);
        Assert.That(output, Is.EqualTo("4.5ok"));
    }

    [Test]
    public void GenericMethodSignaturesResolveNestedArgumentsAndInferElementTypes()
    {
        var output = TestHost.Run("""
            class Box<T> { T item; Box(T value) { item = value; } T Read() { return item; } }
            class Helpers {
                static Box<T> Make<T>(T item) { return new Box<T>(item); }
                static T Unwrap<T>(Box<T> box) { return box.Read(); }
                static T First<T>(params T[] items) { return items[0]; }
            }
            print(Helpers.Unwrap(Helpers.Make(6.5)));
            print(Helpers.First("hello", "world"));
            """);
        Assert.That(output, Is.EqualTo("6.5hello"));
    }

    [Test]
    public void RecursiveGenericMethodWithGrowingTypeArgumentsReportsDiagnostic()
    {
        var result = Compiler.Compile("""
            class C {
                static int Grow<T>(T item) { return Grow<T[]>(new T[1]); }
            }
            print(C.Grow(1));
            """);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == DiagnosticCodes.InvalidConversion &&
            diagnostic.Message.Contains("实例化深度", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public void TypeAndMethodGenericConstraintsValidateArguments()
    {
        var output = TestHost.Run("""
            class Box<T> where T : class { T value; Box(T x) { value = x; } T Get() { return value; } }
            class Helpers { static T Echo<T>(T value) where T : struct { return value; } }
            Box<string> box = new Box<string>("ok");
            print(box.Get());
            print(Helpers.Echo(5));
            """);
        Assert.That(output, Is.EqualTo("ok5"));

        var diagnostics = Compiler.Compile("class Box<T> where T : class { } Box<int> box = null;").Diagnostics;
        Assert.That(diagnostics.Select(diagnostic => diagnostic.Code), Does.Contain(DiagnosticCodes.TypeMismatch));

        diagnostics = Compiler.Compile("class Helpers { static T Echo<T>(T value) where T : struct { return value; } } print(Helpers.Echo(\"bad\"));").Diagnostics;
        Assert.That(diagnostics.Select(diagnostic => diagnostic.Code), Does.Contain(DiagnosticCodes.TypeMismatch));
    }

    [Test]
    public void GenericConstructionHonorsNewConstraint()
    {
        var output = TestHost.Run("""
            class Value { int number = 5; }
            class Factory { static T Create<T>() where T : new() { return new T(); } }
            print(Factory.Create<Value>().number);
            print(Factory.Create<int>());
            """);

        Assert.That(output, Is.EqualTo("50"));
    }

    [Test]
    public void DelegateMethodGroupsResolveOverloadsAndInvoke()
    {
        var output = TestHost.Run("""
            delegate int Transform(int value);
            class C {
                static int Twice(int value) { return value * 2; }
                static float Twice(float value) { return value * 2; }
                int Offset(int value) { return value + 1; }
            }
            Transform first = C.Twice;
            C c = new C();
            Transform second = new Transform(c.Offset);
            print(first(3));
            print(second.Invoke(3));
            """);

        Assert.That(output, Is.EqualTo("64"));
    }

    [Test]
    public void LambdasUseDelegateSignatureAndOrdinaryMethodBodies()
    {
        var output = TestHost.Run("""
            delegate int Unary(int value);
            delegate float Binary(float left, float right);
            Unary increment = x => x + 1;
            Unary square = (int x) => { return x * x; };
            Binary add = (left, right) => left + right;
            print(increment(6));
            print(square(3));
            print(add(1.5, 2.5));
            """);
        Assert.That(output, Is.EqualTo("794"));
    }

    [Test]
    public void CapturingLambdaSharesMutableLocal()
    {
        var output = TestHost.Run("""
            delegate int Unary(int value);
            int local = 2;
            Unary f = x => { local += x; return local; };
            Unary g = x => local + x;
            print(f(3)); print(local); local = 7; print(g(1)); print(f(2));
            """);
        Assert.That(output, Is.EqualTo("5589"));
    }

    [Test]
    public void CapturedParametersOutliveTheirFramesAndNest()
    {
        var output = TestHost.Run("""
            delegate int Counter(int amount);
            delegate Counter Maker(int ignored);
            class Factory {
                static Maker Make(int seed) { return ignored => amount => { seed += amount; return seed; }; }
            }
            Maker maker = Factory.Make(10);
            Counter first = maker(0); Counter second = maker(0);
            print(first(2)); print(second(3)); print(first(1));
            """);
        Assert.That(output, Is.EqualTo("121516"));
    }

    [Test]
    public void MulticastDelegatesInvokeInOrderAndReturnLastValue()
    {
        var output = TestHost.Run("""
            delegate float Transform(float value);
            class A {
                static int Init() { print("A"); return 1; }
                static int Marker = Init();
                static float Map(float value) { print("a"); return value + Marker; }
            }
            class B {
                static int Init() { print("B"); return 2; }
                static int Marker = Init();
                static float Map(float value) { print("b"); return value + Marker; }
            }
            Transform sequence = null;
            sequence += A.Map;
            sequence += B.Map;
            print(sequence(1.5));
            """);
        Assert.That(output, Is.EqualTo("AaBb3.5"));
    }

    [Test]
    public void MulticastDelegateRemovalMatchesLastConsecutiveSequence()
    {
        var output = TestHost.Run("""
            delegate void Action();
            class C {
                static void A() { print("a"); }
                static void B() { print("b"); }
            }
            Action a = C.A;
            Action b = C.B;
            Action pair = a + b;
            Action sequence = pair + a + pair;
            print(sequence == a + (b + a) + (a + b));
            sequence -= pair;
            sequence();
            Action[] items = new Action[1];
            items[0] += b;
            items[0] += a;
            items[0]();
            items[0] -= b + a;
            print(items[0] == null);
            print((null + a) == a);
            print((null - a) == null);
            print((a - b) == a);
            """);
        Assert.That(output, Is.EqualTo("trueababatruetruetruetrue"));
    }

    [Test]
    public void MulticastDelegateStopsWhenTargetThrowsAndCanBeInvokedAgain()
    {
        var output = TestHost.Run("""
            delegate void Action();
            class C {
                static void A() { print("a"); }
                static void Fail() { throw new exception("caught"); }
                static void B() { print("b"); }
            }
            Action first = C.A;
            Action throwing = C.Fail;
            Action last = C.B;
            Action sequence = first + throwing + last;
            try { sequence(); } catch (exception e) { print(e.Message); }
            sequence -= throwing;
            sequence();
            """);
        Assert.That(output, Is.EqualTo("acaughtab"));
    }

    [Test]
    public void MulticastDelegateKeepsPendingTargetsAndArgumentsAlive()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            delegate string Action(string text);
            class Base { virtual string First(string text) { return "wrong"; } }
            class C extends Base {
                string suffix;
                C(string text) { suffix = text; }
                override string First(string text) { print(text + suffix); return "ignored"; }
                string Last(string text) { return text + suffix; }
            }
            Base receiver = new C("a");
            Action first = receiver.First;
            Action last = new C("b").Last;
            Action sequence = first + last;
            first = null;
            last = null;
            receiver = null;
            print(sequence("!"));
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output, GcThresholdSlots = 1 });
        vm.SetDebugHook((current, _, _) =>
        {
            current.CollectGarbage();
            return DebugHookResult.Continue;
        });
        Assert.That(vm.Run().Success, Is.True);
        Assert.That(output.ToString(), Is.EqualTo("!a!b"));
    }

    [Test]
    public void MulticastDelegateCompoundPropertyEvaluatesReceiverOnce()
    {
        var output = TestHost.Run("""
            delegate void Action();
            class Holder { Action Handler { get; set; } }
            class C {
                static Holder Create(Holder holder) { print("get"); return holder; }
                static void A() { print("a"); }
                static void B() { print("b"); }
            }
            Holder holder = new Holder();
            holder.Handler = C.A;
            C.Create(holder).Handler += C.B;
            holder.Handler();
            holder.Handler -= C.A;
            holder.Handler();
            """);
        Assert.That(output, Is.EqualTo("getabb"));
    }

    [Test]
    public void MulticastDelegateResumesAcrossTargetBreakAndLazyInitialization()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            delegate void Action();
            class C {
                static int Init() { print("init"); return 1; }
                static int Marker = Init();
                static void Last() { print(Marker); }
            }
            Action first = () => print("first");
            Action combined = first + C.Last;
            combined();
            print("done");
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });
        var pauses = new HashSet<string>(StringComparer.Ordinal);
        vm.SetDebugHook((_, frame, _) =>
        {
            if ((frame.Method.Name.Contains("$lambda$", StringComparison.Ordinal) || frame.Method.Name is "static C" or "C.Last") &&
                pauses.Add(frame.Method.Name))
            {
                return DebugHookResult.PauseBefore;
            }

            return DebugHookResult.Continue;
        });

        Assert.That(vm.Run().Success, Is.True);
        Assert.That(output.ToString(), Is.Empty);
        Assert.That(vm.Resume().Success, Is.True);
        Assert.That(output.ToString(), Is.EqualTo("first"));
        Assert.That(vm.Resume().Success, Is.True);
        Assert.That(output.ToString(), Is.EqualTo("firstinit"));
        Assert.That(vm.Resume().Success, Is.True);
        Assert.That(output.ToString(), Is.EqualTo("firstinit1done"));
    }
}
