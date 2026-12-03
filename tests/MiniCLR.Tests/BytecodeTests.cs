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
        var program = TestHost.Compile("int i = 0; while (i < 3) { i++; } print(i);");

        foreach (var method in program.Methods)
        {
            for (var pc = 0; pc < method.Instructions.Count; pc++)
            {
                var instruction = method.Instructions[pc];
                if (instruction.OpCode is OpCode.Br or OpCode.BrTrue or OpCode.BrFalse)
                {
                    var target = pc + 1 + instruction.Operand;
                    Assert.That(target, Is.InRange(0, method.Instructions.Count),
                        method.Name + " pc=" + pc + " target=" + target);
                }
            }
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
