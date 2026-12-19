using MiniCLR.Core;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class GenericDelegateTests
{
    [Test]
    public void GenericDelegatesUseClosedSignaturesFromTheirNamespace()
    {
        var output = TestHost.Run("""
            using Values;
            namespace Values {
                struct Cell<T> { T data; }
                delegate Cell<R> Mapper<T, R>(Cell<T> input);
            }
            Cell<float> Scale(Cell<int> value) { return new Cell<float>(value.data * 2.5); }
            Mapper<int, float> first = Scale;
            Mapper<float, string> describe = v => new Cell<string>($"value={v.data}");
            print(describe(first(new Cell<int>(3))).data);
            """);
        Assert.That(output, Is.EqualTo("value=7.5"));
    }

    [Test]
    public void GenericDelegateConstraintsRejectMismatchedTypeArguments()
    {
        var result = Compiler.Compile("delegate T Factory<T>() where T : class; Factory<int> invalid;");
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Message.Contains("泛型约束")), Is.True);
    }

    [Test]
    public void VariantDelegatesCanBeConvertedAndInvoked()
    {
        var output = TestHost.Run("""
            class Animal { int value; }
            class Dog extends Animal { }
            delegate R Map<in T, out R>(T input);
            Map<Animal, Dog> actual = input => new Dog() { value = input.value + 1 };
            Map<Dog, Animal> view = actual;
            Dog dog = new Dog() { value = 41 };
            print(view(dog).value);
            """);
        Assert.That(output, Is.EqualTo("42"));
    }

    [Test]
    public void RuntimeChecksIncludeVariantDelegateConversions()
    {
        var output = TestHost.Run("""
            class Animal { }
            class Dog extends Animal { }
            delegate T Make<out T>();
            Make<Dog> dog = () => new Dog();
            object boxed = dog;
            print(boxed is Make<Animal>, boxed is Make<int>);
            Make<Animal> fromCast = (Make<Animal>)boxed;
            Make<Animal> fromAs = boxed as Make<Animal>;
            print(fromCast() is Dog, fromAs() is Dog);
            Make<Animal> animal = () => new Animal();
            print((animal as Make<Dog>) == null);
            try { Make<Dog> invalid = (Make<Dog>)animal; } catch { print("failed"); }
            """);
        Assert.That(output, Is.EqualTo("truefalsetruetruetruefailed"));
    }

    [Test]
    public void VarianceComposesThroughNestedDelegateArguments()
    {
        var output = TestHost.Run("""
            delegate void Consume<in T>(T item);
            delegate Consume<T> ConsumerFactory<in T>();
            Consume<object> consumer = value => print(value == null);
            ConsumerFactory<object> broad = () => consumer;
            ConsumerFactory<string> narrow = broad;
            narrow()("value");
            """);
        Assert.That(output, Is.EqualTo("false"));
    }

    [Test]
    public void ExplicitVariantCastSetsStaticTypeForOverloadResolution()
    {
        var output = TestHost.Run("""
            class Animal { }
            class Dog extends Animal { }
            delegate T Make<out T>();
            string Describe(Make<Animal> value) { return "animal"; }
            string Describe(Make<Dog> value) { return "dog"; }
            Make<Dog> source = () => new Dog();
            print(Describe(source), Describe((Make<Animal>)source));
            """);
        Assert.That(output, Is.EqualTo("doganimal"));
    }

    [TestCase("delegate void Broken<out T>(T input);")]
    [TestCase("delegate T Broken<in T>();")]
    [TestCase("class Box<T> { } delegate Box<T> Broken<out T>();")]
    [TestCase("delegate T[] Broken<out T>();")]
    [TestCase("delegate void Sink<in T>(T value); delegate Sink<T> Broken<out T>();")]
    public void InvalidVariancePositionsAreDiagnosed(string source)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Message.Contains("变异方向")), Is.True);
    }

    [TestCase("delegate T Make<out T>(); Make<int> source = () => 1; Make<float> target = source;")]
    [TestCase("class Base { } class Child extends Base { } delegate T Make<T>(); Make<Child> source = () => new Child(); Make<Base> target = source;")]
    [TestCase("class Base { } class Child extends Base { } delegate void Use<in T>(T value); Use<Child> source = v => print(1); Use<Base> target = source;")]
    public void InvalidVariantConversionsAreDiagnosed(string source)
    {
        Assert.That(Compiler.Compile(source).Value, Is.Null);
    }
}
