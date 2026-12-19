using MiniCLR.Core;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Tests;

/// <summary>语言扩展测试：switch、params 与单态泛型类。</summary>
[TestFixture]
public class LanguageFeatureTests
{
    private static IReadOnlyList<Diagnostic> Diagnose(string source) => Compiler.Compile(source).Diagnostics;

    // ============================================================ switch ============================================================

    [Test]
    public void SwitchSelectsMatchingCaseAndDefault()
    {
        var output = TestHost.Run("""
            int x = 2;
            switch (x)
            {
                case 1:
                    print("one");
                    break;
                case 2:
                    print("two");
                    break;
                default:
                    print("other");
                    break;
            }
            switch (9)
            {
                case 1:
                    print("one");
                    break;
                default:
                    print("other");
                    break;
            }
            """);

        Assert.That(output, Is.EqualTo("twoother"));
    }

    [Test]
    public void SwitchWithoutDefaultFallsThroughToEnd()
    {
        var output = TestHost.Run("""
            int x = 5;
            string result = "none";
            switch (x)
            {
                case 1:
                    result = "one";
                    break;
                case 2:
                    result = "two";
                    break;
            }
            print(result);
            """);

        Assert.That(output, Is.EqualTo("none"));
    }

    [Test]
    public void SwitchOnStringComparesContent()
    {
        var output = TestHost.Run("""
            string s = "x";
            s = s + "y";
            string result = "?";
            switch (s)
            {
                case "xy":
                    result = "matched";
                    break;
                default:
                    result = "missed";
                    break;
            }
            print(result);
            """);

        Assert.That(output, Is.EqualTo("matched"));
    }

    [Test]
    public void SwitchOnCharAndBool()
    {
        var output = TestHost.Run("""
            char c = 'b';
            switch (c)
            {
                case 'a': print("A"); break;
                case 'b': print("B"); break;
                default: print("?"); break;
            }
            bool flag = true;
            switch (flag)
            {
                case false: print("F"); break;
                case true: print("T"); break;
            }
            """);

        Assert.That(output, Is.EqualTo("BT"));
    }

    [Test]
    public void SwitchSupportsGroupedLabelsAndMethodReturn()
    {
        var output = TestHost.Run("""
            class Classifier
            {
                static string Classify(int n)
                {
                    switch (n)
                    {
                        case 1:
                        case 2:
                        case 3:
                            return "small";
                        case 4:
                        case 5:
                            return "medium";
                        default:
                            return "large";
                    }
                }
            }
            print(Classifier.Classify(2));
            print(Classifier.Classify(4));
            print(Classifier.Classify(100));
            """);

        Assert.That(output, Is.EqualTo("smallmediumlarge"));
    }

    [Test]
    public void SwitchBreakAndContinueInLoop()
    {
        var output = TestHost.Run("""
            int sum = 0;
            for (int i = 0; i < 10; i++)
            {
                switch (i)
                {
                    case 2:
                    case 3:
                        continue;
                    case 6:
                        sum += 100;
                        break;
                    default:
                        sum += i;
                        break;
                }
            }
            print(sum);
            """);

        // i = 0,1,4,5,7,8,9 累加 = 34；i = 6 加 100
        Assert.That(output, Is.EqualTo("134"));
    }

    [Test]
    public void SwitchRejectsFallthroughBetweenCases()
    {
        var codes = Diagnose("""
            int x = 1;
            switch (x)
            {
                case 1:
                    print(1);
                case 2:
                    print(2);
                    break;
            }
            """).Select(d => d.Code);

        Assert.That(codes, Does.Contain(DiagnosticCodes.ControlFlowViolation));
    }

    [Test]
    public void SwitchRejectsDuplicateCaseLabels()
    {
        var codes = Diagnose("""
            int x = 1;
            switch (x)
            {
                case 1: print(1); break;
                case 1: print(2); break;
            }
            """).Select(d => d.Code);

        Assert.That(codes, Does.Contain(DiagnosticCodes.ControlFlowViolation));
    }

    // ============================================================ params ============================================================

    [Test]
    public void ParamsPacksArgumentsIntoArray()
    {
        var output = TestHost.Run("""
            class Aggregator
            {
                static int Sum(params int[] values)
                {
                    int total = 0;
                    foreach (int v in values) { total += v; }
                    return total;
                }

                static int Count(params int[] values)
                {
                    return values.Length;
                }
            }
            int[] data = new int[2];
            data[0] = 4;
            data[1] = 5;
            print(Aggregator.Sum(1, 2, 3));
            print(Aggregator.Sum());
            print(Aggregator.Count(data));
            """);

        Assert.That(output, Is.EqualTo("602"));
    }

    [Test]
    public void ParamsSupportsNormalFormAndElementConversion()
    {
        var output = TestHost.Run("""
            class Printer
            {
                static void Show(string prefix, params float[] numbers)
                {
                    print(prefix);
                    print(numbers.Length);
                    foreach (float n in numbers) { print(n); }
                }
            }
            Printer.Show("a", 1, 2.5);
            Printer.Show("b");
            float[] existing = new float[2];
            existing[0] = 7.5;
            Printer.Show("c", existing);
            """);

        // 末位 0 来自 existing[1] 的默认值 0.0（float 数组默认零值）。
        Assert.That(output, Is.EqualTo("a2" + "12.5" + "b0" + "c2" + "7.50"));
    }

    [Test]
    public void ParamsWorksOnConstructors()
    {
        var output = TestHost.Run("""
            class Bag
            {
                int total;
                Bag(params int[] items)
                {
                    total = 0;
                    foreach (int v in items) { total += v; }
                }
                int Total() { return total; }
            }
            Bag bag = new Bag(3, 4, 5);
            print(bag.Total());
            """);

        Assert.That(output, Is.EqualTo("12"));
    }

    [Test]
    public void ParamsRejectsNonLastParameter()
    {
        var codes = Diagnose("""
            class C
            {
                static void Bad(params int[] values, int extra) { }
            }
            """).Select(d => d.Code);

        Assert.That(codes, Does.Contain(DiagnosticCodes.DuplicateModifier));
    }

    [Test]
    public void ParamsRejectsNonArrayType()
    {
        var codes = Diagnose("""
            class C
            {
                static void Bad(params int value) { }
            }
            """).Select(d => d.Code);

        Assert.That(codes, Does.Contain(DiagnosticCodes.TypeMismatch));
    }

    // ============================================================ 简单泛型容器 ============================================================

    [Test]
    public void GenericClassInstantiatesPerTypeArgument()
    {
        var output = TestHost.Run("""
            class Box<T>
            {
                T value;
                Box(T initial) { value = initial; }
                T Get() { return value; }
                void Set(T next) { value = next; }
            }

            Box<int> ints = new Box<int>(42);
            ints.Set(ints.Get() + 1);
            Box<string> texts = new Box<string>("hi");
            texts.Set(texts.Get() + "!");
            Box<float> reals = new Box<float>(1.5);
            print(ints.Get());
            print(texts.Get());
            print(reals.Get());
            """);

        Assert.That(output, Is.EqualTo("43hi!1.5"));
    }

    [Test]
    public void GenericContainerWithArrayFieldAndMethods()
    {
        var output = TestHost.Run("""
            class MiniStack<T>
            {
                T[] items;
                int count;
                MiniStack()
                {
                    items = new T[4];
                    count = 0;
                }
                void Push(T value)
                {
                    items[count] = value;
                    count++;
                }
                T Pop()
                {
                    count--;
                    return items[count];
                }
                int Count() { return count; }
            }

            MiniStack<int> stack = new MiniStack<int>();
            stack.Push(10);
            stack.Push(20);
            print(stack.Pop());
            print(stack.Count());
            MiniStack<string> names = new MiniStack<string>();
            names.Push("a");
            names.Push("b");
            print(names.Pop() + names.Pop());
            """);

        Assert.That(output, Is.EqualTo("201ba"));
    }

    [Test]
    public void NestedAndSelfReferentialGenericTypes()
    {
        var output = TestHost.Run("""
            class Box<T>
            {
                T value;
                Box(T initial) { value = initial; }
                T Get() { return value; }
            }

            class Pair<A, B>
            {
                A first;
                B second;
                Pair(A a, B b) { first = a; second = b; }
                A First() { return first; }
                B Second() { return second; }
            }

            class Node<T>
            {
                T value;
                Node<T> next;
                Node(T v) { value = v; next = null; }
            }

            Pair<int, string> pair = new Pair<int, string>(7, "seven");
            Box<Box<int>> nested = new Box<Box<int>>(new Box<int>(5));
            Box<int> inner = nested.Get();
            Node<int> node = new Node<int>(3);
            print(pair.First());
            print(pair.Second());
            print(inner.Get());
            print(node.value);
            """);

        Assert.That(output, Is.EqualTo("7seven53"));
    }

    [Test]
    public void GenericTypeMismatchAndArgumentCountDiagnostics()
    {
        var wrongCount = Diagnose("class Box<T> { T value; } Box<int, string> x = null;").Select(d => d.Code);
        Assert.That(wrongCount, Does.Contain(DiagnosticCodes.TypeMismatch));

        var missingArgs = Diagnose("class Box<T> { T value; } Box x = null;").Select(d => d.Code);
        Assert.That(missingArgs, Does.Contain(DiagnosticCodes.UndefinedType));

        var assignMismatch = Diagnose("""
            class Box<T> { T value; Box(T v) { value = v; } }
            Box<int> x = new Box<int>(1);
            Box<string> y = x;
            """).Select(d => d.Code);
        Assert.That(assignMismatch, Does.Contain(DiagnosticCodes.TypeMismatch));
    }
}
