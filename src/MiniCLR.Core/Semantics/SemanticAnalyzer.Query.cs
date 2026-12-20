using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

internal sealed partial class SemanticAnalyzer
{
    private int _nextQueryRowId;

    private sealed partial class MethodBinder
    {
        private bool IsImplicitLocalType(TypeReference type) => type is { Name: "var", IsArray: false, TypeArguments.Count: 0 } &&
            _compilation.FindType("var", LexicalDeclaringType) is null;

        private BoundExpression BindQuery(QueryExpression query)
        {
            if (BindExpression(query.From.Source) is not { } source) return ErrorExpression(TypeSymbol.Error, query.Span);

            var (closure, constructor) = _analyzer.CreateClosureType();
            var method = new MethodSymbol(closure, "$query", TypeSymbol.Void, isStatic: false)
            {
                Span = query.Span,
                GenericBindings = _method.GenericBindings,
            };
            var binder = new MethodBinder(_analyzer, method, this);
            var field = AddClosureField(closure, "$source", source.Type, isReadOnly: true);
            var sourceRead = new BoundFieldReadExpression
            {
                Receiver = binder.ClosureReceiver(query.Span), Field = field, Type = field.Type, Span = query.From.Source.Span,
            };
            var (statements, elementType) = binder.BindQueryBody(query.From, sourceRead, query.Body);
            if (elementType.IsErrorType()) return ErrorExpression(TypeSymbol.Error, query.Span);

            method.QueryElementType = elementType;
            var body = QueryBlock(query.Span, statements.ToArray());
            _compilation.BoundMethodBodies[method] = binder.Finish(body, query.Span);

            var producerType = GetQueryType("QueryProducer", query.Span, elementType);
            var queryType = GetQueryType("Query", query.Span, elementType);
            var receiver = new BoundNewObjectExpression
            {
                Class = closure, Constructor = constructor, Arguments = [], Type = closure.Type, Span = query.Span,
                Initializers = new[] { (field, source) }.Concat(binder._closureInitializers).Select(entry => new BoundAssignmentExpression
                {
                    Target = new BoundFieldReadExpression
                    {
                        Field = entry.Item1, Receiver = binder.ClosureReceiver(query.Span), Type = entry.Item1.Type, Span = query.Span,
                    },
                    Value = entry.Item2, Type = entry.Item1.Type, Span = query.Span,
                }).ToArray(),
            };
            return QueryNew(queryType, query.Span, new BoundNewDelegateExpression
            {
                Method = method, Receiver = receiver, Type = producerType.Type, Span = query.Span,
            });
        }

        private ClassInfo GetQueryType(string name, SourceSpan span, params TypeSymbol[] typeArguments)
        {
            var template = "MiniCLR." + name;
            var names = typeArguments.Select(type => type.Name).ToArray();
            return _compilation.FindType(template + "<" + string.Join(", ", names) + ">") ??
                throw new SemanticPhase.GenericTypeRequired(new CompilationBuilder.GenericTypeRequest(template, names, span));
        }

        private BoundExpression UnwrapQueryGroup(BoundExpression source) => source.Type.ClassInfo switch
        {
            { GenericTemplateName: "MiniCLR.QueryGroup" } group => QueryCall(group.FindProperty("Values")!.Getter!, source, source.Span),
            _ => source,
        };

        private static TypeSymbol? QueryElementType(BoundExpression source) => source.Type.ClassInfo is { GenericTemplateName: "MiniCLR.Query" } query
            ? query.TypeBindings["T"] : null;

        private static BoundExpression? QueryProducer(BoundExpression source)
        {
            var field = source.Type.ClassInfo is { GenericTemplateName: "MiniCLR.Query" } query ? query.FindField("producer", isStatic: false) : null;
            return field is null ? null : new BoundFieldReadExpression { Receiver = source, Field = field, Type = field.Type, Span = source.Span };
        }

        private (List<BoundStatement> Statements, TypeSymbol ElementType) BindQueryBody(QueryFrom from, BoundExpression source, QueryBody body,
            Func<BoundStatement, BoundStatement>? prefix = null)
        {
            PushScope();
            var statements = new List<BoundStatement>();
            var rangeVariables = new List<LocalVariableSymbol>();
            Func<BoundStatement, BoundStatement> wrap = prefix ?? (statement => statement);

            void AddWrapper(Func<BoundStatement, BoundStatement> wrapper)
            {
                var previous = wrap;
                wrap = statement => previous(wrapper(statement));
            }

            try
            {
                if (prefix is null)
                {
                    AddFrom(from, source);
                }
                else
                {
                    var variable = DeclareRangeVariable(from.Name, source.Type, from.Span);
                    rangeVariables.Add(variable);
                    AddWrapper(next => QueryBlock(from.Span, QueryDeclare(variable, source), next));
                }
                foreach (var clause in body.Clauses)
                {
                    switch (clause)
                    {
                        case QueryFrom nested:
                            AddFrom(nested, BindExpression(nested.Source) ?? ErrorExpression(TypeSymbol.Error, nested.Span));
                            break;
                        case QueryLet let:
                            var value = BindQueryValue(let.Value);
                            var variable = DeclareRangeVariable(let.Name, value.Type, let.Span);
                            rangeVariables.Add(variable);
                            AddWrapper(next => QueryBlock(let.Span, QueryDeclare(variable, value), next));
                            break;
                        case QueryWhere where:
                            var condition = BindCondition(where.Predicate, "where");
                            AddWrapper(next => QueryIf(condition, next));
                            break;
                        case QueryJoin join:
                            AddWrapper(BindQueryJoin(join, rangeVariables, statements));
                            break;
                        case QueryOrderBy order:
                            wrap = BindQueryOrderBy(order, rangeVariables, statements, wrap);
                            break;
                    }
                }

                var selected = BindQueryValue(body.Selector);
                if (selected.Type.IsErrorType()) return (statements, TypeSymbol.Error);
                if (body.GroupKey is null && body.Continuation is null)
                {
                    statements.Add(wrap(QueryYield(selected)));
                    return (statements, selected.Type);
                }
                if (body.GroupKey is null && body.Continuation is { } projectedContinuation)
                {
                    _scopes[^1] = new Scope();
                    var projectedFrom = new QueryFrom(body.ContinuationName!, null, from.Source) { Span = projectedContinuation.Span };
                    var next = BindQueryBody(projectedFrom, selected, projectedContinuation, wrap);
                    statements.AddRange(next.Statements);
                    return (statements, next.ElementType);
                }

                var (group, iterate) = BindQueryGrouping(body.GroupKey!, selected, statements, wrap);
                if (group.Type.IsErrorType()) return (statements, TypeSymbol.Error);
                if (body.Continuation is { } continuation)
                {
                    var nextFrom = new QueryFrom(body.ContinuationName!, null, from.Source) { Span = continuation.Span };
                    // 继续子句只暴露新范围变量。
                    _scopes[^1] = new Scope();
                    var next = BindQueryBody(nextFrom, group, continuation, iterate);
                    statements.AddRange(next.Statements);
                    return (statements, next.ElementType);
                }
                statements.Add(iterate(QueryYield(group)));
                return (statements, group.Type);
            }
            finally
            {
                PopScope();
            }

            void AddFrom(QueryFrom clause, BoundExpression iterable)
            {
                var (sequence, elementType, pattern) = BindQuerySource(iterable);
                var type = clause.Type is { } reference ? ResolveType(reference) ?? TypeSymbol.Error : elementType;
                var range = DeclareRangeVariable(clause.Name, type, clause.Span);
                rangeVariables.Add(range);
                AddWrapper(next => QueryForEach(sequence, elementType, item => QueryBlock(clause.Span,
                    QueryDeclare(range, BindExplicitConversion(item, type, clause.Span)), next), pattern));
            }
        }

        private (BoundExpression Sequence, TypeSymbol ElementType, EnumeratorPattern? Pattern) BindQuerySource(BoundExpression source)
        {
            source = UnwrapQueryGroup(source);
            if (source.Type.ElementType is { } elementType) return (source, elementType, null);
            if (QueryElementType(source) is { } queryElement) return (source, queryElement, null);
            if (source.Type.IsString) return (source, TypeSymbol.Char, null);
            if (FindEnumeratorPattern(source.Type) is { } pattern) return (source, pattern.Current.ReturnType, pattern);
            if (!source.Type.IsErrorType())
                Error(DiagnosticCodes.TypeMismatch, "查询源必须是数组、字符串、查询序列或提供 GetEnumerator、MoveNext 和 Current。", source.Span);
            return (QueryArray(TypeSymbol.Error, QueryInt(0, source.Span)), TypeSymbol.Error, null);
        }

        private BoundExpression BindQueryValue(Expression expression, bool preserveNull = false)
        {
            var value = BindExpression(expression) ?? ErrorExpression(TypeSymbol.Error, expression.Span);
            if (value.Type.IsVoid)
            {
                Error(DiagnosticCodes.TypeMismatch, "查询表达式必须产生一个值。", expression.Span);
                return ErrorExpression(TypeSymbol.Error, expression.Span);
            }

            return !preserveNull && value.Type.IsNullType()
                ? BindImplicitConversion(value, _compilation.ObjectType.Type, expression.Span, "查询表达式") : value;
        }

        private LocalVariableSymbol DeclareRangeVariable(string name, TypeSymbol type, SourceSpan span)
        {
            if (CurrentScope.TryGet(name, out _))
                Error(DiagnosticCodes.DuplicateDeclaration, "查询中重复声明范围变量 '" + name + "'。", span);
            return AllocateLocal(name, type, isReadOnly: true, span);
        }

        private LocalVariableSymbol QueryTemp(TypeSymbol type, SourceSpan span) => AllocateLocal("$query" + _nextSlot, type, false, span);

        private BoundExpression CollectQueryValues(BoundExpression selected, List<BoundStatement> statements,
            Func<BoundStatement, BoundStatement> wrap)
        {
            if (selected.Type.IsErrorType()) return selected;
            var buffer = new QueryBuffer(this, selected.Type, statements, selected.Span);
            statements.Add(wrap(buffer.Append(selected)));
            return buffer.ToArray(statements);
        }

        private BoundStatement QueryForEach(BoundExpression sequence, TypeSymbol elementType, Func<BoundExpression, BoundStatement> body,
            EnumeratorPattern? pattern = null)
        {
            var element = QueryTemp(elementType, sequence.Span);
            if (pattern is not null)
                return BindEnumeratorLoop(pattern, sequence,
                    current => QueryBlock(sequence.Span, QueryDeclare(element, current), body(QueryRead(element))));

            return new BoundForeachStatement
            {
                Variable = element, IndexVariable = QueryTemp(TypeSymbol.Int, sequence.Span), Iterable = sequence,
                IsString = sequence.Type.IsString, QueryProducer = QueryProducer(sequence), Body = body(QueryRead(element)), Span = sequence.Span,
            };
        }

        private BoundForStatement QueryFor(LocalVariableSymbol index, BoundExpression start, BoundExpression stop, BoundStatement body) => new()
        {
            Initializer = QueryDeclare(index, start),
            Condition = QueryBinary(BinaryKind.LessInt, QueryRead(index), stop, TypeSymbol.Bool),
            Increment = QueryAssignValue(QueryRead(index), QueryBinary(BinaryKind.AddInt, QueryRead(index), QueryInt(1, start.Span), TypeSymbol.Int)),
            Body = body,
            Span = start.Span,
        };

        private static BoundBlockStatement QueryBlock(SourceSpan span, params BoundStatement[] statements) => new() { Statements = statements, Span = span };

        private static BoundVariableDeclaration QueryDeclare(LocalVariableSymbol variable, BoundExpression initialValue) =>
            new() { Variable = variable, Initializer = initialValue, Span = initialValue.Span };

        private static BoundExpression QueryRead(LocalVariableSymbol variable) =>
            new BoundLocalReadExpression { Variable = variable, Type = variable.Type, Span = variable.Span };

        private static BoundExpression QueryInt(int value, SourceSpan span) => new BoundLiteralExpression { Value = value, Type = TypeSymbol.Int, Span = span };

        private static BoundExpression QueryArray(TypeSymbol element, BoundExpression length) =>
            new BoundNewArrayExpression { ElementType = element, Length = length, Type = TypeSymbol.MakeArray(element), Span = length.Span };

        private static BoundExpression QueryLength(BoundExpression array) =>
            new BoundArrayLengthExpression { Array = array, Type = TypeSymbol.Int, Span = array.Span };

        private static BoundExpression QueryItem(BoundExpression array, BoundExpression index) =>
            new BoundArrayIndexExpression { Array = array, Index = index, Type = array.Type.ElementType!, Span = index.Span };

        private static BoundExpression QueryAssignValue(BoundExpression target, BoundExpression value) =>
            new BoundAssignmentExpression { Target = target, Value = value, Type = target.Type, Span = value.Span };

        private static BoundStatement QueryAssign(BoundExpression target, BoundExpression value) => QueryEvaluate(QueryAssignValue(target, value));

        private static BoundStatement QueryEvaluate(BoundExpression expression) => new BoundExpressionStatement { Expression = expression, Span = expression.Span };

        private static BoundStatement QueryYield(BoundExpression value) => new BoundQueryYieldStatement { Value = value, Span = value.Span };

        private static BoundStatement QueryIf(BoundExpression condition, BoundStatement then, BoundStatement? otherwise = null) =>
            new BoundIfStatement { Condition = condition, Then = then, Else = otherwise, Span = condition.Span };

        private static BoundExpression QueryBinary(BinaryKind kind, BoundExpression left, BoundExpression right, TypeSymbol result) =>
            Make(kind, left, right, result, left.Span);

        private static BoundCallExpression QueryCall(MethodSymbol method, BoundExpression? receiver, SourceSpan span, params BoundExpression[] arguments) =>
            new() { Method = method, Receiver = receiver, Arguments = arguments, IsVirtualCall = method.IsVirtual, Type = method.ReturnType, Span = span };

        private static BoundExpression QueryNew(ClassInfo type, SourceSpan span, params BoundExpression[] arguments) => new BoundNewObjectExpression
        {
            Class = type, Constructor = type.Constructor!, Arguments = arguments, Type = type.Type, Span = span,
        };

        private sealed class QueryBuffer
        {
            private readonly MethodBinder _binder;
            private readonly TypeSymbol _element;
            private readonly LocalVariableSymbol _items;
            private readonly LocalVariableSymbol _count;

            internal QueryBuffer(MethodBinder binder, TypeSymbol element, List<BoundStatement> statements, SourceSpan span)
            {
                _binder = binder;
                _element = element;
                _items = binder.QueryTemp(TypeSymbol.MakeArray(element), span);
                _count = binder.QueryTemp(TypeSymbol.Int, span);
                statements.Add(QueryDeclare(_items, QueryArray(element, QueryInt(4, span))));
                statements.Add(QueryDeclare(_count, QueryInt(0, span)));
            }

            internal BoundStatement Append(BoundExpression value)
            {
                var items = QueryRead(_items);
                var count = QueryRead(_count);
                var span = value.Span;
                var larger = _binder.QueryTemp(items.Type, span);
                return QueryBlock(span,
                    QueryIf(QueryBinary(BinaryKind.EqualInt, count, QueryLength(items), TypeSymbol.Bool), QueryBlock(span,
                        QueryDeclare(larger, QueryArray(_element, QueryBinary(BinaryKind.MultiplyInt, count, QueryInt(2, span), TypeSymbol.Int))),
                        Copy(items, QueryRead(larger), count),
                        QueryAssign(items, QueryRead(larger)))),
                    QueryAssign(QueryItem(items, count), value),
                    QueryAssign(count, QueryBinary(BinaryKind.AddInt, count, QueryInt(1, span), TypeSymbol.Int)));
            }

            internal BoundExpression ToArray(List<BoundStatement> statements)
            {
                var result = _binder.QueryTemp(_items.Type, _items.Span);
                statements.Add(QueryDeclare(result, QueryArray(_element, QueryRead(_count))));
                statements.Add(Copy(QueryRead(_items), QueryRead(result), QueryRead(_count)));
                return QueryRead(result);
            }

            private BoundStatement Copy(BoundExpression source, BoundExpression destination, BoundExpression count)
            {
                var index = _binder.QueryTemp(TypeSymbol.Int, count.Span);
                return _binder.QueryFor(index, QueryInt(0, count.Span), count,
                    QueryAssign(QueryItem(destination, QueryRead(index)), QueryItem(source, QueryRead(index))));
            }
        }
    }
}
