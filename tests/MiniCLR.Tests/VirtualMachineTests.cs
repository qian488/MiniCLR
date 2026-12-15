namespace MiniCLR.Tests;

/// <summary>阶段 5-6：栈式虚拟机与运行时（对象模型 / 堆）的行为测试。</summary>
[TestFixture]
public class VirtualMachineTests
{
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
    public void UncaughtExceptionEndsWithDiagnostic()
    {
        var (_, output, runtime) = TestHost.RunWithVm("int zero = 0; print(1 / zero);");

        Assert.That(runtime.Success, Is.False);
        Assert.That(runtime.Diagnostics, Is.Not.Empty);
        Assert.That(output, Is.Empty);
    }

    /// <summary>回归：运行时错误应指向触发异常的语句，而不是统一的入口行 1。</summary>
    [Test]
    public void RuntimeErrorReportsThrowingStatementLine()
    {
        var (_, _, runtime) = TestHost.RunWithVm("""
            int a = 1;
            int b = 2;
            print(10 / (a - a));
            """);

        Assert.That(runtime.Success, Is.False);
        var error = runtime.Diagnostics.First(d => d.Severity == MiniCLR.Core.Diagnostics.DiagnosticSeverity.Error);
        Assert.That(error.Span.StartLine, Is.EqualTo(3), "除零应定位到第 3 行");
    }

    /// <summary>回归：跨方法抛出的异常仍指向最初抛出点，且调用栈快照保留各帧行号。</summary>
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
        var error = runtime.Diagnostics.First(d => d.Severity == MiniCLR.Core.Diagnostics.DiagnosticSeverity.Error);
        Assert.That(error.Span.StartLine, Is.EqualTo(2), "异常应在 Inner 的第 2 行触发");

        var stackInfo = runtime.Diagnostics.FirstOrDefault(d => d.Message.StartsWith("调用栈："));
        Assert.That(stackInfo, Is.Not.Null, "应保留弹栈前的调用栈快照");
        Assert.That(stackInfo!.Message, Does.Contain("Inner:2"));
        Assert.That(stackInfo.Message, Does.Contain("Outer:3"));
        Assert.That(stackInfo.Message, Does.Contain("<main>:6"));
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
}
