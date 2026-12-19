namespace MiniCLR.Tests;

[TestFixture]
public sealed class NamespaceTests
{
    [Test]
    public void QualifiedNamesDistinguishTypesAcrossNamespaces()
    {
        var output = TestHost.Run("""
            namespace First.Tools { class Box { int Value() { return 4; } } }
            namespace Second.Tools { class Box { int Value() { return 9; } } }
            First.Tools.Box first = new First.Tools.Box();
            Second.Tools.Box second = new Second.Tools.Box();
            print(first.Value());
            print(second.Value());
            """);

        Assert.That(output, Is.EqualTo("49"));
    }

    [Test]
    public void NestedNamespacesResolveSiblingTypesAndQualifiedStaticMethods()
    {
        var output = TestHost.Run("""
            namespace Library {
                class Base { int Read() { return 6; } }
                namespace Data {
                    class Derived extends Base { }
                    class Factory {
                        static int Read() { Derived value = new Derived(); return value.Read(); }
                    }
                }
            }
            print(Library.Data.Factory.Read());
            """);

        Assert.That(output, Is.EqualTo("6"));
    }

    [Test]
    public void UsingImportsExposeTypesAndStaticMembers()
    {
        var output = TestHost.Run("""
            using Lib.Tools;
            namespace Lib.Tools { class Box { static int Read() { return 8; } } }
            print(Box.Read());
            """);
        Assert.That(output, Is.EqualTo("8"));
    }
}
