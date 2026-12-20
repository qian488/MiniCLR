using MiniCLR.Core;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class GenericVirtualMethodTests
{
    [Test]
    public void VirtualGenericSpecializationsDispatchThroughBaseAndDerivedTypes()
    {
        var output = TestHost.Run("""
            class Base {
                virtual T Pick<T>(T value, T unused) { print("base"); return value; }
                virtual int Pick(int value) { return value; }
            }
            class Middle extends Base {
                override U Pick<U>(U unused, U value) { print("middle"); return value; }
            }
            class Leaf extends Middle {
                override V Pick<V>(V value, V second) { print("leaf"); return base.Pick<V>(second, value); }
            }
            Base first = new Leaf();
            Middle second = new Leaf();
            Leaf third = new Leaf();
            print(first.Pick(1.5, 2.5));
            print(second.Pick<string>("one", "two"));
            print(third.Pick(8, 9));
            print(first.Pick(4));
            """);

        Assert.That(output, Is.EqualTo("leafmiddle1.5leafmiddleoneleafmiddle84"));
    }

    [Test]
    public void VirtualOverloadSelectionIgnoresInapplicableGenericCandidates()
    {
        var output = TestHost.Run("""
            class Base {
                virtual int Choose<T>(T value) where T : struct { return 1; }
                virtual int Choose<T, U>(T first, U second) { return 2; }
                virtual int Choose(string value) { return 3; }
            }
            class Derived extends Base {
                override int Choose<V>(V value) { return 4; }
            }
            Base value = new Derived();
            print(value.Choose("text"), value.Choose<float>(1.5), value.Choose<int, string>(1, "text"), value.Choose(2));
            """);

        Assert.That(output, Is.EqualTo("3424"));
    }

    [Test]
    public void InheritedGenericInterfaceContractDispatchesToMostDerivedOverride()
    {
        var output = TestHost.Run("""
            interface ISelection { T Pick<T>(T first, T second); }
            interface IChild extends ISelection { }
            class Base implements IChild {
                virtual U Pick<U>(U first, U second) { print("base"); return first; }
            }
            class Child extends Base {
                override V Pick<V>(V first, V second) { print("child"); return second; }
            }
            ISelection first = new Child();
            IChild second = new Child();
            print(first.Pick<float>(1.5, 2.5));
            print(second.Pick("a", "b"));
            """);

        Assert.That(output, Is.EqualTo("child2.5childb"));
    }

    [Test]
    public void GenericInterfaceDispatchPreservesClosedOuterBindingsAndVariance()
    {
        var output = TestHost.Run("""
            interface IFactory<out T> { T Make<U>(U marker); }
            class Factory implements IFactory<string> {
                string Make<U>(U marker) { print(marker); return "result"; }
            }
            IFactory<string> factory = new Factory();
            IFactory<object> widened = factory;
            print(widened.Make<int>(3) as string);
            """);

        Assert.That(output, Is.EqualTo("3result"));
    }

    [Test]
    public void GenericMethodTypeParameterShadowsVariantInterfaceParameter()
    {
        var output = TestHost.Run("""
            interface IReader<out T> { T Echo<T>(T value); }
            class Reader implements IReader<string> { U Echo<U>(U value) { return value; } }
            IReader<object> reader = new Reader();
            print(reader.Echo(1.5), reader.Echo("text"));
            """);

        Assert.That(output, Is.EqualTo("1.5text"));
    }

    [Test]
    public void GenericVirtualAndInterfaceCallsPreserveManagedReferences()
    {
        var output = TestHost.Run("""
            interface IStore {
                T Write<T>(T input, T destination);
                T Write<T>(T input, ref T destination);
                void Save<T>(T input, out T destination);
            }
            class Base implements IStore {
                T Write<T>(T input, T destination) { return destination; }
                virtual T Write<T>(T input, ref T destination) { destination = input; return destination; }
                void Save<T>(T input, out T destination) { destination = input; }
            }
            class Derived extends Base {
                override U Write<U>(U input, ref U destination) {
                    print("derived");
                    return base.Write<U>(input, ref destination);
                }
            }
            Base instance = new Derived();
            IStore contract = instance;
            float number = 1.0;
            string text = null;
            print(instance.Write(2.5, ref number), number, contract.Write("ignored", "value"));
            print(contract.Write("written", ref text), text);
            contract.Save("saved", out text);
            print(text);
            """);

        Assert.That(output, Is.EqualTo("derived2.52.5valuederivedwrittenwrittensaved"));
    }

    [Test]
    public void BoxedStructDispatchesClosedGenericInterfaceMethods()
    {
        var output = TestHost.Run("""
            interface ICounter { T Track<T>(T value); int Count(); }
            struct Counter implements ICounter {
                int count;
                T Track<T>(T value) { count++; return value; }
                int Count() { return count; }
            }
            Counter original = new Counter();
            ICounter receiver = original;
            print(receiver.Track(1.5), receiver.Track("text"), receiver.Count(), original.Count());
            """);

        Assert.That(output, Is.EqualTo("1.5text20"));
    }

    [Test]
    public void GenericVirtualCallsCanReenterTheirOwnSpecialization()
    {
        var output = TestHost.Run("""
            class Base { virtual T Repeat<T>(int times, T value) { return value; } }
            class Derived extends Base {
                override U Repeat<U>(int times, U value) {
                    if (times == 0) { return value; }
                    print(times);
                    return this.Repeat(times - 1, value);
                }
            }
            Base instance = new Derived();
            print(instance.Repeat(3, "done"));
            """);

        Assert.That(output, Is.EqualTo("321done"));
    }

    [Test]
    public void OverrideInheritsConstraintsFromGenericBaseDefinition()
    {
        var output = TestHost.Run("""
            class Base { virtual T Make<T>() where T : new() { return new T(); } }
            class Derived extends Base { override U Make<U>() { print("derived"); return new U(); } }
            Derived builder = new Derived();
            print(builder.Make<int>());
            """);
        Assert.That(output, Is.EqualTo("derived0"));

        var result = Compiler.Compile("""
            class Base { virtual T Accept<T>(T value) where T : struct { return value; } }
            class Derived extends Base { override U Accept<U>(U value) { return value; } }
            Derived instance = new Derived();
            print(instance.Accept("invalid"));
            """);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == DiagnosticCodes.TypeMismatch &&
            diagnostic.Message.Contains("约束", StringComparison.Ordinal)), Is.True);
    }

    [TestCase("interface I { T Echo<T>(T value); } class C implements I { int Echo(int value) { return value; } }", DiagnosticCodes.MissingInterfaceImplementation)]
    [TestCase("interface I { T Echo<T>(T value); } class C implements I { U Echo<U>(U value) where U : class { return value; } }", DiagnosticCodes.MissingInterfaceImplementation)]
    [TestCase("class A { virtual T Echo<T>(T value) { return value; } } class B extends A { override int Echo<T>(T value) { return 1; } }", DiagnosticCodes.TypeMismatch)]
    [TestCase("class A { T Echo<T>(T value) { return value; } U Echo<U>(U value) { return value; } }", DiagnosticCodes.DuplicateDeclaration)]
    [TestCase("class A { virtual void Echo<T>(ref T value) { } } class B extends A { override void Echo<U>(out U value) { } }", DiagnosticCodes.DuplicateModifier)]
    [TestCase("interface I { void Echo<T>(ref T value); } class C implements I { void Echo<U>(out U value) { } }", DiagnosticCodes.MissingInterfaceImplementation)]
    [TestCase("interface I { void Echo<T>(ref T value); void Echo<U>(out U value); }", DiagnosticCodes.DuplicateDeclaration)]
    [TestCase("interface I<out T> { void Echo<U>(U value) where U : T; }", DiagnosticCodes.InvalidConversion)]
    [TestCase("interface I<in T> { void Echo<U>(ref T value); }", DiagnosticCodes.InvalidConversion)]
    public void InvalidGenericVirtualSignaturesProduceDiagnostics(string source, string code)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Code), Does.Contain(code));
    }
}
