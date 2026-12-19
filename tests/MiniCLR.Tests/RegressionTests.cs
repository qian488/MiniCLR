namespace MiniCLR.Tests;

/// <summary>回归测试：覆盖开发过程中修复的典型缺陷。</summary>
[TestFixture]
public class RegressionTests
{
    [Test]
    public void SwitchTransfersRunFinallyBeforeContinuingOrLeavingTheCase()
    {
        var output = TestHost.Run("""
            for (int i = 0; i < 2; i++)
            {
                switch (i)
                {
                    case 0:
                        try { continue; }
                        finally { print("continue;"); }
                    default:
                        try { break; }
                        finally { print("break;"); }
                }
                print("after switch");
            }
            """);

        Assert.That(output, Is.EqualTo("continue;break;after switch"));
    }

    [Test]
    public void DerivedClassFieldsDoNotOverlapBaseClassFields()
    {
        var output = TestHost.Run("""
            class Base { protected string tag; Base(string t) { tag = t; } string Tag() { return tag; } }
            class Derived extends Base { int value; Derived(int v) : base("d") { value = v; } int Value() { return value; } }
            Derived d = new Derived(7);
            print(d.Tag());
            print(":");
            print(d.Value());
            """);

        Assert.That(output, Is.EqualTo("d:7"));
    }

    [Test]
    public void InheritedVirtualMethodKeepsBaseImplementation()
    {
        var output = TestHost.Run("""
            class A { virtual int F() { return 1; } }
            class B extends A { }
            class C extends B { override int F() { return 3; } }
            A viaB = new B();
            A viaC = new C();
            print(viaB.F());
            print(viaC.F());
            """);

        Assert.That(output, Is.EqualTo("13"));
    }

    [Test]
    public void DerivedTypesCanPrecedeTheirBasesInSource()
    {
        var output = TestHost.Run("""
            class Leaf extends Middle { int y = 7; override int F() { return base.F() + y; } }
            class Middle extends Root { }
            class Root { protected int x = 5; virtual int F() { return x; } }
            Root value = new Leaf();
            print(value.F());
            """);

        Assert.That(output, Is.EqualTo("12"));
    }

    [Test]
    public void InheritedInterfaceMethodsUseEachContractSlot()
    {
        var output = TestHost.Run("""
            interface IFirst { int Read(); }
            interface ISecond { int Read(); }
            interface IBoth extends IFirst, ISecond { }
            class Derived extends Base { override int Read() { return 9; } }
            class Base implements IBoth { virtual int Read() { return 4; } }
            IFirst first = new Derived();
            ISecond second = new Derived();
            IBoth both = new Derived();
            object boxed = new Derived();
            print(first.Read());
            print(second.Read());
            print(both.Read());
            print(boxed is ISecond);
            """);

        Assert.That(output, Is.EqualTo("999true"));
    }

    [Test]
    public void CompiledProgramKeepsItsOwnTypeMetadata()
    {
        var first = TestHost.Compile("""
            class Box { string text = "first"; virtual string Read() { return text; } }
            Box[] boxes = new Box[1];
            boxes[0] = new Box();
            print(boxes[0].Read());
            """);
        var second = TestHost.Compile("class Box { float n = 2.5; } Box[] boxes = new Box[2];");
        var firstBox = first.Compilation.Types["Box"];
        var secondBox = second.Compilation.Types["Box"];
        Assert.That(firstBox.Type.ClassInfo, Is.SameAs(firstBox));
        Assert.That(secondBox.Type.ClassInfo, Is.SameAs(secondBox));
        Assert.That(firstBox.Type, Is.Not.SameAs(secondBox.Type));
        Assert.That(first.Compilation.StringType.Type, Is.Not.SameAs(second.Compilation.StringType.Type));
        Assert.That(first.Image.TypeInfos.Single(t => t.Name == "Box[]").ElementType, Is.SameAs(firstBox.Type));

        var image = MiniCLR.Vm.ImageBuilder.Build(first);
        using var output = new StringWriter();
        var vm = new MiniCLR.Vm.VirtualMachine(image, new MiniCLR.Vm.VirtualMachineOptions { Output = output });
        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("first"));
    }

    [Test]
    public void BothStringSubstringOverloadsResolve()
    {
        var output = TestHost.Run("""
            string value = "abcd";
            print(value.Substring(1));
            print(value.Substring(1, 2));
            """);

        Assert.That(output, Is.EqualTo("bcdbc"));
    }

    [Test]
    public void ExplicitReferenceCastChecksRuntimeType()
    {
        var output = TestHost.Run("""
            class Base { int F() { return 1; } }
            class Derived extends Base { int G() { return 2; } }
            Base baseValue = new Derived();
            Derived derived = (Derived)baseValue;
            object boxed = new int[2];
            int[] values = (int[])boxed;
            print(derived.G());
            print(values.Length);
            """);

        Assert.That(output, Is.EqualTo("22"));
    }

    [Test]
    public void ArrayLengthDoesNotLeakStackSlots()
    {
        var output = TestHost.Run("""
            int[] data = new int[3];
            data[0] = 1; data[1] = 2; data[2] = 3;
            int total = 0;
            foreach (int value in data) { total += value; }
            print(total);
            """);

        Assert.That(output, Is.EqualTo("6"));
    }

    [Test]
    public void ExceptionMessageIsAString()
    {
        var output = TestHost.Run("""
            try { throw new exception("oops"); }
            catch (exception e) { print(e.Message.Length); }
            """);

        Assert.That(output, Is.EqualTo("4"));
    }

    [Test]
    public void ForLoopCounterActuallyAdvances()
    {
        var output = TestHost.Run("""
            int sum = 0;
            for (int i = 0; i < 5; i++) { sum += i; }
            print(sum);
            """);

        Assert.That(output, Is.EqualTo("10"));
    }

    [Test]
    public void StaticMembersWorkFromEntryPoint()
    {
        var output = TestHost.Run("""
            class Registry { static int saved = 41; static int Next() { saved = saved + 1; return saved; } }
            print(Registry.Next());
            print(":");
            print(Registry.saved);
            """);

        Assert.That(output, Is.EqualTo("42:42"));
    }

    [Test]
    public void PropertySetterReceivesValueParameter()
    {
        var output = TestHost.Run("""
            class Thermostat
            {
                int target;
                int Target { get { return target; } set { target = value * 2; } }
            }
            Thermostat t = new Thermostat();
            t.Target = 21;
            print(t.Target);
            """);

        Assert.That(output, Is.EqualTo("42"));
    }

    [Test]
    public void DebugHookPauseDoesNotSkipInstructions()
    {
        // 断点暂停后继续执行，程序行为必须与不调试时完全一致。
        // 用顺序执行的程序验证：暂停不会跳过本应执行的指令。
        const string source = """
            int a = 2;
            int b = 3;
            int c = a * b;
            print(c);
            """;
        var output = new StringWriter();
        var program = TestHost.Compile(source);
        var image = MiniCLR.Vm.ImageBuilder.Build(program);
        var vm = new MiniCLR.Vm.VirtualMachine(image, new MiniCLR.Vm.VirtualMachineOptions { Output = output });

        var session = new MiniCLR.Debugger.DebugSession(vm);
        session.AddGlobalBreakpoint(3);
        vm.Run();
        Assert.That(session.IsPaused, Is.True, "应命中第 3 行断点");

        var result = session.Continue();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("6"));
    }

    [Test]
    public void EmptyMethodBodyStillTerminates()
    {
        var output = TestHost.Run("""
            class Noop { void Do() { } int Zero() { return 0; } }
            Noop n = new Noop();
            n.Do();
            print(n.Zero());
            """);

        Assert.That(output, Is.EqualTo("0"));
    }

    [Test]
    public void SingleArgumentPrintKeepsNativeType()
    {
        Assert.That(TestHost.Run("print(42);"), Is.EqualTo("42"));
        Assert.That(TestHost.Run("print(4.5);"), Is.EqualTo("4.5"));
        Assert.That(TestHost.Run("print(true);"), Is.EqualTo("true"));
        Assert.That(TestHost.Run("print('z');"), Is.EqualTo("z"));
    }

    [Test]
    public void ConstructorsWithParametersReceiveArguments()
    {
        var output = TestHost.Run("""
            class Point { int x; int y; Point(int a, int b) { x = a; y = b; } int Sum() { return x + y; } }
            Point p = new Point(3, 4);
            print(p.Sum());
            """);

        Assert.That(output, Is.EqualTo("7"));
    }

    [Test]
    public void FloatVariablesDoNotClobberNeighbours()
    {
        // float 占 2 个槽：LdLoc/StLoc 必须按宽度搬运，否则会破坏相邻变量。
        var output = TestHost.Run("""
            float a = 1.5;
            int b = 7;
            float c = 2.5;
            print(a + c);
            print(":");
            print(b);
            """);

        Assert.That(output, Is.EqualTo("4:7"));
    }

    [Test]
    public void FloatArraysUseTwoSlotsPerElement()
    {
        var output = TestHost.Run("""
            float[] data = new float[3];
            data[0] = 1.0;
            data[1] = 2.0;
            data[2] = 3.0;
            float total = 0.0;
            foreach (float v in data) { total = total + v; }
            print(total);
            """);

        Assert.That(output, Is.EqualTo("6"));
    }

    [Test]
    public void ForeachOverStringIteratesCharacters()
    {
        var output = TestHost.Run("""
            string text = "abc";
            foreach (char ch in text) { print(ch); }
            """);

        Assert.That(output, Is.EqualTo("abc"));
    }

    [Test]
    public void ForeachAsLastStatementStillTerminates()
    {
        // 循环体代码以 Br 结尾时，方法体末尾仍必须补 Ret，否则跳转目标越界。
        var output = TestHost.Run("""
            int[] values = new int[2];
            values[0] = 4;
            values[1] = 5;
            int sum = 0;
            foreach (int v in values) { sum += v; }
            print(sum);
            """);

        Assert.That(output, Is.EqualTo("9"));
    }

    [Test]
    public void SubclassInheritsInterfaceImplementation()
    {
        // 子类未重写接口方法时必须沿用基类的实现（虚方法表从基类复制）。
        var output = TestHost.Run("""
            interface IShape { int Area(); }
            class Base implements IShape { int size; Base(int s) { size = s; } int Area() { return size * size; } }
            class Derived extends Base { Derived(int s) : base(s) { } }
            Derived d = new Derived(4);
            IShape shape = d;
            print(shape.Area());
            """);

        Assert.That(output, Is.EqualTo("16"));
    }

    [Test]
    public void VirtualAndInterfaceSlotsDoNotCollide()
    {
        var output = TestHost.Run("""
            interface IShape { int Area(); }
            class Shape { virtual int Sides() { return 0; } }
            class Rect extends Shape implements IShape
            {
                int w;
                int h;
                Rect(int a, int b) { w = a; h = b; }
                override int Sides() { return 4; }
                int Area() { return w * h; }
            }
            Rect r = new Rect(3, 4);
            Shape asShape = r;
            IShape asInterface = r;
            print(asShape.Sides());
            print(" ");
            print(asInterface.Area());
            """);

        Assert.That(output, Is.EqualTo("4 12"));
    }

    [Test]
    public void NestedScopesAllowShadowing()
    {
        var output = TestHost.Run("""
            int x = 1;
            if (x > 0) { int x = 2; print(x); }
            print(x);
            """);

        Assert.That(output, Is.EqualTo("21"));
    }
}
