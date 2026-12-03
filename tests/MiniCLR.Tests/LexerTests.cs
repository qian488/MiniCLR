using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;

namespace MiniCLR.Tests;

/// <summary>阶段 1：词法分析器测试。</summary>
[TestFixture]
public class LexerTests
{
    private static IReadOnlyList<Token> Lex(string source) => Lexer.Tokenize(source, new DiagnosticBag());

    [Test]
    public void TokenizesKeywordsIdentifiersAndPunctuation()
    {
        var tokens = Lex("class Player { int hp = 100; }");
        var kinds = tokens.Select(t => t.Kind).ToArray();

        Assert.That(kinds, Is.EqualTo(new[]
        {
            TokenKind.KwClass,
            TokenKind.Identifier,
            TokenKind.LeftBrace,
            TokenKind.KwInt,
            TokenKind.Identifier,
            TokenKind.Equal,
            TokenKind.IntLiteral,
            TokenKind.Semicolon,
            TokenKind.RightBrace,
            TokenKind.EndOfFile,
        }));
    }

    [Test]
    public void NumberLiteralsKeepValues()
    {
        var tokens = Lex("42 3.5 0.25 7");
        var numbers = tokens.Where(t => t.Kind is TokenKind.IntLiteral or TokenKind.FloatLiteral).ToArray();

        Assert.That(numbers, Has.Length.EqualTo(4));
        Assert.That(numbers[0].IntValue, Is.EqualTo(42));
        Assert.That(numbers[1].FloatValue, Is.EqualTo(3.5));
        Assert.That(numbers[2].FloatValue, Is.EqualTo(0.25));
        Assert.That(numbers[3].IntValue, Is.EqualTo(7));
    }

    [Test]
    public void StringLiteralSupportsEscapes()
    {
        var token = Lex("\"a\\nb\\t\\\"c\\\"\"").First(t => t.Kind == TokenKind.StringLiteral);

        Assert.That(token.Text, Is.EqualTo("a\nb\t\"c\""));
    }

    [Test]
    public void CharLiteralIsRecognized()
    {
        var tokens = Lex("'A' '\\n'");

        Assert.That(tokens[0].Kind, Is.EqualTo(TokenKind.CharLiteral));
        Assert.That((char)tokens[0].IntValue, Is.EqualTo('A'));
        Assert.That(tokens[1].Kind, Is.EqualTo(TokenKind.CharLiteral));
        Assert.That((char)tokens[1].IntValue, Is.EqualTo('\n'));
    }

    [Test]
    public void CommentsAreSkipped()
    {
        var tokens = Lex("""
            // 行注释
            int x = 1; /* 块注释
            跨行 */ int y = 2;
            """);

        var names = tokens.Where(t => t.Kind is TokenKind.Identifier or TokenKind.KwInt).Select(t => t.Text).ToArray();
        Assert.That(names, Is.EqualTo(new[] { "int", "x", "int", "y" }));
    }

    [Test]
    public void OperatorsAreDistinctTokens()
    {
        var kinds = Lex("== != <= >= && || ++ -- += -= *= /= ?? !")
            .Select(t => t.Kind)
            .Where(k => k != TokenKind.EndOfFile)
            .ToArray();

        Assert.That(kinds, Is.EqualTo(new[]
        {
            TokenKind.EqualEqual,
            TokenKind.BangEqual,
            TokenKind.LessEqual,
            TokenKind.GreaterEqual,
            TokenKind.AmpAmp,
            TokenKind.PipePipe,
            TokenKind.PlusPlus,
            TokenKind.MinusMinus,
            TokenKind.PlusEqual,
            TokenKind.MinusEqual,
            TokenKind.StarEqual,
            TokenKind.SlashEqual,
            TokenKind.QuestionQuestion,
            TokenKind.Bang,
        }));
    }

    [Test]
    public void UnterminatedStringReportsDiagnostic()
    {
        var bag = new DiagnosticBag();
        Lexer.Tokenize("string s = \"oops;", bag);

        Assert.That(bag.HasErrors, Is.True);
        Assert.That(bag.Items.Select(d => d.Code), Does.Contain(DiagnosticCodes.UnterminatedString));
    }

    [Test]
    public void TracksLineAndColumn()
    {
        var tokens = Lex("int a;\nint b;");
        var second = tokens.First(t => t.Kind == TokenKind.Identifier && t.Text == "b");

        Assert.That(second.Span.StartLine, Is.EqualTo(2));
        Assert.That(second.Span.StartColumn, Is.EqualTo(5));
    }
}
