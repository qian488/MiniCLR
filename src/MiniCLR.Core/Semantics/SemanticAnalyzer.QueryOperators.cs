using MiniCLR.Core.Ast;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Core.Semantics;

internal sealed partial class SemanticAnalyzer
{
    private sealed partial class MethodBinder
    {
        private Func<BoundStatement, BoundStatement> BindQueryJoin(QueryJoin join, List<LocalVariableSymbol> variables,
            List<BoundStatement> statements)
        {
            var leftKey = BindQueryValue(join.LeftKey);
            var rangeScope = CurrentScope;
            var innerStatements = new List<BoundStatement>();
            _scopes[^1] = new Scope();
            BoundExpression rows;
            TypeSymbol innerType;
            FieldSymbol[] fields;
            try
            {
                if (BindExpression(join.Source) is not { } source) return next => next;
                var (sequence, elementType) = BindQuerySource(source);
                innerType = join.Type is { } annotation ? ResolveType(annotation) ?? TypeSymbol.Error : elementType;
                var inner = DeclareRangeVariable(join.Name, innerType, join.Span);
                var key = BindQueryValue(join.RightKey);
                var keyType = key.Type.IsAssignableFrom(leftKey.Type) ? key.Type : leftKey.Type;
                leftKey = BindImplicitConversion(leftKey, keyType, leftKey.Span, "join 左键");
                var rightKey = BindImplicitConversion(key, keyType, key.Span, "join 右键");
                var cachedKey = QueryTemp(keyType, key.Span);
                var row = CreateQueryRow(join.Span, [QueryRead(inner), QueryRead(cachedKey)], out fields);
                rows = CollectQueryValues(row, innerStatements, append => QueryForEach(sequence, elementType, value => QueryBlock(join.Span,
                    QueryDeclare(inner, BindExplicitConversion(value, innerType, join.Span)),
                    QueryDeclare(cachedKey, rightKey), keyType.IsReferenceLike ? QueryIf(QueryIsNotNull(QueryRead(cachedKey)), append) : append)));
            }
            finally
            {
                _scopes[^1] = rangeScope;
            }

            var builtIndex = QueryTemp(TypeSymbol.Bool, join.Span);
            statements.Add(QueryDeclare(builtIndex, new BoundLiteralExpression { Value = false, Type = TypeSymbol.Bool, Span = join.Span }));
            innerStatements.Add(QueryAssign(QueryRead(builtIndex), new BoundLiteralExpression { Value = true, Type = TypeSymbol.Bool, Span = join.Span }));
            var buildIndex = QueryIf(MakeUnary(UnaryKind.LogicalNot, QueryRead(builtIndex), TypeSymbol.Bool, join.Span),
                QueryBlock(join.Span, innerStatements.ToArray()));
            var outerKey = QueryTemp(leftKey.Type, join.LeftKey.Span);
            if (join.Into is null)
            {
                var inner = DeclareRangeVariable(join.Name, innerType, join.Span);
                variables.Add(inner);
                return next => QueryBlock(join.Span, buildIndex, QueryDeclare(outerKey, leftKey),
                    QueryForEach(rows, rows.Type.ElementType!, row => QueryIf(QueryKeysEqual(QueryRead(outerKey), QueryField(row, fields[1])),
                        QueryBlock(join.Span, QueryDeclare(inner, QueryField(row, fields[0])), next))));
            }

            var group = DeclareRangeVariable(join.Into, TypeSymbol.MakeArray(innerType), join.Span);
            variables.Add(group);
            return next =>
            {
                var groupStatements = new List<BoundStatement> { buildIndex, QueryDeclare(outerKey, leftKey) };
                var buffer = new QueryBuffer(this, innerType, groupStatements, join.Span);
                groupStatements.Add(QueryForEach(rows, rows.Type.ElementType!, row =>
                    QueryIf(QueryKeysEqual(QueryRead(outerKey), QueryField(row, fields[1])), buffer.Append(QueryField(row, fields[0])))));
                groupStatements.Add(QueryDeclare(group, buffer.ToArray(groupStatements)));
                groupStatements.Add(next);
                return QueryBlock(join.Span, groupStatements.ToArray());
            };
        }

        private BoundExpression BindQueryGrouping(Expression expression, BoundExpression selected, List<BoundStatement> statements,
            Func<BoundStatement, BoundStatement> wrap)
        {
            var key = BindQueryValue(expression);
            if (selected.Type.IsErrorType() || key.Type.IsErrorType()) return ErrorExpression(TypeSymbol.Error, expression.Span);
            var groupType = GetQueryType("QueryGroup", expression.Span, key.Type, selected.Type);
            var span = expression.Span;
            var row = CreateQueryRow(span, [key, selected], out var fields);
            var rows = CollectQueryValues(row, statements, wrap);
            var count = QueryLength(rows);
            var groups = new QueryBuffer(this, groupType.Type, statements, span);
            var seen = QueryTemp(TypeSymbol.MakeArray(TypeSymbol.Bool), span);
            statements.Add(QueryDeclare(seen, QueryArray(TypeSymbol.Bool, count)));

            var i = QueryTemp(TypeSymbol.Int, span);
            var j = QueryTemp(TypeSymbol.Int, span);
            var groupKey = QueryTemp(key.Type, span);
            var groupStatements = new List<BoundStatement>
            {
                QueryDeclare(groupKey, QueryField(QueryItem(rows, QueryRead(i)), fields[0])),
            };
            var members = new QueryBuffer(this, selected.Type, groupStatements, span);
            var candidate = QueryItem(rows, QueryRead(j));
            var seenItem = QueryItem(QueryRead(seen), QueryRead(j));
            var seenMember = new BoundLiteralExpression { Value = true, Type = TypeSymbol.Bool, Span = span };
            groupStatements.Add(QueryFor(j, QueryRead(i), count,
                QueryIf(QueryKeysEqual(QueryRead(groupKey), QueryField(candidate, fields[0])), QueryBlock(span,
                    QueryAssign(seenItem, seenMember), members.Append(QueryField(candidate, fields[1]))))));
            groupStatements.Add(groups.Append(QueryNew(groupType, span, QueryRead(groupKey), members.ToArray(groupStatements))));
            statements.Add(QueryFor(i, QueryInt(0, span), count,
                QueryIf(MakeUnary(UnaryKind.LogicalNot, QueryItem(QueryRead(seen), QueryRead(i)), TypeSymbol.Bool, span),
                    QueryBlock(span, groupStatements.ToArray()))));
            return groups.ToArray(statements);
        }

        private Func<BoundStatement, BoundStatement> BindQueryOrderBy(QueryOrderBy order, List<LocalVariableSymbol> variables,
            List<BoundStatement> statements, Func<BoundStatement, BoundStatement> wrap)
        {
            var range = variables.ToArray();
            var keys = order.Orderings.Select(ordering => BindQueryValue(ordering.Key)).ToArray();
            foreach (var key in keys)
            {
                if (!key.Type.IsErrorType() && !key.Type.IsNumeric && !key.Type.IsChar && !key.Type.IsBool && !key.Type.IsEnum && !key.Type.IsString)
                    Error(DiagnosticCodes.TypeMismatch, "orderby 不支持键类型 " + key.Type + "。", key.Span);
            }

            var row = CreateQueryRow(order.Span, range.Select(QueryRead).Concat(keys).ToArray(), out var fields);
            var rows = CollectQueryValues(row, statements, wrap);
            var sorted = SortQueryRows(rows, statements, (left, right) =>
            {
                BoundExpression? expression = null;
                for (var index = keys.Length - 1; index >= 0; index--)
                {
                    var descending = order.Orderings[index].Descending;
                    var a = QueryField(descending ? right : left, fields[range.Length + index]);
                    var b = QueryField(descending ? left : right, fields[range.Length + index]);
                    var less = QueryKeyLess(a, b);
                    expression = expression is null ? less : QueryOr(less, QueryAnd(QueryKeysEqual(a, b), expression));
                }
                return expression!;
            });
            return next => QueryForEach(sorted, sorted.Type.ElementType!, item => QueryBlock(order.Span,
                range.Select((variable, index) => (BoundStatement)QueryDeclare(variable, QueryField(item, fields[index]))).Append(next).ToArray()));
        }

        // 归并按方向比较键。键相等时优先选左段，保留源顺序。
        private BoundExpression SortQueryRows(BoundExpression input, List<BoundStatement> statements,
            Func<BoundExpression, BoundExpression, BoundExpression> less)
        {
            var span = input.Span;
            var count = QueryLength(input);
            var source = QueryTemp(input.Type, span);
            var target = QueryTemp(input.Type, span);
            var width = QueryTemp(TypeSymbol.Int, span);
            var start = QueryTemp(TypeSymbol.Int, span);
            var middle = QueryTemp(TypeSymbol.Int, span);
            var end = QueryTemp(TypeSymbol.Int, span);
            var left = QueryTemp(TypeSymbol.Int, span);
            var right = QueryTemp(TypeSymbol.Int, span);
            var cursor = QueryTemp(TypeSymbol.Int, span);
            var swap = QueryTemp(input.Type, span);
            var zero = QueryInt(0, span);
            var one = QueryInt(1, span);

            BoundExpression Add(BoundExpression a, BoundExpression b) => QueryBinary(BinaryKind.AddInt, a, b, TypeSymbol.Int);
            BoundExpression Less(BoundExpression a, BoundExpression b) => QueryBinary(BinaryKind.LessInt, a, b, TypeSymbol.Bool);
            BoundExpression EndOfRun(BoundExpression begin)
            {
                var remaining = QueryBinary(BinaryKind.SubtractInt, count, begin, TypeSymbol.Int);
                return new BoundConditionalExpression
                {
                    Condition = Less(remaining, QueryRead(width)), WhenTrue = count,
                    WhenFalse = Add(begin, QueryRead(width)), Type = TypeSymbol.Int, Span = span,
                };
            }

            var leftItem = QueryItem(QueryRead(source), QueryRead(left));
            var rightItem = QueryItem(QueryRead(source), QueryRead(right));
            var output = QueryItem(QueryRead(target), QueryRead(cursor));
            var useRight = QueryAnd(Less(QueryRead(right), QueryRead(end)),
                QueryOr(MakeUnary(UnaryKind.LogicalNot, Less(QueryRead(left), QueryRead(middle)), TypeSymbol.Bool, span), less(rightItem, leftItem)));
            var merge = QueryFor(cursor, QueryRead(start), QueryRead(end), QueryIf(useRight,
                QueryBlock(span, QueryAssign(output, rightItem), QueryAssign(QueryRead(right), Add(QueryRead(right), one))),
                QueryBlock(span, QueryAssign(output, leftItem), QueryAssign(QueryRead(left), Add(QueryRead(left), one)))));

            statements.Add(QueryDeclare(source, input));
            statements.Add(QueryDeclare(target, QueryArray(input.Type.ElementType!, count)));
            statements.Add(QueryDeclare(width, one));
            statements.Add(new BoundWhileStatement
            {
                Condition = Less(QueryRead(width), count), Span = span,
                Body = QueryBlock(span, QueryDeclare(start, zero), new BoundWhileStatement
                {
                    Condition = Less(QueryRead(start), count), Span = span,
                    Body = QueryBlock(span, QueryDeclare(middle, EndOfRun(QueryRead(start))),
                        QueryDeclare(end, EndOfRun(QueryRead(middle))), QueryDeclare(left, QueryRead(start)),
                        QueryDeclare(right, QueryRead(middle)), merge, QueryAssign(QueryRead(start), QueryRead(end))),
                }, QueryDeclare(swap, QueryRead(source)), QueryAssign(QueryRead(source), QueryRead(target)),
                    QueryAssign(QueryRead(target), QueryRead(swap)), QueryAssign(QueryRead(width), EndOfRun(QueryRead(width)))),
            });
            return QueryRead(source);
        }

        private BoundExpression CreateQueryRow(SourceSpan span, IReadOnlyList<BoundExpression> values, out FieldSymbol[] fields)
        {
            var type = new ClassInfo("$queryRow" + _analyzer._nextQueryRowId++, ClassKind.Struct);
            var slot = 0;
            fields = new FieldSymbol[values.Count];
            for (var i = 0; i < values.Count; i++)
            {
                fields[i] = new FieldSymbol(type, "$value" + i, values[i].Type, false, false, false, MemberVisibility.Public) { Slot = slot };
                slot += values[i].Type.SlotCount;
            }
            if (slot > byte.MaxValue)
                Error(DiagnosticCodes.InvalidBytecode, "查询中间记录超过 255 个槽位。", span);

            type.InstanceFields = type.DeclaredInstanceFields = fields;
            type.Type.SlotCount = type.InstanceSlotCount = Math.Max(slot, 1);
            type.ValueReferenceSlots = fields.SelectMany(field => field.Type.ReferenceSlotOffsets.Select(offset => field.Slot + offset)).ToArray();
            _compilation.AddSyntheticType(type);
            return new BoundNewStructExpression
            {
                Type = type.Type,
                Initializers = fields.Zip(values, (field, value) => new BoundStructInitializer(field, null, value)).ToArray(),
                Span = span,
            };
        }

        private BoundExpression QueryKeysEqual(BoundExpression left, BoundExpression right)
        {
            if (left.Type.IsString) return QueryCall(_compilation.RuntimeStringEquals, null, left.Span, left, right);
            if (left.Type.IsFloat)
            {
                return QueryOr(QueryBinary(BinaryKind.EqualFloat, left, right, TypeSymbol.Bool), QueryAnd(
                    QueryBinary(BinaryKind.NotEqualFloat, left, left, TypeSymbol.Bool), QueryBinary(BinaryKind.NotEqualFloat, right, right, TypeSymbol.Bool)));
            }
            if (left.Type.IsStruct)
            {
                BoundExpression equal = new BoundLiteralExpression { Value = true, Type = TypeSymbol.Bool, Span = left.Span };
                foreach (var field in left.Type.ClassInfo!.InstanceFields)
                    equal = QueryAnd(equal, QueryKeysEqual(QueryField(left, field), QueryField(right, field)));
                return equal;
            }
            return BindBinaryOperator(BinaryOperator.Equal, left, right, left.Span);
        }

        private BoundExpression QueryKeyLess(BoundExpression left, BoundExpression right)
        {
            if (left.Type.IsString)
            {
                var compare = GetQueryType("QueryOrder", left.Span, left.Type).FindDeclaredMethods("CompareString").Single();
                return QueryBinary(BinaryKind.LessInt, QueryCall(compare, null, left.Span, left, right), QueryInt(0, left.Span), TypeSymbol.Bool);
            }
            if (left.Type.IsFloat)
            {
                return QueryOr(QueryBinary(BinaryKind.LessFloat, left, right, TypeSymbol.Bool), QueryAnd(
                    QueryBinary(BinaryKind.NotEqualFloat, left, left, TypeSymbol.Bool), QueryBinary(BinaryKind.EqualFloat, right, right, TypeSymbol.Bool)));
            }
            return QueryBinary(BinaryKind.LessInt, left, right, TypeSymbol.Bool);
        }

        private static BoundExpression QueryField(BoundExpression row, FieldSymbol field) =>
            new BoundStructFieldExpression { Receiver = row, Field = field, Type = field.Type, Span = row.Span };

        private static BoundExpression QueryIsNotNull(BoundExpression value) => QueryBinary(BinaryKind.NotEqualReference, value,
            new BoundNullExpression { Type = TypeSymbol.Null, Span = value.Span }, TypeSymbol.Bool);

        private static BoundExpression QueryAnd(BoundExpression left, BoundExpression right) => QueryBinary(BinaryKind.LogicalAnd, left, right, TypeSymbol.Bool);

        private static BoundExpression QueryOr(BoundExpression left, BoundExpression right) => QueryBinary(BinaryKind.LogicalOr, left, right, TypeSymbol.Bool);
    }
}
