using MiniCLR.Core.Ast;

namespace MiniCLR.Core.Semantics;

internal sealed partial class SemanticAnalyzer
{
    private sealed partial class MethodBinder
    {
        private sealed record EnumeratorPattern(MethodSymbol GetEnumerator, MethodSymbol MoveNext,
            MethodSymbol Current, MethodSymbol? Dispose);

        private EnumeratorPattern? FindEnumeratorPattern(TypeSymbol type)
        {
            if (type.ClassInfo is not { } source || FindEnumerationMethod(source, "GetEnumerator") is not { } getEnumerator ||
                getEnumerator.ReturnType.ClassInfo is not { } enumerator ||
                FindEnumerationMethod(enumerator, "MoveNext") is not { ReturnType.IsBool: true } moveNext ||
                enumerator.FindProperty("Current") is not { IsStatic: false, Visibility: MemberVisibility.Public or MemberVisibility.Default,
                    Getter: { ReturnsByReference: false } current })
            {
                return null;
            }

            var dispose = FindEnumerationMethod(enumerator, "Dispose");
            return new EnumeratorPattern(getEnumerator, moveNext, current, dispose is { ReturnType.IsVoid: true } ? dispose : null);
        }

        private MethodSymbol? FindEnumerationMethod(ClassInfo owner, string name)
        {
            if (owner.IsInterface)
            {
                return new[] { owner }.Concat(owner.AllInterfaces).SelectMany(iface => iface.InterfaceMethods)
                    .Where(contract => contract.Name == name && contract.Parameters.Count == 0 && contract.GenericDefinition is null)
                    .Select(FindInterfaceMethodSymbol).FirstOrDefault(method => !method.ReturnsByReference);
            }

            return owner.FindMethodsInHierarchy(name).FirstOrDefault(method =>
                !method.IsStatic && !method.IsGenericDefinition && !method.ReturnsByReference && method.Parameters.Count == 0);
        }

        private BoundStatement BindEnumeratorLoop(EnumeratorPattern pattern, BoundExpression source,
            Func<BoundExpression, BoundStatement> body)
        {
            var span = source.Span;
            var getEnumerator = QueryCall(pattern.GetEnumerator, source, span);
            var enumerator = QueryTemp(getEnumerator.Type, span);
            var read = QueryRead(enumerator);
            var loop = new BoundWhileStatement
            {
                Span = span,
                Condition = QueryCall(pattern.MoveNext, read, span),
                Body = body(QueryCall(pattern.Current, read, span)),
            };
            if (pattern.Dispose is not { } dispose)
                return QueryBlock(span, QueryDeclare(enumerator, getEnumerator), loop);

            var cleanup = QueryEvaluate(QueryCall(dispose, read, span));
            return QueryBlock(span, QueryDeclare(enumerator, getEnumerator), new BoundTryStatement
            {
                Span = span,
                TryBlock = QueryBlock(span, loop),
                FinallyBlock = QueryBlock(span, read.Type.IsReferenceLike ? QueryIf(QueryIsNotNull(read), cleanup) : cleanup),
            });
        }
    }
}
