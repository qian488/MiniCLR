namespace MiniCLR.Tests;

[TestFixture]
public sealed class TopLevelFunctionTests
{
    [Test]
    public void TopLevelFunctionsAreCompiledIntoTheProgramType()
    {
        var output = TestHost.Run("int Add(int left, int right) { return left + right; } print(Add(2, 3));");
        Assert.That(output, Is.EqualTo("5"));
    }

    [Test]
    public void TopLevelFunctionsCanCallEachOtherRecursively()
    {
        var output = TestHost.Run("int Fact(int value) { if (value <= 1) { return 1; } return value * Fact(value - 1); } print(Fact(5));");
        Assert.That(output, Is.EqualTo("120"));
    }

    [Test]
    public void GenericTopLevelFunctionUsesTheSameTypeInferenceAsClassMethods()
    {
        var output = TestHost.Run("T Identity<T>(T value) { return value; } print(Identity(12));");
        Assert.That(output, Is.EqualTo("12"));
    }

    [Test]
    public void RuntimeErrorRetainsTheColumnOfTheThrowingStatement()
    {
        var (_, _, result) = TestHost.RunWithVm("int zero = 0; print(3 / zero);");
        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics[0].Span.StartLine, Is.EqualTo(1));
        Assert.That(result.Diagnostics[0].Span.StartColumn, Is.EqualTo(15));
    }
}
