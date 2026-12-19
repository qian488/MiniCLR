using MiniCLR.Core;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class GenericInterfaceVarianceTests
{
    [Test]
    public void InheritedCovariantInterfaceDispatchesMethodsAndGetters()
    {
        var output = TestHost.Run("""
            class Animal { int number; }
            class Dog extends Animal { }
            interface IReader<out T> { T Read(); T Value { get; } }
            interface IChild<out T> extends IReader<T> { }
            class Reader implements IChild<Dog> {
                Dog Read() { return new Dog() { number = 4 }; }
                Dog Value { get { return new Dog() { number = 2 }; } }
            }
            IChild<Animal> child = new Reader();
            IReader<Animal> reader = child;
            print(child.Read().number, reader.Value.number);
            """);
        Assert.That(output, Is.EqualTo("42"));
    }

    [Test]
    public void ContravariantInterfaceDispatchesMethodsAndSetters()
    {
        var output = TestHost.Run("""
            class Animal { int number; }
            class Dog extends Animal { }
            interface IWriter<in T> { void Write(T value); T Value { set; } }
            class Writer implements IWriter<Animal> {
                int total;
                void Write(Animal item) { total += item.number; }
                Animal Value { set { total += value.number; } }
            }
            Writer writer = new Writer();
            IWriter<Dog> view = writer;
            Dog dog = new Dog() { number = 3 };
            view.Write(dog);
            view.Value = dog;
            print(writer.total);
            """);
        Assert.That(output, Is.EqualTo("6"));
    }

    [Test]
    public void ExactInterfaceWinsAndVariantPathsFollowDeclarationOrder()
    {
        var output = TestHost.Run("""
            class Animal { }
            interface IPet { }
            class Dog extends Animal implements IPet { }
            interface IPick<in T> { int Pick(T input); }
            class Picker implements IPick<Animal>, IPick<IPet> {
                int Pick(Animal value) { return 1; }
                int Pick(IPet value) { return 2; }
            }
            class Exact extends Picker implements IPick<Dog> { int Pick(Dog value) { return 3; } }
            IPick<Dog> viaVariant = new Picker();
            IPick<Dog> exact = new Exact();
            IPick<IPet> other = new Exact();
            Dog dog = new Dog();
            print(viaVariant.Pick(dog), exact.Pick(dog), other.Pick(dog));
            """);
        Assert.That(output, Is.EqualTo("132"));
    }

    [Test]
    public void VariantRuntimeChecksAndDispatchKeepOverrides()
    {
        var output = TestHost.Run("""
            class Animal { int number; }
            class Dog extends Animal { }
            interface IMake<out T> { T Make(); }
            class Factory implements IMake<Dog> {
                virtual Dog Make() { return new Dog() { number = 1 }; }
            }
            class Derived extends Factory {
                override Dog Make() { return new Dog() { number = 2 }; }
            }
            object box = new Derived();
            print(box is IMake<Animal>, box is IMake<int>);
            IMake<Animal> viaAs = box as IMake<Animal>;
            IMake<Animal> viaCast = (IMake<Animal>)box;
            print(viaAs.Make().number, viaCast.Make().number, (box as IMake<string>) == null);
            """);
        Assert.That(output, Is.EqualTo("truefalse22true"));
    }

    [Test]
    public void InterleavedTypesShareVarianceRulesThroughNestedSignatures()
    {
        var output = TestHost.Run("""
            delegate void Act<in T>(T value);
            interface IFactory<in T> { Act<T> Get(); }
            class Factory implements IFactory<object> {
                Act<object> Get() { return value => print(value == null); }
            }
            IFactory<string> factory = new Factory();
            factory.Get()("a");
            """);
        Assert.That(output, Is.EqualTo("false"));
    }

    [TestCase("interface Broken<out T> { void Set(T value); }")]
    [TestCase("interface Broken<in T> { T Get(); }")]
    [TestCase("interface Broken<out T> { T Value { get; set; } }")]
    [TestCase("interface Broken<in T> { T Value { get; } }")]
    [TestCase("interface IWrite<in T> { } interface Broken<out T> extends IWrite<T> { }")]
    [TestCase("interface IPlain<T> { } interface Broken<out T> extends IPlain<T> { }")]
    [TestCase("interface Broken<out T> { T[] Get(); }")]
    public void InvalidInterfaceVariancePositionsAreDiagnosed(string source)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Message.Contains("变异方向")), Is.True);
    }

    [TestCase("interface IMake<out T> { } IMake<int> source = null; IMake<float> target = source;")]
    [TestCase("interface IMake<out T> { } IMake<object> source = null; IMake<string> target = source;")]
    [TestCase("interface IMake<T> { } IMake<string> source = null; IMake<object> target = source;")]
    public void InvalidVariantConversionsAreDiagnosed(string source)
    {
        Assert.That(Compiler.Compile(source).Value, Is.Null);
    }
}
