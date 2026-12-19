namespace MiniCLR.Tests;

/// <summary>三元表达式与插值字符串的语法、绑定和执行回归。</summary>
[TestFixture]
public sealed class SyntaxFeatureTests
{
    [Test]
    public void VerbatimStringPreservesBackslashesAndDoubledQuotes()
    {
        var output = TestHost.Run("print(@\"C:\\work\\\"\"name\"\"\");");
        Assert.That(output, Is.EqualTo("C:\\work\\\"name\""));
    }

    [Test]
    public void ConditionalExpressionEvaluatesOnlySelectedBranch()
    {
        var output = TestHost.Run("bool choose = true; int selected = 0; int value = choose ? (selected = 7) : (selected = 9); print(value); print(selected);");
        Assert.That(output, Is.EqualTo("77"));
    }

    [Test]
    public void ConditionalExpressionSupportsNestedExpressions()
    {
        var output = TestHost.Run("int value = 2; print(value < 1 ? \"low\" : value < 3 ? \"middle\" : \"high\");");
        Assert.That(output, Is.EqualTo("middle"));
    }

    [Test]
    public void InterpolatedStringFormatsExpressionsAndEscapedBraces()
    {
        var output = TestHost.Run("int count = 3; string name = \"MiniCLR\"; print($\"literal {{0}} {{{name}}} count={count}\");");
        Assert.That(output, Is.EqualTo("literal {0} {MiniCLR} count=3"));
    }

    [Test]
    public void InterpolatedStringCanContainTernaryExpression()
    {
        var output = TestHost.Run("bool enabled = false; print($\"state={(enabled ? \"on\" : \"off\")}\");");
        Assert.That(output, Is.EqualTo("state=off"));
    }

    [Test]
    public void NestedInterpolationPreservesInnerBracesAndQuotes()
    {
        var output = TestHost.Run("""
            print($"outer={$"inner={'}'}:{"a}"}"}");
            """);
        Assert.That(output, Is.EqualTo("outer=inner=}:a}"));
    }

    [TestCase("print($\"unmatched }\");")]
    [TestCase("print($\"{print(1)}\");")]
    [TestCase("int x = 1 ? 2 : 3;")]
    [TestCase("true ? print(1) : print(2);")]
    public void InvalidConditionalOrInterpolationIsDiagnosed(string source)
    {
        var result = MiniCLR.Core.Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics, Is.Not.Empty);
    }
}
