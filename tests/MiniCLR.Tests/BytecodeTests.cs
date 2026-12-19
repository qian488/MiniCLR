using MiniCLR.Core.Bytecode;
using MiniCLR.Core.Semantics;

namespace MiniCLR.Tests;

/// <summary>阶段 4：中间表示 / 字节码生成测试。</summary>
[TestFixture]
public class BytecodeTests
{
    [Test]
    public void EntryPointIsFirstMethod()
    {
        var program = TestHost.Compile("print(1);");
        Assert.That(program.Image.Methods[0].Name, Is.EqualTo(MethodSymbol.EntryPointName));
        Assert.That(program.Methods[0].Instructions.Select(i => i.OpCode), Does.Contain(OpCode.Print));
    }

    [Test]
    public void ImageInterningPreservesFirstRegistrationAndExistingEquality()
    {
        var image = new ImageData();
        var ints = TypeSymbol.MakeArray(TypeSymbol.Int);

        Assert.That(image.GetTypeInfoIndex(null), Is.EqualTo(-1));
        Assert.That(image.GetTypeInfoIndex(ints), Is.EqualTo(0));
        Assert.That(image.GetTypeInfoIndex(TypeSymbol.Int), Is.EqualTo(1));
        Assert.That(image.GetTypeInfoIndex(TypeSymbol.MakeArray(TypeSymbol.Int)), Is.EqualTo(0));
        Assert.That(image.TypeInfos, Is.EqualTo(new[] { ints, TypeSymbol.Int }));

        Assert.That(image.GetStringIndex("value"), Is.EqualTo(0));
        Assert.That(image.GetStringIndex("Value"), Is.EqualTo(1));
        Assert.That(image.GetStringIndex(new string("value".ToCharArray())), Is.EqualTo(0));
        Assert.That(image.Strings, Is.EqualTo(new[] { "value", "Value" }));

        Assert.That(image.GetDoubleIndex(-0.0), Is.EqualTo(0));
        Assert.That(image.GetDoubleIndex(double.NaN), Is.EqualTo(1));
        Assert.That(image.GetDoubleIndex(0.0), Is.EqualTo(0));
        Assert.That(image.GetDoubleIndex(double.NaN), Is.EqualTo(1));
        Assert.That(BitConverter.DoubleToInt64Bits(image.Doubles[0]), Is.EqualTo(long.MinValue));
    }

    [Test]
    public void EveryMethodEndsWithTerminator()
    {
        var program = TestHost.Compile("""
            class C { int v; int F() { return v; } }
            C c = new C();
            print(c.F());
            """);

        foreach (var method in program.Methods)
        {
            Assert.That(method.Instructions, Is.Not.Empty, method.Name);
            var last = method.Instructions[^1].OpCode;
            Assert.That(
                last is OpCode.Ret or OpCode.RetVal or OpCode.Throw or OpCode.ThrowRuntime or OpCode.Br,
                Is.True,
                method.Name + " 以 " + last + " 结束");
        }
    }

    [Test]
    public void BranchesStayInsideMethod()
    {
        var program = TestHost.Compile("""
            class C {
                void F(bool stop) {
                    int i = 0;
                    while (i < 3) { i++; }
                    if (stop) return;
                }
            }
            """);

        foreach (var method in program.Methods)
        {
            for (var pc = 0; pc < method.Instructions.Count; pc++)
            {
                var instruction = method.Instructions[pc];
                if (instruction.OpCode is OpCode.Br or OpCode.BrTrue or OpCode.BrFalse or OpCode.Leave)
                {
                    var target = pc + 1 + instruction.Operand;
                    Assert.That(target, Is.InRange(0, method.Instructions.Count - 1),
                        method.Name + " pc=" + pc + " target=" + target);
                }
            }
        }
    }

    [Test]
    public void FinallyHasSingleHandlerAndLeaveRoutesReturnsOutsideProtectedRange()
    {
        var program = TestHost.Compile("""
            class C {
                static float F() {
                    try { return 1.5; }
                    catch (exception ex) { return 2.5; }
                    finally { print("cleanup"); }
                }
            }
            print(C.F());
            """);
        var method = program.Methods.Single(m => m.Name == "C.F");
        var catchClause = method.ExceptionClauses.Single(c => c.Kind == ExceptionClauseKind.Catch);
        var finallyClause = method.ExceptionClauses.Single(c => c.Kind == ExceptionClauseKind.Finally);
        Assert.That(catchClause.Start, Is.EqualTo(finallyClause.Start));
        Assert.That(catchClause.End, Is.EqualTo(catchClause.HandlerOffset));
        Assert.That(catchClause.HandlerEnd, Is.EqualTo(finallyClause.End));
        Assert.That(finallyClause.End, Is.EqualTo(finallyClause.HandlerOffset));
        Assert.That(method.Instructions[finallyClause.HandlerEnd - 1].OpCode, Is.EqualTo(OpCode.EndFinally));
        Assert.That(method.Instructions.Count(i => i.OpCode == OpCode.EndFinally), Is.EqualTo(1));
        Assert.That(method.Instructions.Count(i => i.OpCode == OpCode.Print), Is.EqualTo(1));
        Assert.That(method.Instructions.Take(finallyClause.End).Any(i => i.OpCode == OpCode.RetVal), Is.False);
        Assert.That(method.Instructions[^1].OpCode, Is.EqualTo(OpCode.RetVal));

        var leaves = Enumerable.Range(finallyClause.Start, finallyClause.End - finallyClause.Start)
            .Where(pc => method.Instructions[pc].OpCode == OpCode.Leave).ToArray();
        Assert.That(leaves, Has.Length.EqualTo(4));
        foreach (var pc in leaves)
        {
            var target = pc + 1 + method.Instructions[pc].Operand;
            Assert.That(target, Is.InRange(finallyClause.HandlerEnd, method.Instructions.Count - 1));
        }
    }

    [Test]
    public void LocalSlotCountsCoverTemporaries()
    {
        var program = TestHost.Compile("int[] a = new int[3]; int s = 0; foreach (int v in a) { s += v; } print(s);");
        Assert.That(program.Methods[0].LocalSlotCount, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public void ConstructorChainEndsWithReturn()
    {
        var program = TestHost.Compile("class C { int v = 7; } C c = new C(); print(c.v);");
        var index = program.Image.Methods.ToList().FindIndex(m => m.Name.EndsWith(".ctor", StringComparison.Ordinal));

        Assert.That(index, Is.GreaterThanOrEqualTo(0), "存在构造函数");
        var body = program.Methods[index];
        Assert.That(body.Instructions, Is.Not.Empty);
        Assert.That(body.Instructions[^1].OpCode, Is.EqualTo(OpCode.Ret));
    }

    [Test]
    public void DisassemblyRenderingIncludesOperandsAndLines()
    {
        var program = TestHost.Compile("int x = 41; print(x + 1);");
        var instruction = program.Methods[0].Instructions.First(i => i.OpCode == OpCode.Print);

        Assert.That(instruction.ToString(), Does.StartWith("Print"));
        Assert.That(instruction.SourceLine, Is.EqualTo(1));
    }

    [Test]
    public void InlineStringFormatInstructionIsEmitted()
    {
        var program = TestHost.Compile("string s = \"a\" + 1; print(s);");
        Assert.That(program.Methods[0].Instructions.Select(i => i.OpCode), Does.Contain(OpCode.StringFormat));
    }

    [Test]
    public void VirtualCallsUseCallSlot()
    {
        var program = TestHost.Compile("""
            class A { virtual int F() { return 1; } }
            class B extends A { override int F() { return 2; } }
            A a = new B();
            print(a.F());
            """);

        var entry = program.Methods[0];
        Assert.That(entry.Instructions.Select(i => i.OpCode), Does.Contain(OpCode.CallSlot));
    }

    [Test]
    public void IntegerConstantsArePushedDirectly()
    {
        var program = TestHost.Compile("print(42);");
        Assert.That(program.Methods[0].Instructions.Select(i => i.OpCode), Does.Contain(OpCode.LdcI4));
    }

    [Test]
    public void StaticFieldsUseStaticOpcodes()
    {
        var program = TestHost.Compile("class M { static int N = 0; } M.N = 3; print(M.N);");
        var opcodes = program.Methods[0].Instructions.Select(i => i.OpCode).ToList();

        Assert.That(opcodes, Does.Contain(OpCode.StSfld));
        Assert.That(opcodes, Does.Contain(OpCode.LdSfld));
    }
}
