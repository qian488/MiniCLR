namespace MiniCLR.Core.Ast;

public sealed record QueryExpression : Expression
{
    public required QueryFrom From { get; init; }
    public required QueryBody Body { get; init; }
}

public sealed record QueryBody : AstNode
{
    public required IReadOnlyList<QueryClause> Clauses { get; init; }
    public required Expression Selector { get; init; }
    public Expression? GroupKey { get; init; }
    public string? ContinuationName { get; init; }
    public QueryBody? Continuation { get; init; }
}

public abstract record QueryClause : AstNode;

public sealed record QueryFrom(string Name, TypeReference? Type, Expression Source) : QueryClause;

public sealed record QueryLet(string Name, Expression Value) : QueryClause;

public sealed record QueryWhere(Expression Predicate) : QueryClause;

public sealed record QueryJoin(string Name, TypeReference? Type, Expression Source, Expression LeftKey, Expression RightKey, string? Into) : QueryClause;

public sealed record QueryOrdering(Expression Key, bool Descending) : AstNode;

public sealed record QueryOrderBy(IReadOnlyList<QueryOrdering> Orderings) : QueryClause;
