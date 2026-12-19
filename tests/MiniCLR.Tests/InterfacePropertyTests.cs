using MiniCLR.Core;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class InterfacePropertyTests
{
    [Test]
    public void ReadsAndWritesThroughInterfaceDispatch()
    {
        var output = TestHost.Run("""
            interface IValue { float Value { get; set; } }
            class Storage implements IValue { float Value { get; set; } }
            IValue item = new Storage();
            float assigned = item.Value = 2.5;
            print(item.Value, ",", assigned);
            """);
        Assert.That(output, Is.EqualTo("2.5,2.5"));
    }

    [Test]
    public void InheritedInterfacePropertyDispatches()
    {
        var output = TestHost.Run("""
            interface IValue { int Value { get; set; } }
            interface IChild extends IValue { }
            class Storage implements IChild { int Value { get; set; } }
            IChild item = new Storage();
            item.Value = 9;
            print(item.Value);
            """);
        Assert.That(output, Is.EqualTo("9"));
    }

    [Test]
    public void WriteOnlyInterfacePropertyCanBeAssigned()
    {
        var output = TestHost.Run("""
            interface IWrite { int Value { set; } }
            class Storage implements IWrite {
                int stored;
                int Value { set { stored = value; } }
            }
            Storage storage = new Storage();
            IWrite writer = storage;
            writer.Value = 8;
            print(storage.stored);
            """);
        Assert.That(output, Is.EqualTo("8"));
    }

    [TestCase("interface A { int X { get; set; } } class C implements A { int X { get; } }")]
    [TestCase("interface A { int X { get; } } class C implements A { int X { get; set; } } A a = new C(); a.X = 1;")]
    [TestCase("interface A { int X { set; } } class C implements A { int X { get; set; } } A a = new C(); print(a.X);")]
    public void MissingInterfaceAccessorsAreDiagnosed(string source)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), Is.True);
    }
}
