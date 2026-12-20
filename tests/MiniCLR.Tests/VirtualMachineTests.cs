using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

/// <summary>阶段 5-6：栈式虚拟机与运行时（对象模型 / 堆）的行为测试。</summary>
[TestFixture]
public class VirtualMachineTests
{
    [Test]
    public void StringCompoundAssignmentStoresItsResultAndEvaluatesLocationsOnce()
    {
        var output = TestHost.Run("""
            class Holder { string Text { get; set; } }
            class Global { static int count; }
            Holder Select(Holder value) { Global.count++; return value; }
            int Index() { Global.count++; return 0; }
            Holder holder = new Holder() { Text = "a" };
            string[] items = new string[1];
            items[0] = "b";
            ref string alias = ref items[0];
            print(Select(holder).Text += 1, ",", items[Index()] += "2", ",", alias += "3");
            print(",", holder.Text, ",", items[0], ",", Global.count);
            """);
        Assert.That(output, Is.EqualTo("a1,b2,b23,a1,b23,2"));
    }

    [Test]
    public void CharacterIncrementKeepsTheOldValueAndWrapsTheStoredValue()
    {
        var output = TestHost.Run("""
            struct Character { char value; }
            int high = 65535;
            Character[] values = new Character[1];
            values[0].value = (char)high;
            print((int)values[0].value++, ",", (int)values[0].value, ",", (int)--values[0].value);
            """);
        Assert.That(output, Is.EqualTo("65535,0,65535"));
    }

    [Test]
    public void ShortCircuitOperatorsLeaveOneResultAndOnlyEvaluateTheRequiredBranch()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            bool trace() { print("called"); return true; }
            string right() { print("right"); return "fallback"; }
            bool no = false;
            bool yes = true;
            string missing = null;
            string present = "present";
            print(no && trace(), yes || trace(), no || trace());
            for (int i = 0; i < 100; i++) { string s = missing ?? "x"; }
            print(present ?? right());
            print(missing ?? right());
            print(null ?? 2.5);
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output, MaxStackSlots = 32 });
        var result = vm.Run();
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("calledfalsetruetruepresentrightfallback2.5"));
    }

    [Test]
    public void AssertEvaluatesConditionAndThrowsThroughFinallyOnFailure()
    {
        var output = TestHost.Run("""
            assert(true);
            try {
                try { assert(false); } finally { print("finally:"); }
            } catch (exception e) { print(e.Message); }
            """);
        Assert.That(output, Does.StartWith("finally:").And.Contain("AssertionException"));
    }

    [Test]
    public void ConstantIntegerDivisionMatchesRuntimeAtMinimumValue()
    {
        var output = TestHost.Run("""
            int minimum = -2147483647 - 1;
            print((-2147483647 - 1) / -1, ",", (-2147483647 - 1) % -1, ",", minimum / -1, ",", minimum % -1);
            """);
        Assert.That(output, Is.EqualTo("-2147483648,0,-2147483648,0"));
    }

    [Test]
    public void ReadmeExamplePrints80()
    {
        var output = TestHost.Run("""
            class Player
            {
                int hp = 100;
                void TakeDamage(int damage)
                {
                    hp = hp - damage;
                }
            }

            Player player = new Player();
            player.TakeDamage(20);
            print(player.hp);
            """);

        Assert.That(output, Is.EqualTo("80"));
    }

    [Test]
    public void ArithmeticAndPrecedence()
    {
        Assert.That(TestHost.Run("print((1 + 2) * 3 - 4 / 2);"), Is.EqualTo("7"));
        Assert.That(TestHost.Run("print(7 % 3);"), Is.EqualTo("1"));
        Assert.That(TestHost.Run("print(2 * 3 + 4);"), Is.EqualTo("10"));
    }

    [Test]
    public void FloatArithmeticUsesTwoSlots()
    {
        Assert.That(TestHost.Run("float x = 1.5; print(x * 4.0);"), Is.EqualTo("6"));
        Assert.That(TestHost.Run("print(3.5 + 1.25);"), Is.EqualTo("4.75"));
    }

    [Test]
    public void ConditionalsAndLoops()
    {
        Assert.That(TestHost.Run("int x = 5; if (x > 3) { print(\"big\"); } else { print(\"small\"); }"), Is.EqualTo("big"));

        Assert.That(
            TestHost.Run("int i = 0; int s = 0; while (i < 5) { s = s + i; i++; } print(s);"),
            Is.EqualTo("10"));

        Assert.That(
            TestHost.Run("int s = 0; for (int i = 1; i <= 10; i++) { s += i; } print(s);"),
            Is.EqualTo("55"));
    }

    [Test]
    public void BreakAndContinue()
    {
        var output = TestHost.Run("""
            int s = 0;
            for (int i = 0; i < 10; i++)
            {
                if (i == 5) { break; }
                if (i % 2 == 0) { continue; }
                s += i;
            }
            print(s);
            """);

        Assert.That(output, Is.EqualTo("4"));
    }

    [Test]
    public void FunctionCallsAndRecursion()
    {
        Assert.That(
            TestHost.Run("class M { static int Fact(int n) { if (n <= 1) { return 1; } return n * Fact(n - 1); } } print(M.Fact(5));"),
            Is.EqualTo("120"));

        Assert.That(
            TestHost.Run("class M { static int Add(int a, int b) { return a + b; } } print(M.Add(2, 3));"),
            Is.EqualTo("5"));
    }

    [Test]
    public void ArgumentsAreNotClobberedByCalleeLocals()
    {
        var output = TestHost.Run("""
            class M
            {
                static int Mix(int a, int b, int c)
                {
                    int x = a + 1;
                    int y = b + 1;
                    int z = c + 1;
                    return x * y * z;
                }
            }
            print(M.Mix(1, 2, 3));
            """);

        Assert.That(output, Is.EqualTo("24"));
    }

    [Test]
    public void SwitchSelectsMatchingCase()
    {
        var output = TestHost.Run("""
            int grade = 85;
            string result = "";
            switch (grade)
            {
                case 90:
                    result = "A";
                    break;
                case 85:
                    result = "B";
                    break;
                default:
                    result = "C";
                    break;
            }
            print(result);
            """);
        Assert.That(output, Is.EqualTo("B"));
    }

    [Test]
    public void SwitchFallsBackToDefault()
    {
        var output = TestHost.Run("""
            int x = 7;
            int r = 0;
            switch (x) { case 1: r = 10; break; case 2: r = 20; break; default: r = 99; break; }
            print(r);
            """);
        Assert.That(output, Is.EqualTo("99"));
    }

    [Test]
    public void SwitchOnStringUsesValueEquality()
    {
        var output = TestHost.Run("""
            string kind = "banana";
            string label = "?";
            switch (kind)
            {
                case "apple": label = "a"; break;
                case "banana": label = "b"; break;
            }
            print(label);
            """);
        Assert.That(output, Is.EqualTo("b"));
    }

    [Test]
    public void SwitchCaseBreakDoesNotSwallowLoopBreak()
    {
        var output = TestHost.Run("""
            int total = 0;
            int x = 2;
            switch (x)
            {
                case 2:
                    int j = 0;
                    while (j < 5) { j++; if (j == 2) { break; } total += 10; }
                    break;
                default: total = 999; break;
            }
            print(total);
            """);
        Assert.That(output, Is.EqualTo("10"));
    }

    [Test]
    public void ParamsPackArgumentsIntoArray()
    {
        var output = TestHost.Run("""
            class Utils
            {
                int Sum(params int[] values)
                {
                    int total = 0;
                    foreach (int v in values) { total += v; }
                    return total;
                }
            }
            Utils u = new Utils();
            print(u.Sum());
            print(u.Sum(1, 2, 3));
            """);
        Assert.That(output, Is.EqualTo("06"));
    }

    [Test]
    public void ParamsWithLeadingFixedArguments()
    {
        var output = TestHost.Run("""
            class Utils
            {
                string Join(string sep, params string[] parts)
                {
                    string result = "";
                    int i = 0;
                    while (i < parts.Length)
                    {
                        if (i > 0) { result = result + sep; }
                        result = result + parts[i];
                        i++;
                    }
                    return result;
                }
            }
            Utils u = new Utils();
            print(u.Join("-", "a", "b", "c"));
            """);
        Assert.That(output, Is.EqualTo("a-b-c"));
    }

    [Test]
    public void ArraysStoreAndLoad()
    {
        var output = TestHost.Run("""
            int[] a = new int[3];
            a[0] = 7; a[1] = 8; a[2] = 9;
            int s = 0;
            foreach (int v in a) { s += v; }
            print(s);
            print(a.Length);
            """);

        Assert.That(output, Is.EqualTo("243"));
    }

    [Test]
    public void StringsSupportLengthConcatenationAndMethods()
    {
        Assert.That(TestHost.Run("string s = \"hello\"; print(s.Length);"), Is.EqualTo("5"));
        Assert.That(TestHost.Run("print(\"a\" + 1 + \"b\");"), Is.EqualTo("a1b"));
        Assert.That(TestHost.Run("string s = \"Hello\"; print(s.ToUpper());"), Is.EqualTo("HELLO"));
        Assert.That(TestHost.Run("string s = \"abcdef\"; print(s.Substring(2, 3));"), Is.EqualTo("cde"));
        Assert.That(TestHost.Run("string s = \"hello\"; print(s.Contains(\"ell\"));"), Is.EqualTo("true"));
    }

    [Test]
    public void ObjectsHaveFieldsAndMethods()
    {
        var output = TestHost.Run("""
            class Counter
            {
                int value;
                Counter(int start) { value = start; }
                void Add(int delta) { value = value + delta; }
                int Get() { return value; }
            }

            Counter c = new Counter(10);
            c.Add(5);
            print(c.Get());
            """);

        Assert.That(output, Is.EqualTo("15"));
    }

    [Test]
    public void NestedCallsWork()
    {
        var output = TestHost.Run("""
            class Calc { int Twice(int x) { return x * 2; } }
            Calc c = new Calc();
            print(c.Twice(c.Twice(c.Twice(1))));
            """);

        Assert.That(output, Is.EqualTo("8"));
    }

    [Test]
    public void StaticMembersAreShared()
    {
        var output = TestHost.Run("""
            class M
            {
                static int Count = 0;
                static void Inc() { Count = Count + 1; }
            }
            M.Inc();
            M.Inc();
            print(M.Count);
            """);

        Assert.That(output, Is.EqualTo("2"));
    }

    [Test]
    public void FailedStaticInitializerIsLazyAndCachedPerType()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class M {
                static int Zero = 0;
                static int Start() { print("init"); return 1 / Zero; }
                static int Value = Start();
            }
            print("entry");
            print(M.Value);
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });

        var result = vm.Run();

        Assert.That(result.Success, Is.False);
        Assert.That(output.ToString(), Is.EqualTo("entryinit"));
        Assert.That(vm.Resume(), Is.SameAs(result));

        vm.CollectGarbage();
        var retry = vm.Run();
        Assert.That(retry.Success, Is.False);
        Assert.That(retry.ErrorMessage, Is.EqualTo(result.ErrorMessage));
        Assert.That(retry.Diagnostics[0].Span, Is.EqualTo(result.Diagnostics[0].Span));
        Assert.That(output.ToString(), Is.EqualTo("entryinitentry"));
    }

    [Test]
    public void PauseAfterStaticStoreExecutesItAndResumesStartup()
    {
        var image = ImageBuilder.Build(TestHost.Compile("class M { static int Value = 7; } print(M.Value);"));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });
        vm.SetDebugHook((_, _, instruction) => instruction.OpCode == OpCode.StSfld
            ? DebugHookResult.PauseAfter
            : DebugHookResult.Continue);

        var paused = vm.Run();

        Assert.That(paused.Success, Is.True, paused.ErrorMessage);
        Assert.That(vm.Statics.Get(0), Is.EqualTo(7));
        Assert.That(vm.CallStack.Count, Is.EqualTo(2));
        Assert.That(output.ToString(), Is.Empty);

        var resumed = vm.Resume();

        Assert.That(resumed.Success, Is.True, resumed.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("7"));
    }

    [Test]
    public void UnusedStaticInitializerDoesNotExecute()
    {
        var output = TestHost.Run("""
            class M { static int Zero = 0; static int Value = 1 / Zero; }
            print(99);
            """);

        Assert.That(output, Is.EqualTo("99"));
    }

    [Test]
    public void StaticInitializersRunOnceOnFirstAccessIncludingBaseTypes()
    {
        var output = TestHost.Run("""
            class Base {
                static int Initialize() { print("base"); return 1; }
                static int Value = Initialize();
            }
            class Derived extends Base {
                static int Initialize() { print("derived"); return 2; }
                static int Other = Initialize();
                static int Read() { return Other; }
            }
            print("start");
            print(Derived.Read());
            print(Derived.Other);
            Derived value = new Derived();
            print(Base.Value);
            """);

        Assert.That(output, Is.EqualTo("startbasederived221"));
    }

    [Test]
    public void ReentrantTypeInitializationIsGuarded()
    {
        var output = TestHost.Run("""
            class A {
                static int One = B.Two + 1;
            }
            class B {
                static int Two = A.One + 2;
            }
            print(A.One);
            print(B.Two);
            """);

        Assert.That(output, Is.EqualTo("32"));
    }

    [Test]
    public void StaticInitializerExceptionCanBeCaughtDuringFirstAccess()
    {
        var output = TestHost.Run("""
            class M {
                static int Start() { print("init"); throw new exception("bad"); }
                static int Value = Start();
            }
            try { print(M.Value); }
            catch (exception e) { print(e.Message); }
            finally { print("finally"); }
            try { print(M.Value); }
            catch (exception e) { print(e.Message); }
            """);

        Assert.That(output, Is.EqualTo("initbadfinallybad"));
    }

    [Test]
    public void LazyInitializerKeepsAlreadyEvaluatedArgumentsAlive()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class Box { int Value; Box(int value) { Value = value; } }
            class M {
                static int Initialize() {
                    for (int i = 0; i < 100; i++) { string discard = "junk" + i; }
                    return 9;
                }
                static int Other = Initialize();
                static int Read(Box box) { return box.Value + Other; }
            }
            print(M.Read(new Box(42)));
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = output,
            GcThresholdSlots = 12,
        });

        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("51"));
        Assert.That(result.CollectionCount, Is.GreaterThan(0));
    }

    [Test]
    public void StaticWriteTriggersInitializationBeforeUpdatingField()
    {
        var output = TestHost.Run("""
            class M {
                static int Init() { print("init"); return 5; }
                static int Value = Init();
            }
            M.Value = 9;
            print(M.Value);
            """);

        Assert.That(output, Is.EqualTo("init9"));
    }

    [Test]
    public void DelegateKeepsVirtualReceiverAliveThroughCollections()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            delegate int Reader(int offset);
            class Base { virtual int Read(int offset) { return offset; } }
            class Derived extends Base {
                int Value;
                Derived(int value) { Value = value; }
                override int Read(int offset) { return Value + offset; }
            }
            Base target = new Derived(40);
            Reader callback = target.Read;
            target = null;
            for (int i = 0; i < 100; i++) { string discard = "junk" + i; }
            print(callback(2));
            object boxed = callback;
            print(boxed is Reader);
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = output,
            GcThresholdSlots = 14,
        });

        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("42true"));
        Assert.That(result.CollectionCount, Is.GreaterThan(0));
    }

    [Test]
    public void StaticDelegateInitializesOwnerOnInvocationAndPreservesWideArguments()
    {
        var output = TestHost.Run("""
            delegate float Scale(float number, int count);
            class M {
                static int Init() { print("init"); return 2; }
                static int Offset = Init();
                static float Add(float number, int count) { return number + count + Offset; }
            }
            Scale first = M.Add;
            Scale second = M.Add;
            print(first == second);
            print(first(1.5, 4));
            """);

        Assert.That(output, Is.EqualTo("trueinit7.5"));
    }

    [Test]
    public void NullDelegateInvocationRunsFinallyBeforeOuterCatch()
    {
        var output = TestHost.Run("""
            delegate int Reader();
            Reader callback = null;
            try {
                try { print(callback()); }
                finally { print("finally"); }
            } catch (exception e) { print("catch"); }
            """);

        Assert.That(output, Is.EqualTo("finallycatch"));
    }

    [Test]
    public void InheritanceInheritsFields()
    {
        var output = TestHost.Run("""
            class Animal { string name = "cat"; }
            class Dog extends Animal { }
            Dog d = new Dog();
            print(d.name);
            """);

        Assert.That(output, Is.EqualTo("cat"));
    }

    [Test]
    public void VirtualDispatchUsesMostDerivedOverride()
    {
        var output = TestHost.Run("""
            class Shape { virtual int Sides() { return 0; } }
            class Square extends Shape { override int Sides() { return 4; } }
            Shape shape = new Square();
            print(shape.Sides());
            """);

        Assert.That(output, Is.EqualTo("4"));
    }

    [Test]
    public void VirtualDispatchLocatesReceiverBeforeScalarAndWideArguments()
    {
        var output = TestHost.Run("""
            class Base { virtual float Scale(int x, float y) { return 0.0; } }
            class Derived extends Base { override float Scale(int x, float y) { return x + y; } }
            Base value = new Derived();
            print(value.Scale(7, 2.5));
            """);

        Assert.That(output, Is.EqualTo("9.5"));
    }

    [Test]
    public void InterfaceDispatchWorks()
    {
        var output = TestHost.Run("""
            interface IShape { int Area(); }
            class Square implements IShape
            {
                int side;
                Square(int s) { side = s; }
                int Area() { return side * side; }
            }
            IShape shape = new Square(3);
            print(shape.Area());
            """);

        Assert.That(output, Is.EqualTo("9"));
    }

    [Test]
    public void PropertiesGetAndSet()
    {
        var output = TestHost.Run("""
            class Person
            {
                int hp;
                int Hp { get { return hp; } set { hp = value; } }
            }
            Person p = new Person();
            p.Hp = 9;
            print(p.Hp);
            """);

        Assert.That(output, Is.EqualTo("9"));
    }

    [Test]
    public void AutoPropertiesWork()
    {
        var output = TestHost.Run("""
            class Person { int Hp { get; set; } }
            Person p = new Person();
            p.Hp = 5;
            print(p.Hp);
            """);

        Assert.That(output, Is.EqualTo("5"));
    }

    [Test]
    public void NullComparisonAndReferenceEquality()
    {
        Assert.That(TestHost.Run("class C { } C c = null; if (c == null) { print(\"nil\"); }"), Is.EqualTo("nil"));
        Assert.That(TestHost.Run("class C { } C c = new C(); if (c != null) { print(\"set\"); }"), Is.EqualTo("set"));
    }

    [Test]
    public void TryCatchHandlesIndexOutOfRange()
    {
        var output = TestHost.Run("""
            try { int[] a = new int[1]; print(a[5]); }
            catch (exception e) { print("caught"); }
            """);

        Assert.That(output, Is.EqualTo("caught"));
    }

    [Test]
    public void TryCatchHandlesDivideByZero()
    {
        var output = TestHost.Run("""
            int zero = 0;
            try { print(10 / zero); }
            catch (exception e) { print("div0"); }
            """);

        Assert.That(output, Is.EqualTo("div0"));
    }

    [Test]
    public void UserThrownExceptionCarriesMessage()
    {
        var output = TestHost.Run("""
            try { throw new exception("boom"); }
            catch (exception e) { print(e.Message); }
            """);

        Assert.That(output, Is.EqualTo("boom"));
    }

    [Test]
    public void FinallyRunsAfterNormalCompletionCatchAndCatchReturn()
    {
        var output = TestHost.Run("""
            class M {
                static float Read() {
                    try { throw new exception("t"); }
                    catch (exception e) { print(e.Message); return 2.5; }
                    finally { print("f"); }
                    return 99.0;
                }
            }
            try { print("n"); }
            catch (exception e) { print("unreachable"); }
            finally { print("f"); }
            print(M.Read());
            """);

        Assert.That(output, Is.EqualTo("nftf2.5"));
    }

    [Test]
    public void FinallyRunsOnLoopTransfersOnlyWhenTheyExitTheProtectedRegion()
    {
        var output = TestHost.Run("""
            int i = 0;
            while (i < 3) {
                i++;
                try {
                    int j = 0;
                    while (j < 2) {
                        j++;
                        if (j == 1) { continue; }
                        break;
                    }
                    if (i == 1) { continue; }
                    break;
                } finally { print(i); }
            }
            print("done");
            """);

        Assert.That(output, Is.EqualTo("12done"));
    }

    [Test]
    public void NestedFinallyUnwindsAcrossFramesAndPreservesThrowLocation()
    {
        var (_, output, result) = TestHost.RunWithVm("""
            class M {
                static void Fail() {
                    try { throw new exception("original"); }
                    finally { print("a"); }
                }
            }
            try {
                try { M.Fail(); }
                finally { print("b"); }
            } finally { print("c"); }
            """);

        Assert.That(output, Is.EqualTo("abc"));
        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics[0].Message, Does.Contain("original"));
        Assert.That(result.Diagnostics[0].Span.StartLine, Is.EqualTo(3));
        Assert.That(result.Diagnostics[0].Span.StartColumn, Is.EqualTo(15));
        Assert.That(result.ErrorMessage, Does.Contain("original"));
        var trace = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Info);
        Assert.That(trace.Message, Does.Contain("M.Fail:3").And.Contain("<main>:8"));
    }

    [Test]
    public void FinallyCanHandleItsOwnExceptionAndResumeTheOriginalTransfer()
    {
        var output = TestHost.Run("""
            class M {
                static void Fail() { throw new exception("inner"); }
            }
            try {
                try { throw new exception("outer"); }
                finally {
                    try { M.Fail(); }
                    catch (exception e) { print(e.Message); }
                    finally { print("f"); }
                }
            } catch (exception e) { print(e.Message); }
            """);

        Assert.That(output, Is.EqualTo("innerfouter"));
    }

    [Test]
    public void UnhandledExceptionFromFinallyReplacesPendingReturnOrException()
    {
        var output = TestHost.Run("""
            class M {
                static int Read() {
                    try { return 99; }
                    finally { throw new exception("return replaced"); }
                    return 0;
                }
            }
            try { print(M.Read()); }
            catch (exception e) { print(e.Message); }
            try {
                try {
                    try { throw new exception("original"); }
                    finally { throw new exception("exception replaced"); }
                } finally { print(" / "); }
            } catch (exception e) { print(e.Message); }
            """);

        Assert.That(output, Is.EqualTo("return replaced / exception replaced"));
    }

    [Test]
    public void PendingFinallyReturnAndExceptionSurviveCollection()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class M {
                static string Read() {
                    try { return "returned"; }
                    finally { string other = "no"; }
                    return "unreachable";
                }
                static void Fail() {
                    try { throw new exception("exception"); }
                    finally { string other = "no"; }
                }
            }
            print(M.Read());
            try { M.Fail(); }
            catch (exception e) { print(e.Message); }
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });
        var collectionCount = 0;
        vm.SetDebugHook((machine, _, instruction) =>
        {
            if (instruction.OpCode == OpCode.EndFinally)
            {
                machine.CollectGarbage();
                collectionCount++;
            }

            return DebugHookResult.Continue;
        });

        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(collectionCount, Is.EqualTo(2));
        Assert.That(output.ToString(), Is.EqualTo("returnedexception"));
    }

    [TestCase("print(text.Substring(-1));", "Substring")]
    [TestCase("print(text.Substring(2, 2147483647));", "Substring")]
    [TestCase("int[] values = new int[2147483647];", "数组长度")]
    [TestCase("float[] values = new float[2147483647];", "数组长度")]
    [TestCase("print(text.Contains(null));", "NullReferenceException")]
    [TestCase("print(text.Replace(\"\", \"x\"));", "Replace")]
    public void BuiltinFailuresRunFinallyBeforeTheOuterCatch(string statement, string expectedMessage)
    {
        var output = TestHost.Run($$"""
            string text = "abc";
            try {
                try { {{statement}} print("unreachable"); }
                finally { print("finally:"); }
            } catch (exception e) { print(e.Message); }
            """);

        Assert.That(output, Does.StartWith("finally:").And.Contain(expectedMessage));
    }

    [Test]
    public void UncaughtExceptionEndsWithDiagnostic()
    {
        var (_, output, runtime) = TestHost.RunWithVm("int zero = 0; print(1 / zero);");

        Assert.That(runtime.Success, Is.False);
        Assert.That(runtime.Diagnostics, Is.Not.Empty);
        Assert.That(output, Is.Empty);
    }

    /// <summary>运行时错误应报到触发异常的语句行，而非入口位置。</summary>
    [Test]
    public void RuntimeErrorReportsStatementLine()
    {
        var (_, _, runtime) = TestHost.RunWithVm("""
            int a = 10;
            int b = 20;
            int[] arr = new int[2];
            int sum = a + b;
            arr[9] = sum;
            print(sum);
            """);

        Assert.That(runtime.Success, Is.False);
        Assert.That(runtime.Diagnostics, Is.Not.Empty);
        Assert.That(runtime.Diagnostics[0].Span.StartLine, Is.EqualTo(5), "应指向 arr[9] 所在行");
    }

    /// <summary>异常在深层方法抛出、调用栈被弹出后仍能定位源头行。</summary>
    [Test]
    public void RuntimeErrorInNestedCallReportsOriginLine()
    {
        var (_, output, result) = TestHost.RunWithVm("""
            class Calc
            {
                int divide(int a, int b)
                {
                    int result = a / b;
                    return result;
                }

                int compute(int x)
                {
                    int y = divide(x, 0);
                    return y;
                }
            }
            Calc c = new Calc();
            int main = c.compute(10);
            print(main);
            """);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics[0].Span.StartLine, Is.EqualTo(5), "应指向 divide 中的 a/b 所在行");
        Assert.That(result.Diagnostics[0].Span.StartColumn, Is.EqualTo(9), "应指向该缩进后的声明语句");
    }

    [Test]
    public void UncaughtExceptionKeepsThrowSiteLineAndCallStack()
    {
        var (_, _, runtime) = TestHost.RunWithVm("""
            class C {
              void Inner() { int[] a = new int[1]; print(a[7]); }
              void Outer() { Inner(); }
            }
            C c = new C();
            c.Outer();
            """);

        Assert.That(runtime.Success, Is.False);
        var error = runtime.Diagnostics.First(d => d.Severity == DiagnosticSeverity.Error);
        Assert.That(error.Span.StartLine, Is.EqualTo(2), "异常应在 Inner 的第 2 行触发");

        var stackInfo = runtime.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Info);
        Assert.That(stackInfo.Message, Does.Contain("Inner:2").And.Contain("Outer:3").And.Contain("<main>:6"));
    }

    [Test]
    public void CharAndBoolPrintWithExpectedShape()
    {
        Assert.That(TestHost.Run("char c = 'A'; print(c);"), Is.EqualTo("A"));
        Assert.That(TestHost.Run("print(true);"), Is.EqualTo("true"));
        Assert.That(TestHost.Run("print(false);"), Is.EqualTo("false"));
    }

    [Test]
    public void LargeLoopRunsQuickly()
    {
        var output = TestHost.Run("int s = 0; for (int i = 0; i < 1000; i++) { s += i; } print(s);");
        Assert.That(output, Is.EqualTo("499500"));
    }

    [Test]
    public void ExecutionResultReportsStatistics()
    {
        var (vm, output, result) = TestHost.RunWithVm("int s = 0; for (int i = 0; i < 100; i++) { s += i; } print(s);");

        Assert.That(result.Success, Is.True);
        Assert.That(result.InstructionsExecuted, Is.GreaterThan(100));
        Assert.That(result.PeakStackSlots, Is.GreaterThan(0));
        Assert.That(vm.CallStack.Count, Is.EqualTo(0), "程序结束后调用栈应为空");
        Assert.That(output, Is.EqualTo("4950"));
    }

    [Test]
    public void StackLimitAppliesBeforeReservingEntryLocals()
    {
        var image = ImageBuilder.Build(TestHost.Compile("float first = 1.0; float second = 2.0;"));
        var vm = new VirtualMachine(image, new VirtualMachineOptions { MaxStackSlots = 3 });

        var result = vm.Run();

        Assert.That(result.Success, Is.False);
        Assert.That(result.InstructionsExecuted, Is.Zero);
        Assert.That(result.Diagnostics.Single().Code, Is.EqualTo(DiagnosticCodes.StackOverflow));
    }

    [Test]
    public void StackGrowsAndReportsReservedLocalSlots()
    {
        var declarations = string.Join('\n', Enumerable.Range(0, 300).Select(i => $"int local{i} = {i};"));
        var image = ImageBuilder.Build(TestHost.Compile(declarations + "\nprint(local0 + local299);"));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { MaxStackSlots = 302, Output = output });

        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.PeakStackSlots, Is.EqualTo(302));
        Assert.That(output.ToString(), Is.EqualTo("299"));
    }

    [Test]
    public void CompiledMethodsExposeExactReferenceRootSlots()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class Box { }
            class M {
                static void Read(Box box, int count) {
                    Box local = box;
                    int number = count;
                    print(local is Box);
                    print(number);
                }
            }
            M.Read(new Box(), 7);
            """));
        var method = image.Methods.Single(m => m.Name == "M.Read");

        Assert.That(method.ReferenceSlots, Is.EqualTo(new[] { 0, 2 }));
    }

    [Test]
    public void StaticReferenceRootMapExcludesPrimitiveFields()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class M {
                static int Number = 1;
                static string Text = "root";
            }
            print(M.Text);
            """));

        Assert.That(image.StaticReferenceSlots, Is.Not.Empty);
        Assert.That(image.StaticReferenceSlots, Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public void GarbageRootsDoNotTreatPrimitiveLocalsAsObjectHandles()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class Box { }
            class M {
                static void Read(Box box, int count) {
                    Box local = box;
                    int number = count;
                    print(local is Box);
                }
            }
            M.Read(new Box(), 1);
            """));
        VirtualMachine? vm = null;
        vm = new VirtualMachine(image, new VirtualMachineOptions { Output = TextWriter.Null });
        int[]? roots = null;
        vm.SetDebugHook((machine, _, instruction) =>
        {
            if (instruction.OpCode == OpCode.Ret)
            {
                roots = machine.EnumerateRoots().ToArray();
                return DebugHookResult.PauseBefore;
            }

            return DebugHookResult.Continue;
        });

        var paused = vm.Run();

        Assert.That(paused.Success, Is.True, paused.ErrorMessage);
        Assert.That(roots, Is.Not.Null);
        Assert.That(roots!.Count(value => value == 1), Is.EqualTo(2));
    }

    [Test]
    public void GarbageRootsDoNotTreatPrimitiveEvaluationValuesAsObjectHandles()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class M { static void Consume(int n) { print(n); } }
            M.Consume(1);
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });
        var unrelated = vm.Memory.NewObject(-1, 0);
        Assert.That(unrelated.Index, Is.EqualTo(1));

        var observedCall = false;
        vm.SetDebugHook((machine, frame, instruction) =>
        {
            if (frame.Method.Name == "<main>" && instruction.OpCode == OpCode.Call)
            {
                observedCall = true;
                machine.CollectGarbage();
            }

            return DebugHookResult.Continue;
        });

        var result = vm.Run();

        Assert.That(observedCall, Is.True);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(vm.Memory.Heap.IsAlive(unrelated), Is.False);
        Assert.That(output.ToString(), Is.EqualTo("1"));
    }

    [Test]
    public void StringSplitProducesAStringArrayThatSurvivesCollection()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            string text = "a,b";
            object parts = text.Split(',');
            print(parts is string[]);
            print(((string[])parts)[1]);
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { GcThresholdSlots = 4, Output = output });

        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.CollectionCount, Is.GreaterThan(1));
        Assert.That(output.ToString(), Is.EqualTo("trueb"));
    }

    /// <summary>
    /// 性能基准会执行约 17 万条指令，并记录指令数、耗时和吞吐供对比。
    /// 用例校验执行结果，耗时仅用于观察。
    /// </summary>
    [Test]
    public void BenchmarkInterpretedLoop()
    {
        var (_, output, result) = TestHost.RunWithVm(
            "int s = 0; for (int i = 0; i < 10000; i++) { s += i; } print(s);");

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output, Is.EqualTo("49995000"));
        Assert.That(result.InstructionsExecuted, Is.GreaterThan(50_000), "基准应产生足够多的指令以具备参考意义");
        var elapsed = Math.Max(1, result.ElapsedMilliseconds);
        var mips = result.InstructionsExecuted / (double)elapsed / 1000.0;
        TestContext.Out.WriteLine(
            $"[benchmark] instructions={result.InstructionsExecuted}, elapsed={result.ElapsedMilliseconds}ms, " +
            $"throughput≈{mips:F2}M instr/s, peakStack={result.PeakStackSlots}, collections={result.CollectionCount}");
    }
}
