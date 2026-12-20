using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;
using MiniCLR.Core.Lexing;

namespace MiniCLR.Core.Parsing;

public sealed partial class Parser
{
    private bool IsQueryStart() => IsQueryWord("from") &&
        (Peek().Kind is TokenKind.Identifier or TokenKind.KwInt or TokenKind.KwFloat or TokenKind.KwChar or TokenKind.KwBool or TokenKind.KwString);

    private bool IsQueryWord(string word) => Current.Kind == TokenKind.Identifier && Current.Text == word;

    private bool MatchQueryWord(string word)
    {
        if (!IsQueryWord(word)) return false;
        Advance();
        return true;
    }

    private void ExpectQueryWord(string word)
    {
        if (MatchQueryWord(word)) return;
        Report(DiagnosticCodes.ExpectedToken, "查询表达式需要 '" + word + "'。", Current.Span);
        throw new ParseFailedException();
    }

    private QueryExpression ParseQuery()
    {
        var from = ParseQueryFrom();
        var body = ParseQueryBody();
        return new QueryExpression { From = from, Body = body, Span = from.Span.To(body.Span) };
    }

    private QueryFrom ParseQueryFrom()
    {
        var start = Advance().Span;
        var (name, type) = ParseRangeVariable();
        var source = ParseExpression();
        return new QueryFrom(name, type, source) { Span = start.To(source.Span) };
    }

    private (string Name, TypeReference? Type) ParseRangeVariable()
    {
        var type = Check(TokenKind.Identifier) && Peek().Kind == TokenKind.KwIn ? null : ParseTypeReference();
        var name = Expect(TokenKind.Identifier, "范围变量名");
        Expect(TokenKind.KwIn, "in");
        return (name.Text, type);
    }

    private QueryBody ParseQueryBody()
    {
        var start = Current.Span;
        var clauses = new List<QueryClause>();
        while (true)
        {
            var clauseStart = Current.Span;
            if (IsQueryWord("from"))
            {
                clauses.Add(ParseQueryFrom());
            }
            else if (MatchQueryWord("where"))
            {
                var predicate = ParseExpression();
                clauses.Add(new QueryWhere(predicate) { Span = clauseStart.To(predicate.Span) });
            }
            else if (MatchQueryWord("let"))
            {
                var name = Expect(TokenKind.Identifier, "范围变量名");
                Expect(TokenKind.Equal, "等号");
                var value = ParseExpression();
                clauses.Add(new QueryLet(name.Text, value) { Span = clauseStart.To(value.Span) });
            }
            else if (MatchQueryWord("join"))
            {
                var (name, type) = ParseRangeVariable();
                var source = ParseExpression();
                ExpectQueryWord("on");
                var left = ParseExpression();
                ExpectQueryWord("equals");
                var right = ParseExpression();
                var into = MatchQueryWord("into") ? Expect(TokenKind.Identifier, "范围变量名").Text : null;
                clauses.Add(new QueryJoin(name, type, source, left, right, into) { Span = clauseStart.To(right.Span) });
            }
            else if (MatchQueryWord("orderby"))
            {
                var orderings = new List<QueryOrdering>();
                do
                {
                    var key = ParseExpression();
                    var descending = MatchQueryWord("descending");
                    if (!descending) MatchQueryWord("ascending");
                    orderings.Add(new QueryOrdering(key, descending) { Span = key.Span });
                }
                while (Match(TokenKind.Comma));
                clauses.Add(new QueryOrderBy(orderings) { Span = clauseStart.To(orderings[^1].Span) });
            }
            else
            {
                break;
            }
        }

        var group = MatchQueryWord("group");
        if (!group) ExpectQueryWord("select");
        var selector = ParseExpression();
        Expression? keySelector = null;
        if (group)
        {
            ExpectQueryWord("by");
            keySelector = ParseExpression();
        }

        string? continuationName = null;
        QueryBody? continuation = null;
        if (MatchQueryWord("into"))
        {
            continuationName = Expect(TokenKind.Identifier, "范围变量名").Text;
            continuation = ParseQueryBody();
        }

        return new QueryBody
        {
            Clauses = clauses,
            Selector = selector,
            GroupKey = keySelector,
            ContinuationName = continuationName,
            Continuation = continuation,
            Span = start.To(continuation?.Span ?? keySelector?.Span ?? selector.Span),
        };
    }
}
