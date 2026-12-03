using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;
using MiniCLR.Core.Parsing;

namespace MiniCLR.Tests;

/// <summary>阶段 2：语法分析器测试（AST 形状与错误恢复）。</summary>
[TestFixture]
public class ParserTests
{
    private static (ProgramNode Program, DiagnosticBag Bag) Parse(string source)
    {
        var bag = new DiagnosticBag();
        var program = Parser.Parse(Lexer.Tokenize(source, bag), bag);
        return (program, bag);
    }

    [Test]
    public void ParsesClassWithFieldAndMethod()
    {
        var (program, bag) = Parse("class Player { int hp = 100; void TakeDamage(int damage) { hp = hp - damage; } }");

        Assert.That(bag.HasErrors, Is.False, string.Join("; ", bag.Items));
        Assert.That(program.Types, Has.Count.EqualTo(1));
        var player = program.Types[0];
        Assert.That(player.Name, Is.EqualTo("Player"));
        Assert.That(player.Members, Has.Count.EqualTo(2));
        Assert.That(player.Members[0], Is.InstanceOf<FieldDeclaration>());
        Assert.That(player.Members[1], Is.InstanceOf<MethodDeclaration>());
    }

    [Test]
    public void ParsesTopLevelStatements()
    {
        var (program, bag) = Parse("int x = 1; print(x);");

        Assert.That(bag.HasErrors, Is.False);
        Assert.That(program.TopLevelStatements, Has.Count.EqualTo(2));
        Assert.That(program.TopLevelStatements[0], Is.InstanceOf<VariableDeclarationStatement>());
        Assert.That(program.TopLevelStatements[1], Is.InstanceOf<ExpressionStatement>());
    }

    [Test]
    public void ParsesBinaryPrecedence()
    {
        var (program, _) = Parse("int x = 1 + 2 * 3;");
        var declaration = (VariableDeclarationStatement)program.TopLevelStatements[0];
        var binary = (BinaryExpression)declaration.Initializer!;

        Assert.That(binary.Operator, Is.EqualTo(BinaryOperator.Add));
        Assert.That(binary.Right, Is.InstanceOf<BinaryExpression>());
        Assert.That(((BinaryExpression)binary.Right).Operator, Is.EqualTo(BinaryOperator.Multiply));
    }

    [Test]
    public void ParsesControlFlowStatements()
    {
        var (program, bag) = Parse("""
            int i = 0;
            while (i < 3) { i++; }
            for (int j = 0; j < 2; j++) { print(j); }
            if (i > 0) { print("yes"); } else { print("no"); }
            """);

        Assert.That(bag.HasErrors, Is.False, string.Join("; ", bag.Items));
        Assert.That(program.TopLevelStatements[1], Is.InstanceOf<WhileStatement>());
        Assert.That(program.TopLevelStatements[2], Is.InstanceOf<ForStatement>());
        Assert.That(program.TopLevelStatements[3], Is.InstanceOf<IfStatement>());
    }

    [Test]
    public void ParsesArrayCreationAndIndexing()
    {
        var (program, bag) = Parse("int[] a = new int[3]; a[0] = 7;");

        Assert.That(bag.HasErrors, Is.False, string.Join("; ", bag.Items));
        Assert.That(program.TopLevelStatements[0], Is.InstanceOf<VariableDeclarationStatement>());
        Assert.That(program.TopLevelStatements[1], Is.InstanceOf<ExpressionStatement>());
    }

    [Test]
    public void ParsesConstructorWithMatchingClassName()
    {
        var (program, bag) = Parse("class Point { int x; Point(int v) { x = v; } }");

        Assert.That(bag.HasErrors, Is.False, string.Join("; ", bag.Items));
        var members = program.Types[0].Members;
        Assert.That(members.OfType<MethodDeclaration>().Single().Name, Is.EqualTo("Point"));
    }

    [Test]
    public void ReportsUnsupportedTernaryButRecovers()
    {
        var (program, bag) = Parse("int x = 1; int y = 2; int z = x > y ? 1 : 2; print(x);");

        Assert.That(bag.HasErrors, Is.True);
        Assert.That(bag.Items.Select(d => d.Code), Does.Contain(DiagnosticCodes.UnexpectedToken));
        Assert.That(program.TopLevelStatements.Count, Is.GreaterThanOrEqualTo(3));
    }

    [Test]
    public void ReportsMissingSemicolon()
    {
        var (_, bag) = Parse("int x = 1");

        Assert.That(bag.HasErrors, Is.True);
        Assert.That(bag.Items.Select(d => d.Code), Does.Contain(DiagnosticCodes.ExpectedToken));
    }

    [Test]
    public void ParsesInterfaceImplementation()
    {
        var (program, bag) = Parse("interface IShape { int Area(); } class Sq implements IShape { int Area() { return 1; } }");

        Assert.That(bag.HasErrors, Is.False, string.Join("; ", bag.Items));
        var sq = program.Types.Single(t => t.Name == "Sq");
        Assert.That(sq.Interfaces.Select(i => i.Name), Does.Contain("IShape"));
    }

    [Test]
    public void TracksSourceLines()
    {
        var (program, _) = Parse("int a = 1;\nint b = 2;\nint c = 3;");
        var third = program.TopLevelStatements[2];

        Assert.That(third.Span.StartLine, Is.EqualTo(3));
    }
}
